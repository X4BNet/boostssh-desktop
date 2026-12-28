using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH;

internal sealed record LoginRequest(Guid Session, SyncedConnection Target, long Revision,
    string? Startup = null, ForwardTarget[]? Forwards = null, string? Collection = null);

internal sealed record TransferRequest(Guid? Session, string Phrase);

// Runs only in the headless supervisor. The control link is private to one
// launch generation. Agents never receive the ability to call these methods.
internal sealed partial class CredentialBroker : IDisposable
{
    private readonly Profiles store;
    internal readonly Account Account;
    private readonly TimeProvider clock;
    // Publication, authorization and ticket invalidation share one ordering point.
    // Acquire this before kubeGate. Never hold it over Drive I/O or a prompt.
    private object gate => Account.StateGate;
    private CancellationTokenSource access = new();
    private readonly record struct Caller(BrokerChannel? Source, long Generation, CancellationToken Token);
    private readonly Dictionary<string, (LoginRequest Request, long Issued)> tickets = [];
    private readonly ConcurrentDictionary<Guid, BrokerLogin> connections = new();
    private volatile BrokerChannel? channel;
    private volatile bool locked;
    private long revision = 1;
    private long accessGeneration;
    private long ticketGeneration;
    private SyncState last;
    private readonly ConcurrentDictionary<string, TeamView> teams = new();
    private bool changePin;
    internal Func<string,bool> Confirm { get; init; } = message =>
        OperatingSystem.IsLinux() ? BrokerConfirmation.Ask(message) :
        MessageBoxW(0, message, "BoostSSH · Credential access", 0x00050134) == 6;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint parent, string text, string title, uint flags);

    internal CredentialBroker(Profiles profiles, TimeProvider? time = null)
    {
        store = profiles;
        OpenKubernetes = () => new(profiles.Root ?? Paths.Root);
        Account = new Account(profiles) { AutoSchedule = false };
        last = Account.State;
        clock = time ?? TimeProvider.System;
        locked = profiles.Get<LockCode>("pin") != null;
        Account.StatePublished += StateChanged;
        PublishSearch();
        settings = profiles.Get<AgentSettings>("ssh-agent") ?? AgentSettings.Default;
    }

    private void StateChanged(bool contentChanged)
    {
        // Account publishes under the shared gate. Receipts alone must not
        // invalidate the saved data that editors and pending logins reviewed.
        last = Account.State;
        if (!contentChanged) return;
        revision++;
        RevokeTickets();
        foreach (var (id, current) in teams)
            if (!last.Collections.Contains(current.Collection)) teams.TryRemove(id, out _);
        ReconcilePermissions();
        PublishSearch();
    }

    internal void Attach(BrokerChannel peer)
    {
        lock (gate)
        {
            Detach();
            channel = peer;
            locked = store.Get<LockCode>("pin") != null;
            peer.Closed.Register(() =>
            {
                lock (gate)
                    if (channel == peer) Lock(preserveKubernetes: true);
            });
            peer.Listen(async (method, argument) =>
            {
                if (peer != channel) throw new UnauthorizedAccessException();
                return await Invoke(method, argument, peer);
            });
            if (!locked) ResumeAgent();
            PublishSearch();
        }
    }

    internal void Detach()
    {
        lock (gate)
        {
            var current = channel;
            channel = null;
            current?.Dispose();
            Lock(preserveKubernetes: true);
        }
    }

    private void Lock(bool preserveKubernetes = false)
    {
        lock (gate)
        {
            locked = true;
            accessGeneration++;
            var revoked = access;
            access = new();
            _ = CancelAccess(revoked);
            changePin = false;
            RevokeTickets();
            teams.Clear();
            PauseAgent();
            ResetKubernetes(preserveKubernetes);
            foreach (var session in connections.Values) session.Revoke();
            PublishSearch();
        }
    }

    private void RequireUnlocked()
    {
        if (locked) throw new InvalidOperationException("Unlock BoostSSH to continue.");
    }

    private static async Task CancelAccess(CancellationTokenSource revoked)
    {
        using (revoked)
        {
            try { await revoked.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException error) { Paths.Log(error); }
        }
    }

    private void CheckCaller(Caller caller)
    {
        if (caller.Source != channel || caller.Source?.Closed.IsCancellationRequested == true ||
            caller.Generation != accessGeneration) throw new OperationCanceledException();
        RequireUnlocked();
    }

    private bool Unlock(string input)
    {
        var pin = store.Get<LockCode>("pin");
        if (pin != null)
        {
            bool match = pin.Verify(input, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out var next);
            store.Set("pin", next);
            if (!match) return false;
        }
        changePin = !locked;
        locked = false;
        ResumeAgent();
        PublishSearch();
        return true;
    }

    private static void CheckSetting(string name)
    {
        if (name is not ("options" or "localOpenCounts" or "collapsedGroups" or "savedSort" or "recent-connection-emoji" or "pin" or "mcp"))
            throw new UnauthorizedAccessException();
    }

    private byte[]? Setting(string name)
    {
        CheckSetting(name);
        if (name == "mcp") RequireUnlocked();
        if (name != "pin") return store.Get<byte[]>(name);
        return store.Get<LockCode>("pin") is { } pin
            ? JsonSerializer.SerializeToUtf8Bytes(new LockCode([], [], Until: pin.Until)) : null;
    }

    private bool SaveSetting(ProfileSetting setting)
    {
        CheckSetting(setting.Name);
        if (setting.Name == "pin")
        {
            if (store.Get<LockCode>("pin") != null && !changePin) throw new UnauthorizedAccessException();
            changePin = false;
        }
        if (setting.Value == null) store.Remove(setting.Name);
        else store.Set(setting.Name, setting.Value);
        if (setting.Name is "options" or "pin") PublishSearch();
        return true;
    }

    internal AccountView View() => View(null);

    private AccountView View(Caller? caller)
    {
        SyncState state;
        long version;
        Caller owner;
        lock (gate)
        {
            RequireUnlocked();
            owner = caller ?? new(channel, accessGeneration, access.Token);
            CheckCaller(owner);
            MigrateKubernetes();
            state = last;
            version = revision;
        }
        var view = state.WindowProjection().Export();
        lock (gate)
        {
            CheckCaller(owner);
            return new(view, state.IsLinked, Account.Status, Account.CanSignOut, version, state.HasPendingChanges);
        }
    }

    private void CheckVersion(long expected)
    {
        if (expected != revision) throw new InvalidOperationException("The address book changed. Review the connection again.");
    }

    internal async Task<object?> Invoke(string method, JsonElement value, BrokerChannel? source = null)
    {
        T Read<T>() => value.Deserialize<T>()!;
        if (method.StartsWith("kube.", StringComparison.Ordinal)) return await KubernetesCommand(method, value, source);
        Caller caller;
        long grants;
        lock (gate)
        {
            if (source != channel) throw new UnauthorizedAccessException();
            if (method == "cancel") { Account.CancelSignIn(); return true; }
            if (method == "lock") { Lock(); return true; }
            if (method == "setting.read") return Setting(Read<string>());
            if (method == "unlock") return Unlock(Read<string>());
            RequireUnlocked();
            caller = new(source, accessGeneration, access.Token);
            grants = ticketGeneration;
            if (method == "view" && checkedLegacy && value.ValueKind == JsonValueKind.Number &&
                value.GetInt64() == revision) return null;
            if (method == "setting.write") return SaveSetting(Read<ProfileSetting>());
            if (method == "issue") return Issue(Read<LoginRequest>());
            if (method == "agent.get") return settings;
            if (method is "sync" or "backup") MigrateKubernetes();
        }

        // Keep the control reader free even when a Drive client or confirmation
        // performs synchronous work before its first asynchronous completion.
        await Task.Yield();
        caller.Token.ThrowIfCancellationRequested();
        switch (method)
        {
            case "view": break;
            case "edit":
                await EditAccount(Read<EditBatch>(), caller);
                break;
            case "backup":
                await Backup(Read<BackupRequest>(), caller);
                break;
            case "signout":
                lock (gate)
                {
                    CheckCaller(caller);
                    Account.SignOut();
                    teams.Clear();
                    RevokeTickets();
                    RevalidateForwards();
                }
                break;
            case "sync":
                var options = Read<SyncRequest>();
                await Account.Run(options.Interactive, !options.Choose ? null : async vaults =>
                {
                    var selection = await source!.Request<VaultSelection?>("vaults", vaults, caller.Token);
                    return selection == null ? null : (selection.Vault, selection.Code);
                }, options.Recovery, caller.Token);
                break;
            case "team": return await Team(Read<TeamRequest>(), caller);
            case "transcript": return await Transfer(Read<TransferRequest>(), caller.Token);
            case "forward.get": return await PickAgent(Read<RequestForwarding>(), caller.Token);
            case "forward.save":
                // A revocation must not be overtaken by an older enable prompt.
                await SetForwarding(Read<ForwardGrant>(), caller.Token, grants);
                return true;
            default: return AgentCommand(method, value, caller);
        }
        return View(caller);
    }

    private async Task Backup(BackupRequest request, Caller caller)
    {
        if (!request.Export)
        {
            await Account.Backup(request.File, request.Password, false,
                (previous, next) => AuthorizeImport(previous, next, caller), caller.Token);
            return;
        }
        SyncState snapshot;
        long version;
        lock (gate)
        {
            CheckCaller(caller);
            snapshot = last;
            version = revision;
        }
        if (!Confirm("Export saved credentials to an encrypted file?\n\n" + request.File))
            throw new OperationCanceledException();
        lock (gate)
        {
            CheckCaller(caller);
            CheckVersion(version);
        }
        await Account.Backup(request.File, request.Password, true, null, caller.Token, snapshot);
    }

    private async Task<CollectionView?> Team(TeamRequest request, Caller caller)
    {
        void Validate()
        {
            lock (gate)
            {
                CheckCaller(caller);
                CheckVersion(request.Revision);
            }
        }
        TeamView? previous;
        string? name;
        lock (gate)
        {
            Validate();
            previous = teams.GetValueOrDefault(request.Id);
            name = request.Action == "publish" && request.Include
                ? last.Collections.Single(x => x.Id == request.Id).Name : null;
        }
        if (name != null && !Confirm("Publish credentials to this shared collection?\n\n" + name))
            throw new OperationCanceledException();
        Validate();
        TeamView? loaded;
        try { loaded = await Account.TeamOperation(request, Validate, caller.Token); }
        catch
        {
            lock (gate)
                if (caller.Generation == accessGeneration && previous != null &&
                    teams.GetValueOrDefault(request.Id) == previous)
                    UpdateTeam(request.Id, null);
            throw;
        }
        if (loaded == null) return null;
        lock (gate)
        {
            CheckCaller(caller);
            if (!last.Collections.Contains(loaded.Collection)) throw new OperationCanceledException();
            UpdateTeam(loaded.Collection.Id, loaded);
        }
        return CollectionView.From(loaded);
    }

    private void UpdateTeam(string id, TeamView? loaded)
    {
        if (loaded == null) teams.TryRemove(id, out _);
        else teams[id] = loaded;
        foreach (var pair in tickets.Where(t => t.Value.Request.Collection == id).ToArray())
            tickets.Remove(pair.Key);
        RevalidateForwards();
    }

    private void ValidateDraft(Caller caller, long version, SyncState starting)
    {
        CheckCaller(caller);
        if (revision != version || (starting != last && !SyncState.SameContent(starting, last)))
            throw new OperationCanceledException("Approval expired. Review the change again.");
    }

    private Task EditAccount(EditBatch edits, Caller caller)
    {
        SyncState previous;
        lock (gate)
        {
            CheckCaller(caller);
            CheckVersion(edits.Revision);
            previous = last;
        }
        return Task.Run(() =>
        {
            var retained = SavedCredentialOwners(previous).Keys.ToDictionary(id => id,
                id => new HashSet<string> { id });
            void Retain(string target, string origin)
            {
                if (!retained.TryGetValue(origin, out var origins)) return;
                if (!retained.TryGetValue(target, out var copies)) retained[target] = copies = [];
                // Keep provenance for this entire batch, including intermediate
                // copies and overwrites. A fresh identity must not erase approval.
                copies.UnionWith(origins);
            }
            Account.Edit(next =>
            {
                foreach (var edit in edits.Changes) edit.Apply(next, Retain);
            }, (starting, next) =>
            {
                lock (gate) ValidateDraft(caller, edits.Revision, starting);
                ConfirmNewBindings(previous, next, retained);
                return () => ValidateDraft(caller, edits.Revision, starting);
            });
        }, caller.Token);
    }

    private Action AuthorizeImport(SyncState previous, SyncState next, Caller caller)
    {
        // Account has already reconciled changes received while decrypting the
        // archive. Bind approval to that reviewed snapshot, not the start of I/O.
        long version;
        lock (gate)
        {
            version = revision;
            ValidateDraft(caller, version, previous);
        }
        ConfirmNewBindings(previous, next);
        return () => ValidateDraft(caller, version, previous);
    }

    // A connection editor can retain an existing login without seeing it.
    // A destination change for that login needs an independent broker prompt.
    private void ConfirmNewBindings(SyncState previous, SyncState next) =>
        ConfirmNewBindings(previous, next, null);

    private static Dictionary<string, string> SavedCredentialOwners(SyncState state) =>
        state.Snapshot.Records.Where(p => VaultSnapshot.Kind(p.Key) == "Identity")
            .SelectMany(p => p.Value).Select(v => v.Record).OfType<VaultRow>()
            // A conflict can hide credentials behind a blank row or a deletion.
            // Resolving it during this batch must not make those credentials new.
            .Where(row => !string.IsNullOrEmpty(row.Get("password")) ||
                !string.IsNullOrEmpty(row.Get("privatekey")) || !string.IsNullOrEmpty(row.Get("privatekeyPassword")))
            .GroupBy(row => row.Id).ToDictionary(group => group.Key,
                group => group.First().Get("nickname") ?? group.First().Get("username") ?? "");

    private void ConfirmNewBindings(SyncState previous, SyncState next,
        Dictionary<string, HashSet<string>>? retained)
    {
        var saved = SavedCredentialOwners(previous);
        if (saved.Count == 0) return;
        var previousConnections = previous.Connections;
        var nextConnections = next.Connections;
        var old = previousConnections.ToDictionary(c => c.Id);
        foreach (var target in nextConnections)
        {
            if (target.IdentityId is not { } id) continue;
            var route = JumpRoute.Capture(target, nextConnections);
            // A missing route cannot release credentials. Repairing it later
            // compares against null and requires approval. Other conflicts must
            // not hide a route change that would become usable after resolution.
            if (route == null) continue;
            string path = string.Join("\n→ ", route.Select(hop =>
                AgentPrompt.Display(ConnectionAddress.Format(hop.Protocol, hop.Username, hop.Host, hop.Port)))
                .Append(AgentPrompt.Display(ConnectionAddress.Format(target.Protocol,
                    target.Username, target.Host, target.Port))));
            IEnumerable<string> origins = retained != null && retained.TryGetValue(id, out var copies) ? copies : [id];
            foreach (var source in origins)
            {
                if (!saved.TryGetValue(source, out var name)) continue;
                bool unchanged = old.TryGetValue(target.Id, out var before) && before.Host == target.Host
                    && before.Port == target.Port && before.Protocol == target.Protocol && before.IdentityId == source
                    && before.Username == target.Username && before.ViaId == target.ViaId
                    && JumpRoute.Same(JumpRoute.Capture(before, previousConnections), route);
                if (!unchanged && !Confirm("Use the saved login “" + AgentPrompt.Display(name) +
                    "” for this destination?\n\n" + path)) throw new OperationCanceledException();
            }
        }
    }

    private async Task<Transcripts.TranscriptDrive.Outcome> Transfer(TransferRequest request, CancellationToken ct)
    {
        var transfer = new Transcripts.TranscriptDrive(await Account.TranscriptClient());
        ct.ThrowIfCancellationRequested();
        using var local = new Transcripts.TranscriptStore(Paths.Root);
        return request.Session is Guid id ? await transfer.UploadAsync(local, id, ct)
            : await transfer.RestoreAsync(local, request.Phrase, ct);
    }

    // A ticket being prepared outside the gate must also observe revocation.
    private void RevokeTickets()
    {
        ticketGeneration++;
        tickets.Clear();
    }

    internal string Issue(LoginRequest request)
    {
        lock (gate)
        {
            RequireUnlocked();
            CheckVersion(request.Revision);
            if (request.Session == Guid.Empty) throw new InvalidDataException();
            foreach (var pair in tickets.Where(e => Expired(e.Value.Issued)).ToArray()) tickets.Remove(pair.Key);
            if (tickets.Count >= 128) throw new InvalidOperationException("Too many pending connections.");
            string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            tickets.Add(ticket, (request, clock.GetTimestamp()));
            return ticket;
        }
    }

    private bool Expired(long timestamp) => clock.GetElapsedTime(timestamp) >= TimeSpan.FromSeconds(30);

    internal Packet Redeem(Packet spend)
    {
        LoginRequest request;
        long generation;
        TeamView? shared;
        lock (gate)
        {
            RequireUnlocked();
            if (spend.Text == null || !tickets.Remove(spend.Text, out var grant) || grant.Request.Session != spend.Id
                || Expired(grant.Issued)) throw new InvalidOperationException("Connection approval expired. Connect again.");
            CheckVersion(grant.Request.Revision);
            request = grant.Request;
            generation = ticketGeneration;
            shared = request.Collection is { } id ? teams.GetValueOrDefault(id) : null;
        }
        var login = new BrokerLogin(this, request);
        StartSpec start;
        try
        {
            start = login.Prepare();
            lock (gate)
            {
                RequireUnlocked();
                CheckVersion(request.Revision);
                if (generation != ticketGeneration ||
                    request.Collection is { } id && teams.GetValueOrDefault(id) != shared)
                    throw new InvalidOperationException("Connection approval expired. Connect again.");
                if (!connections.TryAdd(spend.Id, login)) throw new InvalidOperationException("This connection is already open.");
            }
        }
        catch { login.Revoke(); throw; }
        return new(Op.Open, spend.Id, request.Target.DisplayName(), Start: start, Place: spend.Place,
            Address: new("", "", Guid.TryParse(request.Target.Id, out var guid) ? guid : null));
    }

    internal void End(Guid id)
    {
        if (connections.TryRemove(id, out var login)) login.Revoke();
    }

    public void Dispose()
    {
        Detach();
        lock (kubeGate) CloseWorkspaces();
        // Keep closed-app search for profiles without an app PIN.
        if (store.Get<LockCode>("pin") == null) { locked = false; PublishSearch(); }
        Account.Dispose();
        access.Dispose();
        shells.Dispose();
        store.Dispose();
    }
}
