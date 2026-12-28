using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH;

internal enum AgentMode { Off, Selected, All }
internal sealed record ForwardChoice(AgentMode Mode, string[] Keys, AgentOrigin? Origin = null)
{
    internal static ForwardChoice Off { get; } = new(AgentMode.Off, []);
}
internal sealed record ForwardGrant(string Connection, string Host, int Port, string? Login,
    string User, ForwardChoice Choice, string? Collection = null, string? Via = null, JumpHop[]? Route = null)
{
    internal static ForwardGrant Bind(SyncedConnection target, ForwardChoice choice, string? collection = null) =>
        new(target.Id, target.Host, target.Port, target.IdentityId, target.Username, choice, collection, target.ViaId);

    internal bool Matches(SyncedConnection? target) => target is { Protocol: "ssh" } &&
        Connection == target.Id && Host == target.Host && Port == target.Port &&
        Login == target.IdentityId && User == target.Username && Via == target.ViaId;
}

internal sealed record AgentSettings(bool Windows, bool Wsl, string[] Keys, string[] WslKeys,
    AgentCallerPolicy Policy, Dictionary<string, string>? Versions = null, long Revision = 0,
    bool KeepInTray = false)
{
    internal static AgentSettings Default { get; } = new(false, false, [], [], new());
    internal bool WantsTray() => KeepInTray && (Windows || Wsl);
    internal const string WslConflict = "These application rules block WSL. Turn off WSL or choose Ask about unknown applications and clear the Windows restrictions.";
    internal static bool AllowsWsl(AgentCallerPolicy policy) =>
        policy.Mode is AgentCallerMode.Prompt or AgentCallerMode.Off &&
        !policy.TrustedOnly && !policy.BlockAi && !policy.BlockCodex && !policy.BlockSandbox && !policy.BlockRestricted;
}
internal sealed record ExportAliases(bool Wsl, string[] Connections);
internal sealed record AgentIdentity(string Id, string Label, string Fingerprint, string Version = "");
internal sealed record RequestForwarding(string Id, string? Collection = null, AgentOrigin? Origin = null);
internal sealed record AgentPicker(ForwardChoice Choice, AgentIdentity[] Keys);

internal sealed partial class CredentialBroker
{
    private readonly TrustedShells shells = new();
    private readonly SemaphoreSlim prompts = new(1, 1);
    private volatile AgentSettings settings;
    private AgentEndpoint? windows, linux;
    private volatile AgentCodec? localKeys, linuxKeys;
    private readonly Dictionary<string, ForwardGrant> policies = [];
    private const string PolicyKey = "ssh-agent.forward.";

    private string VersionOf(string id) => VersionOf(Account.State, id);

    private static string VersionOf(SyncState state, string id)
    {
        return state.Snapshot.Records.TryGetValue("Identity:" + id, out var values)
            && !state.Conflicts.Contains("Identity:" + id)
            ? state.VaultId + ":" + VaultSnapshot.Visible(values).Dot : "";
    }

    internal SyncedIdentity? Personal(string id) => Account.State.Identities.SingleOrDefault(x => x.Id == id);

    private AgentCodec Local(string[] keys, Dictionary<string,string> versions)
    {
        var selected = keys.Distinct().Select(id => Personal(id) ??
            throw new InvalidOperationException("A selected identity is unavailable. Review your agent keys.")).ToArray();
        SyncedIdentity? Current(string id) => !locked && versions.TryGetValue(id, out string? stamp)
            && stamp.Length > 0 && stamp == VersionOf(id) ? Personal(id) : null;
        if (selected.Any(x => Current(x.Id) == null)) throw new InvalidOperationException("Review changed agent keys.");
        return AgentCodec.Create(selected, Current);
    }

    // A prompt can save a rule while the dialog or broker confirmation is open.
    // Never replace that policy, or silently approve a key updated by sync.
    private Dictionary<string, string> ReviewedVersions(AgentSettings next)
    {
        if (next.Wsl && !AgentSettings.AllowsWsl(next.Policy))
            throw new InvalidOperationException(AgentSettings.WslConflict);
        if (next.Revision != settings.Revision)
            throw new InvalidOperationException("Application rules changed. Reopen SSH agent settings and review the latest rules.");
        var keys = (next.Windows ? next.Keys : []).Concat(next.Wsl ? next.WslKeys : []).Distinct();
        var versions = keys.ToDictionary(id => id, VersionOf);
        if (versions.Any(pair => pair.Value.Length == 0 || next.Versions?.GetValueOrDefault(pair.Key) != pair.Value))
            throw new InvalidOperationException("An agent key changed. Reopen SSH agent settings and review the fingerprints.");
        return versions;
    }

    private void ConfigureAgent(AgentSettings next, bool saving)
    {
        lock (gate)
        {
            RequireUnlocked();
            var versions = ReviewedVersions(next);
            var native = next.Windows ? Local(next.Keys, versions) : null;
            var wsl = next.Wsl ? Local(next.WslKeys, versions) : null;
            if (next.Wsl) AgentWsl.PublishVersion(Path.Combine(Paths.Root, "agent"), AgentWsl.PackageVersion());
            if (next.Windows) windows ??= new(false, External);
            if (next.Wsl) linux ??= new(true, External);
            if (saving)
            {
                next = next with { Versions = versions, Revision = next.Revision + 1 };
                store.Set("ssh-agent", next);
                RevokeTickets();
                shells.Revoke();
            }
            localKeys = native;
            linuxKeys = wsl;
            settings = next;
            if (!next.Windows) { windows?.Dispose(); windows = null; }
            if (!next.Wsl) { linux?.Dispose(); linux = null; }
        }
    }

    private void ResumeAgent()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { ConfigureAgent(settings, false); }
        catch (Exception ex) { PauseAgent(); Paths.Log(ex); }
    }

    private void PauseAgent()
    {
        localKeys = linuxKeys = null;
        windows?.Dispose();
        linux?.Dispose();
        windows = linux = null;
        shells.Revoke();
    }

    private async Task<byte[]> External(AgentPeer peer, byte[] packet, CancellationToken token)
    {
        var (op, key) = AgentCodec.Operation(packet);
        var codec = peer.Wsl ? linuxKeys : localKeys;
        if (locked || codec == null || op.Length == 0 || !peer.IsAlive || channel is not { } control)
            return AgentCodec.Reject(packet);
        if (key.Length > 0 && !codec.Keys.Any(x => x.Fingerprint == key)) return [5];
        var caller = (AgentCaller)(peer.Cache ??= AgentCaller.Open(peer.Pid, peer.Created, shells, peer.Wsl, peer.WslInfo));
        await prompts.WaitAsync(token);
        try
        {
            var current = settings;
            AgentCallerRule? toSave = null;
            if (!await caller.AuthorizeAsync(current.Policy, op, key,
                request => control.Request<AgentCallerAnswer>("approve", request, token), rule => toSave = rule, token))
            {
                if (toSave is { Allow: false } denied) Remember(current, denied);
                return [5];
            }
            bool Valid() => !locked && peer.IsAlive && caller.IsAlive && settings == current &&
                codec == (peer.Wsl ? linuxKeys : localKeys) && channel == control && !token.IsCancellationRequested;
            if (!Valid()) return [5];
            var reply = codec.Reply(packet);
            if (!Valid()) return [5];
            if (toSave != null && reply[0] is 12 or 14) Remember(current, toSave);
            return reply;
        }
        finally { prompts.Release(); }
    }

    private void Remember(AgentSettings expected, AgentCallerRule rule)
    {
        lock (gate)
        {
            if (locked || expected != settings) return;
            var next = settings with { Policy = settings.Policy.WithRule(rule), Revision = settings.Revision + 1 };
            store.Set("ssh-agent", next);
            settings = next;
        }
    }

    private static string PolicyId(string id, string? team) =>
        (team == null ? "personal" : Guid.Parse(team).ToString("N")) + "." + Guid.Parse(id).ToString("N");

    private IReadOnlyList<SyncedConnection>? ForwardConnections(string? collection) => collection == null
        ? Account.State.Connections : teams.GetValueOrDefault(collection)?.Connections;

    private static bool MatchesRoute(ForwardGrant grant, IReadOnlyList<SyncedConnection>? available)
    {
        var target = available?.SingleOrDefault(c => c.Id == grant.Connection);
        // Legacy grants have no reviewed route, including for a direct connection.
        return grant.Matches(target) && target != null && available != null &&
            JumpRoute.Same(grant.Route, JumpRoute.Capture(target, available));
    }

    private ForwardGrant? Policy(SyncedConnection target, string? collection)
    {
        lock (gate)
        {
            string index = PolicyId(target.Id, collection);
            if (!policies.TryGetValue(index, out var entry))
            {
                entry = store.Get<ForwardGrant>(PolicyKey + index);
                if (entry == null) return null;
                policies[index] = entry;
            }
            if (entry.Matches(target) && MatchesRoute(entry, ForwardConnections(collection))) return entry;
            policies.Remove(index);
            store.Remove(PolicyKey + index);
            return null;
        }
    }

    private void ReconcilePermissions()
    {
        foreach (var (id, entry) in policies.ToArray())
        {
            bool keep = entry.Route != null && (entry.Collection == null
                ? MatchesRoute(entry, last.Connections)
                : last.Collections.Any(link => link.Id == entry.Collection) &&
                    // A shared route is checked when a fresh team view is available.
                    // An unavailable collection cannot launch or use its grant.
                    (!teams.TryGetValue(entry.Collection, out var team) || MatchesRoute(entry, team.Connections)));
            if (keep) continue;
            policies.Remove(id);
            store.Remove(PolicyKey + id);
        }
        RevalidateForwards();
    }

    private void RevalidateForwards()
    {
        foreach (var session in connections.Values) session.RevalidateForward();
    }

    private TeamView? Collection(string? id) => id == null ? null : teams.TryGetValue(id, out var view) ? view :
        throw new InvalidOperationException("Refresh this shared collection.");

    private IEnumerable<SyncedIdentity> Candidates(TeamView? shared) =>
        Account.State.Identities.Concat(shared == null ? [] : Collection(shared.Collection.Id)!.Identities).DistinctBy(i => i.Id)
            .Where(i => i.PrivateKey.Length != 0 && !Account.State.Conflicts.Contains("Identity:" + i.Id));

    private AgentIdentity[] PublicKeys(TeamView? shared)
    {
        var snapshot = Account.State;
        return Candidates(shared).Select(i =>
        {
            try { return new AgentIdentity(i.Id, i.Name, AgentCodec.Create([i], _ => i).Keys.Single().Fingerprint,
                VersionOf(snapshot, i.Id)); }
            catch (InvalidOperationException) { return new AgentIdentity(i.Id, i.Name, "Key unavailable · check the saved passphrase"); }
        }).ToArray();
    }

    private async Task<AgentPicker> PickAgent(RequestForwarding request, CancellationToken token)
    {
        TeamView? shared;
        ForwardChoice? choice;
        lock (gate)
        {
            RequireUnlocked();
            shared = Collection(request.Collection);
            var target = (shared?.Connections ?? Account.State.Connections).SingleOrDefault(x => x.Id == request.Id);
            choice = target == null ? null : Policy(target, request.Collection)?.Choice;
        }
        // Reading the stored grant must work even with the native agent offline.
        if (Hosted(request.Origin)) return new(choice ?? ForwardChoice.Off, PublicKeys(shared));
        using var native = await ConnectAgent(request.Origin!, token);
        RequireUnlocked();
        return new(choice ?? ForwardChoice.Off,
            native.Keys.Select(k => new AgentIdentity(k.Id, k.Label, k.Fingerprint)).ToArray());
    }

    private static bool Hosted(AgentOrigin? origin) => origin == null || origin == new AgentOrigin();

    internal Func<AgentOrigin, CancellationToken, Task<NativeAgent>> ConnectAgent { get; init; } = NativeAgent.Connect;

    private async Task<NativeAgent> OpenNative(ForwardChoice choice, CancellationToken token)
    {
        var agent = await ConnectAgent(choice.Origin!, token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (choice.Mode == AgentMode.Selected) agent.Select(choice.Keys);
            if (agent.Keys.Count == 0) throw new InvalidOperationException("The SSH agent has no supported keys.");
            return agent;
        }
        catch { agent.Dispose(); throw; }
    }

    private async Task SetForwarding(ForwardGrant input, CancellationToken token, long grants)
    {
        var choice = input.Choice;
        if (!Enum.IsDefined(choice.Mode))
            throw new InvalidOperationException("Review the destination before enabling forwarding.");
        string id = PolicyId(input.Connection, input.Collection);
        if (choice.Mode == AgentMode.Off)
        {
            // Revocation must not depend on an available destination, route or agent.
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                RequireUnlocked();
                RevokeTickets();
                store.Remove(PolicyKey + id);
                policies.Remove(id);
                foreach (var session in connections.Values) session.Withdraw(input.Connection, input.Collection);
            }
            return;
        }

        TeamView? shared;
        JumpHop[] route;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            RequireUnlocked();
            if (grants != ticketGeneration) throw new OperationCanceledException();
            shared = Collection(input.Collection);
            var available = shared?.Connections ?? Account.State.Connections;
            var target = available.SingleOrDefault(c => c.Id == input.Connection);
            if (!input.Matches(target) || target == null ||
                (shared?.BlockedConnections ?? Account.State.BlockedConnections).Contains(target.Id) ||
                JumpRoute.Capture(target, available) is not { } captured)
                throw new InvalidOperationException("Review the destination and jump route before enabling forwarding.");
            route = captured;
        }
        if (string.IsNullOrWhiteSpace(input.User))
            throw new InvalidOperationException("Save a username on the connection before forwarding SSH keys.");
        var reviewed = input with { Route = route };
        string source = "BoostSSH";
        if (Hosted(choice.Origin)) _ = BuildForward(reviewed, shared, () => true);
        else
        {
            using var preview = await OpenNative(choice, token);
            source = choice.Origin!.Source == AgentSource.Wsl
                ? $"WSL ({choice.Origin.Distro}, {choice.Origin.Socket})" : "the system SSH agent";
        }
        var destination = AgentPrompt.Display($"{input.User}@{input.Host}:{input.Port}");
        var keys = choice.Mode == AgentMode.All ? "all available keys, including keys added before future connections"
            : choice.Keys.Length == 1 ? "one selected key" : $"{choice.Keys.Length} selected keys";
        var path = route.Length == 0 ? "Direct connection" : "Jump route:\n" + string.Join("\n→ ", route.Select(hop =>
            AgentPrompt.Display(ConnectionAddress.Format(hop.Protocol, hop.Username, hop.Host, hop.Port))));
        // Keep the control reader available for lock and disconnect requests
        // while the independent confirmation window waits for a decision.
        if (!await Task.Run(() => Confirm($"Allow {destination} to request signatures from {AgentPrompt.Display(source)} while connected?\n\n" +
            $"{path}\n\nThis allows access to {keys}."), token)) throw new OperationCanceledException();
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            RequireUnlocked();
            if (grants != ticketGeneration || shared != Collection(input.Collection) ||
                !MatchesRoute(reviewed, ForwardConnections(input.Collection)))
                throw new InvalidOperationException("The destination, jump route or SSH agent permissions changed. Review forwarding again.");
            RevokeTickets();
            store.Set(PolicyKey + id, reviewed);
            policies[id] = reviewed;
            foreach (var session in connections.Values) session.Withdraw(input.Connection, input.Collection);
        }
    }

    private SessionForward? Forwarding(SyncedConnection target, TeamView? shared, Func<bool> valid)
    {
        var policy = Policy(target, shared?.Collection.Id);
        if (policy == null) return null;
        bool Current() => valid() && ReferenceEquals(policy, Policy(target, shared?.Collection.Id));
        var hosted = Hosted(policy.Choice.Origin) ? BuildForward(policy, shared, Current) : null;
        return new(this, policy.Choice, hosted, Current);
    }

    private AgentCodec BuildForward(ForwardGrant policy, TeamView? shared, Func<bool> valid)
    {
        bool all = policy.Choice.Mode == AgentMode.All;
        var records = Candidates(shared).Where(x => all || policy.Choice.Keys.Contains(x.Id)).ToArray();
        if (!all && records.Length != policy.Choice.Keys.Length)
            throw new InvalidOperationException("A selected key is unavailable. Review forwarded keys.");
        var revisions = records.ToDictionary(x => x.Id, x => VersionOf(x.Id));
        var result = AgentCodec.Create(records, id => !locked && valid() && revisions[id] == VersionOf(id) ?
            Candidates(shared).SingleOrDefault(i => i.Id == id) : null, all);
        if (result.Keys.Count == 0) throw new InvalidOperationException("Add a usable private key to Identities before forwarding.");
        return result;
    }

    private object AgentCommand(string method, JsonElement data, Caller caller)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        switch (method)
        {
            case "agent.keys": return PublicKeys(null);
            case "agent.save":
                var choice = data.Deserialize<AgentSettings>()!;
                lock (gate) { CheckCaller(caller); _ = ReviewedVersions(choice); }
                if ((choice.Windows || choice.Wsl) && !Confirm("Allow SSH agent access with the selected keys and application rules?"))
                    throw new OperationCanceledException();
                lock (gate)
                {
                    CheckCaller(caller);
                    ConfigureAgent(choice, true);
                    return settings;
                }
            case "shell":
                var reviewed = settings;
                if (windows == null || localKeys == null) throw new InvalidOperationException("Enable the Windows agent and select keys first.");
                if (!Confirm("Open a trusted PowerShell window? Programs started inside it can use the permitted SSH keys."))
                    throw new OperationCanceledException();
                lock (gate)
                {
                    CheckCaller(caller);
                    if (reviewed != settings || windows == null || localKeys == null)
                        throw new InvalidOperationException("SSH agent settings changed. Review the selected keys again.");
                    shells.Launch(windows.Name);
                }
                return true;
            case "wsl.install":
                if (linuxKeys == null) throw new InvalidOperationException("Save your WSL agent settings first.");
                return AgentWsl.Install(Path.Combine(Paths.Root, "agent"));
            case "aliases":
                var export = data.Deserialize<ExportAliases>()!;
                return AgentEndpoint.Export(Path.Combine(Paths.Root, "agent"),
                    Account.State.Connections.Where(x => export.Connections.Contains(x.Id)
                        && !Account.State.BlockedConnections.Contains(x.Id) && x.IdentityId is { } id
                        && settings.Versions?.GetValueOrDefault(id) == VersionOf(id)),
                    (export.Wsl ? linuxKeys : localKeys) ?? throw new InvalidOperationException("Enable the agent first."), export.Wsl);
            default: throw new InvalidDataException("Unknown broker operation.");
        }
    }
}
