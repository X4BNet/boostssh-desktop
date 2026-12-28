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
    private readonly object gate = new();
    private readonly Dictionary<string, (LoginRequest Request, long Issued)> tickets = [];
    private readonly ConcurrentDictionary<Guid, BrokerLogin> connections = new();
    private volatile BrokerChannel? channel;
    private volatile bool locked;
    private long revision = 1;
    private long accessGeneration;
    private SyncState last;
    private readonly ConcurrentDictionary<string, TeamView> teams = new();
    private readonly SemaphoreSlim serial = new(1, 1);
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
        Account.Changed += StateChanged;
        PublishSearch();
        settings = profiles.Get<AgentSettings>("ssh-agent") ?? AgentSettings.Default;
    }

    private void StateChanged()
    {
        lock (gate)
        {
            if (last == Account.State) return;
            last = Account.State;
            revision++;
            tickets.Clear();
            foreach (var (id, current) in teams)
                if (!last.Collections.Contains(current.Collection)) teams.TryRemove(id, out _);
            ReconcilePermissions();
            PublishSearch();
        }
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
            changePin = false;
            tickets.Clear();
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

    internal AccountView View()
    {
        RequireUnlocked();
        if (!checkedLegacy && serial.Wait(0))
            try { MigrateKubernetes(); }
            finally { serial.Release(); }
        lock (gate) return new(last.WindowProjection().Export(), last.IsLinked,
            Account.Status, Account.CanSignOut, revision);
    }

    private void CheckVersion(long expected)
    {
        if (expected != revision) throw new InvalidOperationException("The address book changed. Review the connection again.");
    }

    internal async Task<object?> Invoke(string method, JsonElement value, BrokerChannel? source = null)
    {
        T Read<T>() => value.Deserialize<T>()!;
        if (method.StartsWith("kube.", StringComparison.Ordinal)) return await KubernetesCommand(method, value, source);
        if (method == "cancel") { Account.CancelSignIn(); return true; }
        if (method == "lock") { Lock(); return true; }
        if (method == "setting.read") return Setting(Read<string>());
        if (method == "unlock") return Unlock(Read<string>());
        RequireUnlocked();
        if (method == "setting.write") return SaveSetting(Read<ProfileSetting>());
        if (method == "issue") return Issue(Read<LoginRequest>());
        if (method == "agent.get") return settings;
        if (method == "view") return View();
        // A slow WSL preview must never hold the profile write lock. The picker
        // returns public data only. Saving reopens the agent and checks the grant.
        if (method == "forward.get") return await PickAgent(Read<RequestForwarding>(), source?.Closed ?? default);
        if (!await serial.WaitAsync(0)) throw new InvalidOperationException("Sync in progress. Please try again when it completes.");
        try
        {
            switch (method)
            {
                case "edit":
                    await EditAccount(Read<EditBatch>(), source);
                    break;
                case "backup":
                    MigrateKubernetes();
                    var file = Read<BackupRequest>();
                    long generation;
                    lock (gate) generation = accessGeneration;
                    if (file.Export && !Confirm("Export saved credentials to an encrypted file?\n\n" + file.File))
                        throw new OperationCanceledException();
                    await Account.Backup(file.File, file.Password, file.Export,
                        (previous, next, publish) => CommitImported(previous, next, publish, source, generation),
                        source?.Closed ?? default);
                    break;
                case "signout": Account.SignOut(); teams.Clear(); break;
                case "sync":
                    MigrateKubernetes();
                    var options = Read<SyncRequest>();
                    await Account.Run(options.Interactive, !options.Choose ? null : async vaults =>
                    {
                        var selection = await source!.Request<VaultSelection?>("vaults", vaults);
                        return selection == null ? null : (selection.Vault, selection.Code);
                    }, options.Recovery);
                    break;
                case "team":
                    var request = Read<TeamRequest>();
                    CheckVersion(request.Revision);
                    if (request.Action == "publish" && request.Include && !Confirm("Publish credentials to this shared collection?\n\n" +
                        Account.State.Collections.Single(x => x.Id == request.Id).Name))
                        throw new OperationCanceledException();
                    TeamView? loaded;
                    try { loaded = await Account.TeamOperation(request); }
                    catch { teams.TryRemove(request.Id, out _); RevalidateForwards(); throw; }
                    if (loaded == null) return null;
                    lock (gate)
                    {
                        RequireUnlocked();
                        if (source != channel) throw new OperationCanceledException();
                        teams[loaded.Collection.Id] = loaded;
                        RevalidateForwards();
                        return CollectionView.From(loaded);
                    }
                case "transcript": return await Transfer(Read<TransferRequest>());
                case "forward.save":
                    await SetForwarding(Read<ForwardGrant>(), source?.Closed ?? default);
                    return true;
                default: return AgentCommand(method, value);
            }
            return View();
        }
        finally { serial.Release(); }
    }

    private async Task EditAccount(EditBatch edits, BrokerChannel? source)
    {
        SyncState previous;
        long generation;
        lock (gate)
        {
            RequireUnlocked();
            CheckVersion(edits.Revision);
            previous = Account.State;
            generation = accessGeneration;
            CheckCaller(previous);
        }
        void CheckCaller(SyncState starting)
        {
            RequireUnlocked();
            if (source != channel || source?.Closed.IsCancellationRequested == true ||
                generation != accessGeneration || starting != previous || previous != Account.State)
                throw new OperationCanceledException("Edit approval expired. Review the change again.");
        }
        // A synchronous confirmation must not occupy the control reader: the
        // same desktop must still be able to lock while its prompt is open.
        await Task.Run(() =>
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
            }, (starting, next, publish) =>
            {
                lock (gate) CheckCaller(starting);
                ConfirmNewBindings(previous, next, retained);
                lock (gate)
                {
                    CheckCaller(starting);
                    publish();
                }
            });
        });
    }

    private void CommitImported(SyncState previous, SyncState next, Action publish,
        BrokerChannel? source, long generation)
    {
        void CheckCaller()
        {
            RequireUnlocked();
            if (source != channel || source?.Closed.IsCancellationRequested == true ||
                generation != accessGeneration || previous != Account.State)
                throw new OperationCanceledException("Import approval expired. Import the file again.");
        }
        lock (gate) CheckCaller();
        ConfirmNewBindings(previous, next);
        lock (gate)
        {
            CheckCaller();
            publish();
        }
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

    private async Task<Transcripts.TranscriptDrive.Outcome> Transfer(TransferRequest request)
    {
        var transfer = new Transcripts.TranscriptDrive(await Account.TranscriptClient());
        using var local = new Transcripts.TranscriptStore(Paths.Root);
        var ct = channel?.Closed ?? CancellationToken.None;
        return request.Session is Guid id ? await transfer.UploadAsync(local, id, ct)
            : await transfer.RestoreAsync(local, request.Phrase, ct);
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
        lock (gate)
        {
            RequireUnlocked();
            if (spend.Text == null || !tickets.Remove(spend.Text, out var grant) || grant.Request.Session != spend.Id
                || Expired(grant.Issued)) throw new InvalidOperationException("Connection approval expired. Connect again.");
            CheckVersion(grant.Request.Revision);
            request = grant.Request;
        }
        var login = new BrokerLogin(this, request);
        var start = login.Prepare();
        lock (gate)
        {
            RequireUnlocked();
            CheckVersion(request.Revision);
            if (!connections.TryAdd(spend.Id, login)) throw new InvalidOperationException("This connection is already open.");
        }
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
        shells.Dispose();
        store.Dispose();
    }
}
