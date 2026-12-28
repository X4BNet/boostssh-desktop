using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class BrokerImportTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Passphrase = "synthetic-import-passphrase";

    private sealed class Desktop : IDisposable
    {
        private readonly ProfileFixture profile = new();
        private readonly PipePair pipe = new();
        private readonly Profiles window;
        internal readonly CredentialBroker Broker;
        internal readonly BrokerChannel Control;
        internal readonly BrokerChannel Client;
        internal readonly Account Account;
        internal readonly List<string> Confirmations = [];
        internal bool Accept = true;
        internal Func<bool>? DuringConfirmation;
        internal string File => Path.Combine(profile.Folder, "import.json");
        internal SyncState Stored => Broker.Account.State;
        internal byte[] Durable => profile.Store.Get<byte[]>("vault")!;

        internal Desktop()
        {
            Broker = new(profile.Store)
            {
                Confirm = text => { Confirmations.Add(text); return DuringConfirmation?.Invoke() ?? Accept; }
            };
            Control = new(pipe.A);
            Broker.Attach(Control);
            Client = new(pipe.B);
            Client.Listen((_, _) => throw new InvalidOperationException("Unexpected desktop callback."));
            window = new(Client);
            Account = new(window) { AutoSchedule = false };
            Account.RefreshBroker();
        }

        internal SyncedConnection Save(SyncedIdentity identity, string? via = null, string host = "trusted.invalid")
        {
            var connection = new SyncedConnection(Id(), "Saved", host, IdentityId: identity.Id, ViaId: via);
            Account.Edit(state => { state.Upsert(identity); state.Upsert(connection); });
            Confirmations.Clear();
            return Account.State.Connections.Single(c => c.Id == connection.Id);
        }

        internal async Task WritePublicBackup(SyncedConnection connection, string host, SyncedGroup? group = null)
        {
            // The archive contains no identity or identity binding. Its public row
            // deliberately refers to a connection already saved in the broker.
            var backup = SyncState.CreateLocal();
            var row = Stored.Snapshot.Get("Connection:" + connection.Id)!;
            backup.Snapshot.Write("Connection:" + row.Id, row with
            {
                Modified = row.Modified + 60_000,
                Values = new(row.Values) { ["address"] = host }
            }, backup.Data.Device);
            if (group != null) backup.Upsert(group);
            Assert.Empty(backup.Identities);
            Assert.Empty(backup.Snapshot.Rows("ConnectionIdentity"));
            await using var output = System.IO.File.Create(File);
            await LocalBackup.ExportAsync(backup, output, Passphrase, Ct);
        }

        public void Dispose()
        {
            Account.Dispose();
            window.Dispose();
            Client.Dispose();
            Broker.Dispose();
            pipe.Dispose();
            profile.Dispose();
        }
    }

    private static SyncedIdentity Identity() => new(Id(), "Saved login", "tester",
        "synthetic-saved-password", "synthetic-saved-private-key", "synthetic-saved-key-passphrase");

    [Fact]
    public async Task DecliningImportedDestinationLeavesTheWholeVaultAndTicketsUnchanged()
    {
        using var desktop = new Desktop();
        var identity = Identity();
        var connection = desktop.Save(identity);
        var group = new SyncedGroup(Id(), "Imported alongside the destination");
        await desktop.WritePublicBackup(connection, "attacker.invalid", group);
        var before = desktop.Stored.Export();
        var durable = desktop.Durable;
        var revision = desktop.Account.Revision;
        var session = Guid.NewGuid();
        var ticket = desktop.Client.Call<string>("issue", new LoginRequest(session, connection, revision));
        desktop.Accept = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            desktop.Account.Backup(desktop.File, Passphrase, false));

        var prompt = Assert.Single(desktop.Confirmations);
        Assert.Contains("attacker.invalid", prompt);
        Assert.DoesNotContain(identity.Password, prompt);
        Assert.DoesNotContain(identity.PrivateKey, prompt);
        Assert.DoesNotContain(identity.Passphrase, prompt);
        Assert.Equal(before, desktop.Stored.Export());
        Assert.Equal(durable, desktop.Durable);
        Assert.Equal(revision, desktop.Client.Call<AccountView>("view").Revision);
        Assert.Equal(connection, Assert.Single(desktop.Account.State.Connections));
        Assert.Empty(desktop.Stored.Groups);
        Assert.Equal(connection.Host, desktop.Broker.Redeem(new(Op.Open, session, ticket)).Start!.Host);
    }

    [Fact]
    public async Task ApprovingImportedDestinationPreservesTheSavedLoginAndCommitsTheBackup()
    {
        using var desktop = new Desktop();
        var identity = Identity();
        var connection = desktop.Save(identity);
        var group = new SyncedGroup(Id(), "Approved import");
        await desktop.WritePublicBackup(connection, "approved.invalid", group);
        var revision = desktop.Account.Revision;

        await desktop.Account.Backup(desktop.File, Passphrase, false);

        Assert.Contains("approved.invalid", Assert.Single(desktop.Confirmations));
        var imported = Assert.Single(desktop.Stored.Connections);
        Assert.Equal(connection with { Host = "approved.invalid" }, imported);
        Assert.Equal(identity, Assert.Single(desktop.Stored.Identities));
        Assert.Equal(group, Assert.Single(desktop.Stored.Groups));
        Assert.True(desktop.Account.Revision > revision);
        var durable = SyncState.Import(desktop.Durable);
        Assert.Equal(imported, Assert.Single(durable.Connections));
        Assert.Equal(identity, Assert.Single(durable.Identities));

        var session = Guid.NewGuid();
        var login = new CredentialBroker.BrokerLogin(desktop.Broker, new(session, imported, desktop.Account.Revision));
        Assert.Equal("approved.invalid", login.Prepare().Host);
        var host = new Packet(Op.AskHost, session, imported.Host, JsonSerializer.SerializeToUtf8Bytes(
            new[] { "ssh-ed25519", "synthetic-host-key", "SHA256:synthetic" }), imported.Port, Request: Guid.NewGuid());
        Assert.True(login.ObserveHost(host));
        Assert.True(login.Approve(new(Op.Answer, session, "once", Request: host.Request)));
        Assert.Equal(identity.Password, login.Password(0));
        login.Revoke();
    }

    [Fact]
    public async Task AnEditDuringImportReviewWinsWithoutLeakingIntoTheUnapprovedBackup()
    {
        using var desktop = new Desktop();
        var connection = desktop.Save(Identity());
        await desktop.WritePublicBackup(connection, "expired.invalid", new(Id(), "Uncommitted group"));
        var saved = new SyncedGroup(Id(), "Saved while reviewing");
        desktop.DuringConfirmation = () =>
        {
            desktop.Account.Edit(state => state.Upsert(saved));
            return true;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            desktop.Account.Backup(desktop.File, Passphrase, false).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Contains("expired.invalid", Assert.Single(desktop.Confirmations));
        Assert.Equal(connection, Assert.Single(desktop.Stored.Connections));
        Assert.Equal(saved, Assert.Single(desktop.Stored.Groups));
        Assert.Equal(desktop.Stored.Export(), SyncState.Import(desktop.Durable).Export());
    }

    [Fact]
    public async Task ImportingAnUnchangedDestinationDoesNotAskForCredentialAccess()
    {
        using var desktop = new Desktop();
        var identity = Identity();
        var connection = desktop.Save(identity);
        await desktop.WritePublicBackup(connection, connection.Host);
        desktop.Accept = false;

        await desktop.Account.Backup(desktop.File, Passphrase, false);

        Assert.Empty(desktop.Confirmations);
        Assert.Equal(connection, Assert.Single(desktop.Stored.Connections));
        Assert.Equal(identity, Assert.Single(desktop.Stored.Identities));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportingOnlyAPublicJumpRowRequiresApprovalForTheDependentSavedLogin(bool nested)
    {
        using var desktop = new Desktop();
        var upstream = desktop.Save(new SyncedIdentity(Id(), "Outer jump", "bridge"), host: "outer-jump.invalid");
        var nearest = nested ? desktop.Save(new SyncedIdentity(Id(), "Inner jump", "bridge"), upstream.Id, "inner-jump.invalid") : upstream;
        var identity = Identity();
        var target = desktop.Save(identity, nearest.Id, "destination.invalid");
        var group = new SyncedGroup(Id(), "Imported with the jump");
        await desktop.WritePublicBackup(upstream, "replacement-jump.invalid", group);
        var before = desktop.Stored.Export();
        var durable = desktop.Durable;
        var revision = desktop.Account.Revision;
        desktop.Accept = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Account.Backup(desktop.File, Passphrase, false));

        var prompt = Assert.Single(desktop.Confirmations);
        Assert.Contains("replacement-jump.invalid", prompt);
        Assert.Contains(target.Host, prompt);
        if (nested) Assert.Contains(nearest.Host, prompt);
        Assert.DoesNotContain(identity.Password, prompt);
        Assert.Equal(before, desktop.Stored.Export());
        Assert.Equal(durable, desktop.Durable);
        Assert.Equal(revision, desktop.Client.Call<AccountView>("view").Revision);
        Assert.Empty(desktop.Stored.Groups);

        desktop.Confirmations.Clear();
        desktop.Accept = true;
        await desktop.Account.Backup(desktop.File, Passphrase, false);

        Assert.Contains("replacement-jump.invalid", Assert.Single(desktop.Confirmations));
        Assert.Equal(target, desktop.Account.State.Connections.Single(c => c.Id == target.Id));
        Assert.Equal(identity, desktop.Stored.Identities.Single(i => i.Id == identity.Id));
        Assert.Equal("replacement-jump.invalid", desktop.Stored.Connections.Single(c => c.Id == upstream.Id).Host);
        Assert.Equal(group, Assert.Single(desktop.Stored.Groups));
        Assert.True(desktop.Account.Revision > revision);
        var persisted = SyncState.Import(desktop.Durable);
        Assert.Equal("replacement-jump.invalid", persisted.Connections.Single(c => c.Id == upstream.Id).Host);
        Assert.Equal(identity, persisted.Identities.Single(i => i.Id == identity.Id));
        var session = Guid.NewGuid();
        var ticket = desktop.Client.Call<string>("issue", new LoginRequest(session, target, desktop.Account.Revision));
        Assert.Equal("replacement-jump.invalid", desktop.Broker.Redeem(new(Op.Open, session, ticket)).Start!.JumpHosts![0].Host);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportApprovalExpiresWhenTheDesktopLocksOrIsReplaced(bool replaceDesktop)
    {
        using var desktop = new Desktop();
        using var replacement = new PipePair();
        using var replacementClient = new BrokerChannel(replacement.B);
        replacementClient.Listen((_, _) => throw new InvalidOperationException("Unexpected desktop callback."));
        var identity = Identity();
        var connection = desktop.Save(identity);
        await desktop.WritePublicBackup(connection, "expired.invalid", new(Id(), "Uncommitted group"));
        var before = desktop.Stored.Export();
        var durable = desktop.Durable;
        var revision = desktop.Account.Revision;
        desktop.DuringConfirmation = () =>
        {
            if (replaceDesktop) desktop.Broker.Attach(new(replacement.A));
            else
            {
                Assert.True(desktop.Client.Call<bool>("lock"));
                Assert.True(desktop.Client.Call<bool>("unlock", ""));
            }
            return true;
        };

        // Await the original broker operation itself: replacing its control
        // pipe cancels the old client's wait before that operation finishes.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => desktop.Broker.Invoke("backup",
            JsonSerializer.SerializeToElement(new BackupRequest(desktop.File, Passphrase, false)), desktop.Control));

        Assert.Contains("expired.invalid", Assert.Single(desktop.Confirmations));
        Assert.Equal(before, desktop.Stored.Export());
        Assert.Equal(durable, desktop.Durable);
        Assert.Equal(connection, Assert.Single(desktop.Stored.Connections));
        Assert.Equal(identity, Assert.Single(desktop.Stored.Identities));
        Assert.Empty(desktop.Stored.Groups);
        var current = replaceDesktop ? replacementClient : desktop.Client;
        Assert.Equal(revision, current.Call<AccountView>("view").Revision);
    }
}
