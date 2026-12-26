using System.Text;
using System.Text.Json;
using BoostSSH.Sync;
using BoostSSH.Sync.Tests;

namespace BoostSSH.Tests;

// Exercise the window and broker over their real control channel. Only the
// Drive HTTP transport is replaced. No browser, OAuth token or live key.
public sealed class BrokerSyncTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Code() => DriveSyncClient.NewRecoveryCode();
    private static SyncedIdentity Login(string origin) => new(Id(), origin, "tester",
        origin + "-fixture-password", origin + "-fixture-private-key", origin + "-fixture-phrase");

    private sealed class Desktop : IDisposable
    {
        private readonly ProfileFixture profile = new();
        private readonly PipePair pipe = new();
        private readonly HttpClient http;
        private readonly Profiles window;
        internal readonly TestDrive Drive = new();
        internal readonly CredentialBroker Broker;
        internal readonly BrokerChannel Client;
        internal readonly Account Account;
        internal readonly List<bool> Scopes = [];
        internal readonly List<string> Confirmations = [];
        internal bool Accept = true;
        internal string BackupPath => Path.Combine(profile.Folder, "encrypted.json");
        internal Profiles Storage => profile.Store;
        internal SyncState Stored => Broker.Account.State;

        internal Desktop(bool autoSchedule = false)
        {
            http = new HttpClient(Drive);
            Broker = new(profile.Store) { Confirm = text => { Confirmations.Add(text); return Accept; } };
            Broker.Account.ClientFactory = (team, checkpoint) =>
            {
                Scopes.Add(team);
                return new DriveSyncClient(http, checkpoint);
            };
            Broker.Attach(new(pipe.A));
            Client = new(pipe.B);
            window = new(Client);
            Account = new(window) { AutoSchedule = autoSchedule };
            Client.Listen(async (operation, data) =>
            {
                Assert.Equal("vaults", operation);
                var choice = await Account.ChooseVault!(data.Deserialize<DriveVault[]>()!);
                return choice is { } pair ? new VaultSelection(pair.Vault, pair.Code) : null;
            });
            Account.RefreshBroker();
        }

        internal Task Connect(string? code) => Account.Run(true, vaults =>
            Task.FromResult<(DriveVault?, string)?>(code == null ? null : (vaults.SingleOrDefault(), code)));

        internal SyncedConnection Save(SyncedIdentity login)
        {
            var target = new SyncedConnection(Id(), "Remote", "server.test", IdentityId: login.Id);
            Account.Edit(s => { s.Upsert(login); s.Upsert(target); });
            return Assert.Single(Account.State.Connections);
        }

        internal void CheckWindow(params SyncedIdentity[] sensitive)
        {
            var view = Client.Call<AccountView>("view");
            Assert.Equal(Account.Revision, view.Revision);
            Assert.Equal(Stored.IsLinked, Account.State.IsLinked);
            foreach (var state in new[] { Account.State, SyncState.Import(view.Data) })
            {
                Assert.Null(state.Data.Root);
                Assert.Null(state.Data.HeaderDigest);
                Assert.Null(state.Data.PendingUpload);
                Assert.Empty(state.Data.Received);
                Assert.Empty(state.Data.Teams);
                Assert.Empty(state.Data.DeviceRows);
                foreach (var collection in Stored.Collections)
                {
                    var link = state.ReadLink(collection.Id);
                    Assert.Empty(link.Key);
                    Assert.Null(link.Code);
                    Assert.Equal(collection, link.Public);
                }
                ClearOfSecrets(Encoding.UTF8.GetString(state.Export()), sensitive);
            }
            ClearOfSecrets(Encoding.UTF8.GetString(view.Data) + view.Status, sensitive);
        }

        public void Dispose()
        {
            Account.Dispose();
            window.Dispose();
            Client.Dispose();
            Broker.Dispose();
            pipe.Dispose();
            http.Dispose();
            profile.Dispose();
        }
    }

    private static void ClearOfSecrets(string text, params SyncedIdentity[] identities)
    {
        foreach (var id in identities)
        {
            Assert.DoesNotContain(id.Password, text);
            Assert.DoesNotContain(id.PrivateKey, text);
            Assert.DoesNotContain(id.Passphrase, text);
        }
    }

    [Fact]
    public async Task ManualBrokerSyncConsumesTheWindowEditTimer()
    {
        using var d = new Desktop(autoSchedule: true);
        await d.Connect(Code());
        d.Account.Edit(s => s.Upsert(new SyncedGroup(Id(), "Saved group")));
        await d.Account.Run(true, null);
        Assert.False(d.Stored.HasPendingChanges);
        var requests = d.Scopes.Count;
        await Task.Delay(TimeSpan.FromSeconds(6), Ct);
        Assert.Equal(requests, d.Scopes.Count);
    }

    [Fact]
    public async Task RestoreMergesOfflineChangesAndRechecksRecoveryWithoutSendingVaultRoot()
    {
        using var d = new Desktop();
        var login = Login("Phone");
        var phone = SyncState.CreateLocal();
        phone.Upsert(login);
        var code = Code();
        await d.Drive.Client.CreateAsync(code, phone, Ct);
        var desktop = Login("Desktop");
        d.Save(desktop);
        await d.Connect(null);
        Assert.False(d.Account.State.IsLinked);
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.Connect(Code()));
        Assert.False(d.Account.Busy);
        Assert.Null(d.Account.ChooseVault);
        Assert.False(d.Account.State.IsLinked);
        Assert.Equal(desktop, Assert.Single(d.Stored.Identities));
        await d.Connect(code);
        Assert.True(d.Account.State.IsLinked);
        Assert.Contains(login, d.Stored.Identities);
        Assert.Contains(desktop, d.Stored.Identities);
        d.CheckWindow(login, desktop);

        await Assert.ThrowsAsync<InvalidOperationException>(() => d.Account.Run(true, null, Code()));
        await d.Account.Run(true, null, code);
        Assert.NotNull(d.Stored.Data.Root);
        Assert.DoesNotContain(true, d.Scopes);
        var api = d.Drive.Client;
        var remote = await api.RestoreAsync(Assert.Single(await api.DiscoverAsync(Ct)), code, Ct);
        Assert.Contains(login, remote.Identities);
        Assert.Contains(desktop, remote.Identities);
        d.CheckWindow(login, desktop);
    }

    [Fact]
    public async Task LostUploadReceiptStaysInBrokerAndRetryDoesNotRepublish()
    {
        using var d = new Desktop();
        await d.Connect(Code());
        var login = Login("Pending");
        d.Save(login);
        d.Account.Edit(s => s.SetPreference("theme:dark", "true"));
        d.Drive.LoseReceipt = true;
        await d.Account.BackgroundSync();
        Assert.Contains("paused", d.Account.Status);
        Assert.NotNull(d.Stored.Data.PendingUpload);
        int uploads = d.Drive.Uploads;
        d.CheckWindow(login);
        d.Drive.LoseReceipt = false;
        await d.Account.BackgroundSync();
        Assert.Equal(uploads, d.Drive.Uploads);
        Assert.Null(d.Stored.Data.PendingUpload);
        Assert.Equal(login, Assert.Single(d.Stored.Identities));
        d.CheckWindow(login);
    }

    [Fact]
    public async Task SignOutRevokesBothFakeStoresAndPreservesLocalRedactedRecords()
    {
        using var d = new Desktop();
        var login = Login("Retained");
        d.Save(login);
        string config = Path.ChangeExtension(d.BackupPath, "client.json");
        await File.WriteAllTextAsync(config,
            """{"installed":{"client_id":"broker-test","client_secret":"synthetic"}}""", Ct);
        var previous = Environment.GetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT");
        try
        {
            Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", config);
            d.Storage.Set("Google.broker-test", "synthetic-personal");
            d.Storage.Set("Google.broker-test.collections", "synthetic-team");
            d.Account.RefreshBroker();
            Assert.True(d.Account.CanSignOut);
            d.Account.SignOut();
            Assert.False(d.Account.CanSignOut);
            Assert.Contains("Signed out", d.Account.Status);
            Assert.Null(d.Storage.Get<string>("Google.broker-test"));
            Assert.Null(d.Storage.Get<string>("Google.broker-test.collections"));
            Assert.Equal(login, Assert.Single(d.Stored.Identities));
            d.CheckWindow(login);
        }
        finally { Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", previous); }
    }

    [Fact]
    public async Task ChoosingARedactedIdentityConflictKeepsTheOriginalRemoteCredentials()
    {
        using var d = new Desktop();
        var saved = Login("Original");
        var target = d.Save(saved);
        var code = Code();
        await d.Connect(code);
        var api = d.Drive.Client;
        var vault = Assert.Single(await api.DiscoverAsync(Ct));
        var phone = await api.RestoreAsync(vault, code, Ct);
        var next = Login("Phone") with { Id = saved.Id };
        var desktop = Login("Desktop") with { Id = saved.Id };
        phone.Upsert(next);
        d.Account.Edit(s => s.Upsert(desktop));
        await api.SyncAsync(phone, Ct);
        await d.Account.BackgroundSync();
        var conflict = Assert.Single(d.Account.State.ReviewConflicts());
        Assert.Equal("Identity:" + saved.Id, conflict.Key);
        Assert.Contains(target.Id, d.Account.State.BlockedConnections);
        d.CheckWindow(saved, next, desktop);
        ClearOfSecrets(JsonSerializer.Serialize(conflict), next, desktop);

        var choice = Assert.Single(conflict.Choices, x => x.Label.StartsWith(next.Name, StringComparison.Ordinal));
        d.Account.Edit(s => s.Resolve(conflict, choice.Dot));
        Assert.Empty(d.Account.State.Conflicts);
        Assert.Equal(next, Assert.Single(d.Stored.Identities));
        Assert.DoesNotContain(target.Id, d.Account.State.BlockedConnections);
        await d.Account.BackgroundSync();
        Assert.Equal(next, Assert.Single((await api.RestoreAsync(vault, code, Ct)).Identities));
        d.CheckWindow(saved, next, desktop);
    }

    [Fact]
    public async Task SharingRequiresConfirmationAndLosingAccessInvalidatesTheCachedTeam()
    {
        using var d = new Desktop();
        var login = Login("Shared") with { PrivateKey = AgentCodecTests.Identity.PrivateKey };
        var target = d.Save(login);
        var secret = Code();
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.Account.Team(new("create", "root", "Team", secret)));
        await d.Connect(Code());
        Assert.Null(await d.Account.Team(new("create", "root", "Team", secret)));
        var collection = Assert.Single(d.Account.State.Collections);
        Assert.Equal(secret, d.Stored.ReadLink(collection.Id).Code);
        Assert.Contains(true, d.Scopes);
        d.CheckWindow(login);

        var publish = new TeamRequest("publish", collection.Id, target.Id, Include: true);
        d.Accept = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.Account.Team(publish));
        var empty = await d.Account.Team(new("read", collection.Id));
        Assert.Empty(empty!.Connections);
        var without = await d.Account.Team(publish with { Include = false });
        Assert.Empty(without!.Identities);
        Assert.Null(Assert.Single(without.Connections).IdentityId);
        Assert.Single(d.Confirmations);

        d.Accept = true;
        var shared = await d.Account.Team(publish);
        var redacted = Assert.Single(shared!.Identities);
        Assert.Equal(new SyncedIdentity(redacted.Id, login.Name, login.Username), redacted);
        var selected = Assert.Single(shared.Connections, c => c.IdentityId == redacted.Id);
        ClearOfSecrets(JsonSerializer.Serialize(shared) + string.Join(" ", d.Confirmations), login);
        var actual = await d.Drive.Client.OpenCollectionAsync(d.Stored, collection.Id, Ct);
        Assert.Equal(login with { Id = redacted.Id }, Assert.Single(actual.Identities));
        d.CheckWindow(login);

        var session = Guid.NewGuid();
        var request = new LoginRequest(session, selected, d.Account.Revision, Collection: collection.Id);
        var query = new RequestForwarding(selected.Id, collection.Id);
        var keys = d.Client.Call<AgentPicker>("forward.get", query);
        Assert.Equal(AgentMode.Off, keys.Choice.Mode);
        Assert.Contains(keys.Keys, k => k.Id == redacted.Id && k.Fingerprint.StartsWith("SHA256:", StringComparison.Ordinal));
        ClearOfSecrets(JsonSerializer.Serialize(keys), login);
        var permission = ForwardGrant.Bind(selected, new(AgentMode.Selected, [redacted.Id]), collection.Id);
        Assert.True(d.Client.Call<bool>("forward.save", permission));
        var active = new CredentialBroker.BrokerLogin(d.Broker, request);
        Assert.True(active.Prepare().ForwardAgent);
        var challenge = new Packet(Op.AskHost, session, selected.Host, JsonSerializer.SerializeToUtf8Bytes(
            new[] { "ssh-ed25519", "fixture", "test" }), A: selected.Port, Request: Guid.NewGuid());
        Assert.True(active.ObserveHost(challenge));
        Assert.True(active.Approve(new(Op.Answer, session, "once", Request: challenge.Request)));
        await d.Account.Team(new("read", collection.Id));
        Assert.Equal(login.Password, active.Password(0));
        var list = new Packet(Op.AgentForward, session, Data: [11]);
        Assert.Equal(12, (await active.Reply(list))[0]);
        request = request with { Revision = d.Account.Revision };
        var grant = d.Client.Call<string>("issue", request);
        d.Drive.DeniedFolder = collection.FolderId;
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.Account.Team(new("read", collection.Id)));
        Assert.Throws<InvalidOperationException>(() => d.Broker.Redeem(new(Op.Open, session, grant)));
        Assert.Equal(5, (await active.Reply(list))[0]);
        d.Drive.DeniedFolder = null;
        d.Account.Edit(s => s.LeaveCollection(collection.Id));
        Assert.Empty(d.Stored.Collections);
        await d.Account.BackgroundSync();
        await d.Account.Team(new("join", collection.FolderId, Code: secret));
        var reopened = await d.Account.Team(new("read", collection.Id));
        Assert.Equal(redacted, Assert.Single(reopened!.Identities));
        Assert.Equal(AgentMode.Off, d.Client.Call<AgentPicker>("forward.get", query).Choice.Mode);
        ClearOfSecrets(JsonSerializer.Serialize(reopened), login);
        d.CheckWindow(login);
    }

    [Fact]
    public async Task EncryptedBackupRequiresApprovalAndRestoresRealFieldsInsteadOfMarkers()
    {
        using var source = new Desktop();
        var login = Login("Backup");
        source.Save(login);
        var file = source.BackupPath;
        const string pass = "synthetic-archive-passphrase";
        source.Accept = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.Account.Backup(file, pass, true));
        Assert.False(File.Exists(file));
        source.Accept = true;
        await source.Account.Backup(file, pass, true);
        var content = await File.ReadAllTextAsync(file, Ct);
        Assert.DoesNotContain(pass, content);
        ClearOfSecrets(content + string.Join(" ", source.Confirmations), login);
        source.CheckWindow(login);

        using var other = new Desktop();
        await other.Connect(Code());
        var revision = other.Account.Revision;
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.Account.Backup(file, "wrong", false));
        Assert.Equal(revision, other.Account.Revision);
        Assert.Empty(other.Stored.Identities);
        await other.Account.Backup(file, pass, false);
        var stored = Assert.Single(other.Stored.Identities);
        Assert.Equal(login with { Id = stored.Id }, stored);
        Assert.Equal(stored.Id, Assert.Single(other.Stored.Connections).IdentityId);
        Assert.StartsWith(SyncState.Saved, Assert.Single(other.Account.State.Identities).PrivateKey);
        other.CheckWindow(login);
        await other.Account.BackgroundSync();
        Assert.False(other.Stored.HasPendingChanges);
        other.CheckWindow(login);
    }
}
