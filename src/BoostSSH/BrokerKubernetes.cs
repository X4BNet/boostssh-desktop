using System.Text.Json;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;

namespace BoostSSH;

internal sealed record KubeRun(Guid Id, KubeEdit Profile, Query Action);
internal sealed record KubeStatus(string? Message, ToolDownload? Pending);
internal sealed record KubeDecision(Guid Id, bool Allow);
internal enum KubeOutcome { Completed, Cancelled, ToolUnavailable }
internal sealed record KubeReply(KubeOutcome Outcome, string? Output = null);

// The launcher sees only display metadata and results. A newly selected file is
// sent once on import. It is never requested again for an edit or query.
internal sealed class BrokerKubernetes(BrokerChannel broker, Action? changed = null) : IKubeProfiles
{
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
    public KubeProfileView[] Remove(Guid id) => broker.Call<KubeProfileView[]>("kube.remove", id);

    public void Close()
    {
        try { broker.Call<bool>("kube.close"); }
        catch (Exception e) when (broker.Closed.IsCancellationRequested || e is InvalidOperationException) { }
    }

    public async Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var run = new KubeRun(Guid.NewGuid(), edit, query);
        var result = broker.Request<KubeReply>("kube.run", run);
        string? last = null;
        while (!result.IsCompleted)
        {
            await Task.WhenAny(result, Task.Delay(300, token));
            if (result.IsCompleted) break;
            if (token.IsCancellationRequested)
            {
                await broker.Request<bool>("kube.cancel", run.Id);
                break;
            }
            var status = await broker.Request<KubeStatus?>("kube.progress", run.Id);
            if (status?.Message is { } message && last != message) progress.Report(last = message);
            if (status?.Pending is { } tool)
            {
                using var question = CancellationTokenSource.CreateLinkedTokenSource(token, broker.Closed);
                bool allow = false;
                try
                {
                    var decision = progress.ConfirmDownload(tool, question.Token);
                    // Dismiss the prompt if the broker locks or ends this query.
                    if (await Task.WhenAny(decision, result) == result)
                    {
                        await question.CancelAsync();
                        break;
                    }
                    allow = await decision;
                }
                finally
                {
                    if (!result.IsCompleted)
                        await broker.Request<bool>("kube.download", new KubeDecision(run.Id, allow && !question.IsCancellationRequested));
                }
            }
        }
        try
        {
            return await result switch
            {
                { Outcome: KubeOutcome.Completed, Output: { } text } => text,
                { Outcome: KubeOutcome.Cancelled } => throw new OperationCanceledException(token),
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
        internal volatile ToolDownload? Pending;
        internal readonly TaskCompletionSource<bool> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal QueryProgress Callbacks => new(value => Message = value, (tool, cancel) =>
        {
            // Each read-only query can need a single tool. No approval persists between queries.
            Pending = tool;
            return Decision.Task.WaitAsync(cancel);
        });
        public void Dispose() => Stop.Dispose();
    }

    private readonly Lock kubeGate = new();
    private KubeProfiles? kubeProfiles;
    private KubeProgress? kubeRun;
    internal Func<KubeProfiles> OpenKubernetes { get; init; } = () => new(Paths.Root);

    private void ResetKubernetes()
    {
        lock (kubeGate)
        {
            kubeRun?.Stop.Cancel();
            kubeProfiles?.Close();
        }
    }

    private async Task<object?> KubernetesCommand(string method, JsonElement value, BrokerChannel? source)
    {
        bool editing = method == "kube.save";
        if (editing && !await serial.WaitAsync(0))
            throw new InvalidOperationException("Sync in progress. Please try again when it completes.");
        try { return await KubernetesCommandCore(method, value, source); }
        finally { if (editing) serial.Release(); }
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
                ResetKubernetes();
                return true;
            }
            RequireUnlocked();
            if (method == "kube.progress")
                return kubeRun?.Id == value.GetGuid() ? new KubeStatus(kubeRun.Message, kubeRun.Pending) : null;
            if (method == "kube.download")
            {
                var answer = value.Deserialize<KubeDecision>()!;
                if (kubeRun?.Id != answer.Id || kubeRun.Pending == null) return false;
                kubeRun.Pending = null;
                return kubeRun.Decision.TrySetResult(answer.Allow);
            }
            if (method == "kube.cancel")
            {
                if (kubeRun?.Id == value.GetGuid()) kubeRun.Stop.Cancel();
                return true;
            }
            if (kubeRun != null && method is not ("kube.list" or "kube.groups"))
                throw new InvalidOperationException("A Kubernetes query is already running.");
            if (kubeProfiles == null)
            {
                var profiles = kubeProfiles = OpenKubernetes();
                profiles.SharedGroups = new SharedKubeGroups(Account);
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
            switch (method)
            {
                case "kube.groups": return kubeProfiles.Groups();
                case "kube.list": return kubeProfiles.List();
                case "kube.import": return kubeProfiles.Import(value.GetBytesFromBase64());
                case "kube.save": return kubeProfiles.Save(value.Deserialize<KubeEdit>()!);
                case "kube.remove": return kubeProfiles.Remove(value.GetGuid());
                case "kube.run":
                    var command = value.Deserialize<KubeRun>()!;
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
        catch (ToolUnavailableException) { return new KubeReply(KubeOutcome.ToolUnavailable); }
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
}
