using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH;

internal enum AgentMode { Off, Selected, All }
internal sealed record ForwardChoice(AgentMode Mode, string[] Keys)
{
    internal static ForwardChoice Off { get; } = new(AgentMode.Off, []);
}
internal sealed record ForwardGrant(string Connection, string Host, int Port, string? Login,
    string User, ForwardChoice Choice, string? Collection = null)
{
    internal static ForwardGrant Bind(SyncedConnection target, ForwardChoice choice, string? collection = null) =>
        new(target.Id, target.Host, target.Port, target.IdentityId, target.Username, choice, collection);

    internal bool Matches(SyncedConnection? target) => target is { Protocol: "ssh" } &&
        Connection == target.Id && Host == target.Host && Port == target.Port && Login == target.IdentityId && User == target.Username;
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
internal sealed record RequestForwarding(string Id, string? Collection = null);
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
            if (next.Windows) windows ??= new(false, External);
            if (next.Wsl) linux ??= new(true, External);
            if (saving)
            {
                next = next with { Versions = versions, Revision = next.Revision + 1 };
                store.Set("ssh-agent", next);
                tickets.Clear();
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
            if (entry.Matches(target)) return entry;
            policies.Remove(index);
            store.Remove(PolicyKey + index);
            return null;
        }
    }

    private void ReconcilePermissions()
    {
        foreach (var (id, entry) in policies.ToArray())
        {
            if (entry.Collection != null || entry.Matches(last.Connections.SingleOrDefault(x => x.Id == entry.Connection))) continue;
            policies.Remove(id);
            store.Remove(PolicyKey + id);
        }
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

    private void SetForwarding(ForwardGrant input)
    {
        var shared = Collection(input.Collection);
        var target = (shared?.Connections ?? Account.State.Connections).SingleOrDefault(c => c.Id == input.Connection);
        if (!input.Matches(target) || !Enum.IsDefined(input.Choice.Mode))
            throw new InvalidOperationException("Review the destination before enabling forwarding.");
        string id = PolicyId(input.Connection, input.Collection);
        if (input.Choice.Mode != AgentMode.Off)
        {
            if (string.IsNullOrWhiteSpace(input.User))
                throw new InvalidOperationException("Save a username on the connection before forwarding SSH keys.");
            _ = BuildForward(input, shared, () => true);
            if (!Confirm($"Allow {input.User}@{input.Host}:{input.Port} to request signatures from " +
                (input.Choice.Mode == AgentMode.All ? "all available private keys" : $"{input.Choice.Keys.Length} selected keys") +
                " while a terminal is open?")) throw new OperationCanceledException();
        }
        lock (gate)
        {
            RequireUnlocked();
            tickets.Clear();
            if (input.Choice.Mode == AgentMode.Off) { store.Remove(PolicyKey + id); policies.Remove(id); }
            else { store.Set(PolicyKey + id, input); policies[id] = input; }
        }
    }

    internal AgentCodec? Forwarding(SyncedConnection target, TeamView? shared, Func<bool> valid)
    {
        var policy = Policy(target, shared?.Collection.Id);
        return policy == null ? null : BuildForward(policy, shared, () => valid()
            && ReferenceEquals(policy, Policy(target, shared?.Collection.Id)));
    }

    private AgentCodec BuildForward(ForwardGrant policy, TeamView? shared, Func<bool> valid)
    {
        bool all = policy.Choice.Mode == AgentMode.All;
        var records = Candidates(shared).Where(x => all || policy.Choice.Keys.Contains(x.Id)).ToArray();
        if (!all && records.Length != policy.Choice.Keys.Length)
            throw new InvalidOperationException("A selected key is unavailable. Review forwarded keys.");
        var revisions = records.ToDictionary(x => x.Id, x => VersionOf(x.Id));
        return AgentCodec.Create(records, id => !locked && valid() && revisions[id] == VersionOf(id) ?
            Candidates(shared).SingleOrDefault(i => i.Id == id) : null, all);
    }

    private object AgentCommand(string method, JsonElement data)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        switch (method)
        {
            case "agent.keys": return PublicKeys(null);
            case "agent.save":
                var choice = data.Deserialize<AgentSettings>()!;
                _ = ReviewedVersions(choice);
                if ((choice.Windows || choice.Wsl) && !Confirm("Allow SSH agent access with the selected keys and application rules?"))
                    throw new OperationCanceledException();
                ConfigureAgent(choice, true);
                return settings;
            case "shell":
                if (windows == null || localKeys == null) throw new InvalidOperationException("Enable the Windows agent and select keys first.");
                if (!Confirm("Open a trusted PowerShell window? Programs started inside it can use the permitted SSH keys."))
                    throw new OperationCanceledException();
                lock (gate) { RequireUnlocked(); shells.Launch(windows.Name); }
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
            case "forward.get":
                var request = data.Deserialize<RequestForwarding>()!;
                var shared = Collection(request.Collection);
                var target = (shared?.Connections ?? Account.State.Connections).SingleOrDefault(x => x.Id == request.Id);
                var selected = target == null ? null : Policy(target, request.Collection);
                return new AgentPicker(selected?.Choice ?? ForwardChoice.Off, PublicKeys(shared));
            case "forward.save": SetForwarding(data.Deserialize<ForwardGrant>()!); return true;
            default: throw new InvalidDataException("Unknown broker operation.");
        }
    }
}
