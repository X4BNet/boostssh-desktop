using System.Text.Json;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;

namespace BoostSSH;

internal sealed record KubeRun(Guid Id, KubeEdit Profile, Query Action);
internal sealed record KubeSelection(Guid Id, Guid Generation, string? Revision = null);
internal sealed record KubeStatus(string? Message);
internal enum KubeOutcome { Completed, Cancelled, ToolUnavailable }
internal sealed record KubeReply(KubeOutcome Outcome, string? Output = null, ToolFailure? Failure = null);

// The launcher sees only display metadata and results. A newly selected file is
// sent once on import. It is never requested again for an edit or query.
internal sealed partial class BrokerKubernetes(BrokerChannel broker, Action? changed = null) : IKubeProfiles
{
    public bool SupportsRoutedQueries => true;
    public KubeGroupView[] Groups() => broker.Call<KubeGroupView[]>("kube.groups");
    public KubeProfileView[] List() => broker.Call<KubeProfileView[]>("kube.list");
    public KubeProfileView Import(byte[] data)
    {
        try { return broker.Call<KubeProfileView>("kube.import", data); }
        catch (InvalidOperationException e) { throw new InvalidDataException(e.Message); }
    }
    public KubeProfileView[] Save(KubeEdit edit)
    {
        var saved = broker.Call<KubeProfileView[]>("kube.save", edit);
        changed?.Invoke();
        return saved;
    }
    public KubeProfileView Duplicate(Guid id, Guid generation) =>
        broker.Call<KubeProfileView>("kube.duplicate", new KubeSelection(id, generation));

    public KubeProfileView[] Remove(Guid id) => Remove(List().Single(p => p.Id == id));
    public KubeProfileView[] Remove(KubeProfileView reviewed)
    {
        var result = broker.Call<KubeProfileView[]>("kube.remove",
            new KubeSelection(reviewed.Id, reviewed.Generation, reviewed.Revision));
        changed?.Invoke();
        return result;
    }

    public void Close()
    {
        try { broker.Call<bool>("kube.close"); }
        catch (Exception e) when (broker.Closed.IsCancellationRequested || e is InvalidOperationException) { }
    }

    public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
    {
        var run = new KubeRun(Guid.NewGuid(), edit, query);
        return RunRequest("kube.run", run, run.Id, progress, token);
    }

    public async Task CheckKubectlAsync(CancellationToken token)
    {
        var id = Guid.NewGuid();
        await RunRequest("kube.client", id, id, new QueryProgress(_ => { }), token);
    }

    private async Task<string> RunRequest(string method, object argument, Guid id, QueryProgress progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = broker.Request<KubeReply>(method, argument);
        string? last = null;
        while (!result.IsCompleted)
        {
            await Task.WhenAny(result, Task.Delay(300, token));
            if (result.IsCompleted) break;
            if (token.IsCancellationRequested)
            {
                await broker.Request<bool>("kube.cancel", id);
                break;
            }
            var status = await broker.Request<KubeStatus?>("kube.progress", id);
            if (status?.Message is { } message && last != message) progress.Report(last = message);
        }
        try
        {
            return await result switch
            {
                { Outcome: KubeOutcome.Completed, Output: { } text } => text,
                { Outcome: KubeOutcome.Cancelled } => throw new OperationCanceledException(token),
                { Outcome: KubeOutcome.ToolUnavailable, Output: { } message, Failure: var failure } =>
                    throw new ToolUnavailableException(message, failure),
                _ => throw new ToolUnavailableException()
            };
        }
        finally { token.ThrowIfCancellationRequested(); }
    }
}

internal sealed partial class CredentialBroker
{
    private sealed class SharedKubeGroups(Account account) : IKubeGroups
    {
        public KubeGroupView[] List() => account.State.Groups
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(g => g.Id, StringComparer.Ordinal).Select(g => new KubeGroupView(g.Id, g.Name)).ToArray();

        public string[] Resolve(string[] selected, string[] names)
        {
            var result = selected.ToHashSet(StringComparer.Ordinal);
            if (result.Any(id => !Guid.TryParse(id, out _))) throw new InvalidDataException("Invalid group selection.");
            account.Edit(state =>
            {
                var groups = state.Groups.ToList();
                if (result.Any(id => groups.All(g => g.Id != id)))
                    throw new InvalidDataException("A selected group was deleted. Review the groups before saving.");
                foreach (string candidate in names)
                {
                    string key = ConnectionGroupNames.Key(candidate);
                    if (key.Length == 0) continue;
                    var group = groups.Where(g => ConnectionGroupNames.Key(g.Name) == key)
                        .OrderBy(g => g.Id, StringComparer.Ordinal).FirstOrDefault();
                    if (group == null)
                    {
                        group = new(Guid.NewGuid().ToString(), ConnectionGroupNames.Label(candidate));
                        state.Upsert(group);
                        groups.Add(group);
                    }
                    result.Add(group.Id);
                }
            });
            return result.Order(StringComparer.Ordinal).ToArray();
        }
    }

    private sealed class KubeProgress(Guid id, CancellationToken token) : IDisposable
    {
        internal readonly Guid Id = id;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal volatile string? Message;
        internal QueryProgress Callbacks => new(value => Message = value);
        public void Dispose() => Stop.Dispose();
    }

    private readonly Lock kubeGate = new();
    private KubeProfiles? kubeProfiles;
    private KubeProgress? kubeRun;
    internal Func<KubeProfiles> OpenKubernetes { get; init; }
    private bool checkedLegacy;

    private void LoadKubernetes(KubeProfiles profiles)
    {
        profiles.Catalog(() => Account.State, Account.Edit, id => CloseWorkspaces(id),
            teams.Values.OrderBy(t => t.Collection.Id, StringComparer.Ordinal).ToArray());
        checkedLegacy = true;
    }

    private void MigrateKubernetes()
    {
        lock (gate)
        lock (kubeGate)
        {
            if (checkedLegacy) return;
            if (store.Root != null && File.Exists(Path.Combine(store.Root, "kubernetes", "profiles.dat")))
                LoadKubernetes(kubeProfiles ?? OpenKubernetes());
            checkedLegacy = true;
        }
    }

    private void ResetKubernetes(bool preserve)
    {
        lock (kubeGate)
        {
            kubeRun?.Stop.Cancel();
            if (preserve) DetachWorkspaces();
            else CloseWorkspaces();
            kubeProfiles?.Close();
        }
    }

    private async Task<object?> KubernetesCommand(string method, JsonElement value, BrokerChannel? source)
    {
        var work = await KubernetesCommandCore(method, value, source);
        return work is Task<object?> pending ? await pending : work;
    }

    private async Task<object?> KubernetesCommandCore(string method, JsonElement value, BrokerChannel? source)
    {
        Task<string> result;
        KubeProgress progress;
        lock (gate)
        lock (kubeGate)
        {
            if (source != channel) throw new UnauthorizedAccessException();
            var closed = source?.Closed ?? default;
            closed.ThrowIfCancellationRequested();
            if (method == "kube.close")
            {
                kubeRun?.Stop.Cancel();
                kubeProfiles?.Close();
                return true;
            }
            RequireUnlocked();
            if (method == "kube.progress")
                return kubeRun?.Id == value.GetGuid() ? new KubeStatus(kubeRun.Message) : null;
            if (method == "kube.cancel")
            {
                if (kubeRun?.Id == value.GetGuid()) kubeRun.Stop.Cancel();
                return true;
            }
            if (kubeRun != null && method is not ("kube.list" or "kube.groups" or "kube.routes" or "kube.exchange"))
                throw new InvalidOperationException("A Kubernetes query is already running.");
            if (kubeProfiles == null)
            {
                var profiles = kubeProfiles = OpenKubernetes();
                profiles.SharedGroups = new SharedKubeGroups(Account);
                profiles.RoutedQuery = RunRoutedQuery;
                closed.Register(() =>
                {
                    lock (kubeGate)
                    {
                        profiles.Close();
                        if (kubeProfiles == profiles) kubeProfiles = null;
                    }
                });
            }
            closed.ThrowIfCancellationRequested();
            LoadKubernetes(kubeProfiles);
            switch (method)
            {
                case "kube.resume": return ResumeWorkspaces();
                case "kube.routes": return KubernetesRoutes();
                case "kube.connect": return StartWorkspace(kubeProfiles, value.Deserialize<KubeEdit>()!, source);
                case "kube.client":
                    progress = kubeRun = new(value.GetGuid(), closed);
                    progress.Stop.CancelAfter(TimeSpan.FromSeconds(30));
                    result = CheckKubernetesClient(kubeProfiles.WorkspaceRoot, progress.Stop.Token);
                    break;
                case "kube.exchange": return ExchangeWorkspace(value.Deserialize<WorkspaceMessage>()!, closed);
                case "kube.groups": return kubeProfiles.Groups();
                case "kube.list": return kubeProfiles.List();
                case "kube.unlock": return UnlockKubernetes(kubeProfiles, value);
                case "kube.create": return CreateKubernetes(kubeProfiles, value);
                case "kube.protect": return ProtectKubernetes(kubeProfiles, value);
                case "kube.import": return kubeProfiles.Import(value.GetBytesFromBase64());
                case "kube.duplicate":
                    var copy = value.Deserialize<KubeSelection>()!;
                    return kubeProfiles.Duplicate(copy.Id, copy.Generation);
                case "kube.save":
                    var edit = value.Deserialize<KubeEdit>()!;
                    var previous = kubeProfiles.List().FirstOrDefault(p => p.Id == edit.Id);
                    var saved = kubeProfiles.Save(edit);
                    if (previous != null && (previous.Context != edit.Context || previous.SshConnectionId != edit.SshConnectionId))
                        CloseWorkspaces(edit.Id);
                    return saved;
                case "kube.remove":
                    var deletion = value.Deserialize<KubeSelection>()!;
                    if (!kubeProfiles.List().Any(p => p.Id == deletion.Id && p.Generation == deletion.Generation &&
                        p.Revision == deletion.Revision && p.CanEdit))
                        throw new InvalidOperationException("Saved data changed. Review the cluster before deleting it.");
                    var remaining = kubeProfiles.Remove(deletion.Id);
                    CloseWorkspaces(deletion.Id);
                    kubeProfiles.ClearPreferences(deletion.Id);
                    return remaining;
                case "kube.run":
                    var command = value.Deserialize<KubeRun>()!;
                    if (command.Profile.SshConnectionId is { } routeId && !KubernetesRoutes().Any(r => r.Id == routeId))
                        throw new InvalidDataException("This SSH route is unavailable. Select a new route.");
                    progress = kubeRun = new(command.Id, closed);
                    progress.Stop.CancelAfter(TimeSpan.FromMinutes(4));
                    result = kubeProfiles.RunAsync(command.Profile, command.Action, progress.Callbacks, progress.Stop.Token);
                    break;
                default: throw new InvalidDataException("Unknown Kubernetes action.");
            }
        }
        try
        {
            var response = await result;
            progress.Stop.Token.ThrowIfCancellationRequested();
            RequireUnlocked();
            return new KubeReply(KubeOutcome.Completed, response);
        }
        catch (OperationCanceledException) { return new KubeReply(KubeOutcome.Cancelled); }
        catch (ToolUnavailableException error) { return new KubeReply(KubeOutcome.ToolUnavailable, error.Message, error.Failure); }
        catch (Exception)
        {
            // Native clients, TLS and certificate parsers can include private data in errors.
            throw new InvalidOperationException("Unable to query this cluster. Check connectivity, trust and access.");
        }
        finally
        {
            lock (kubeGate)
            {
                kubeRun = null;
                progress.Dispose();
            }
        }
    }

    private async Task<string> CheckKubernetesClient(string root, CancellationToken token)
    {
        // Yield before checking the file system or launching a process under the broker locks.
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        await CheckWorkspaceClient(root, token);
        return "";
    }
}
