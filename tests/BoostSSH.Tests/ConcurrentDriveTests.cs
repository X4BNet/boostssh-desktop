using BoostSSH.Sync;
using BoostSSH.Sync.Tests;

namespace BoostSSH.Tests;

public sealed class ConcurrentDriveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private readonly ProfileFixture profile = new();
    private readonly TestDrive drive = new();
    private readonly string code = DriveSyncClient.NewRecoveryCode();
    private readonly Account account;
    private readonly HttpClient client;

    public ConcurrentDriveTests()
    {
        client = new(drive, false);
        account = new(profile.Store) { AutoSchedule = false, ClientFactory = (_, save) => new(client, save) };
    }

    private Task Connect() => account.Run(true, _ => Task.FromResult<(DriveVault?, string)?>((null, code)), null, Ct);

    private AccountTests.PausedDrive Pause(bool upload = false)
    {
        var pause = new AccountTests.PausedDrive(drive, request => !upload || request.Method == HttpMethod.Post);
        pausedClient = new(pause, false);
        account.ClientFactory = (team, save) => new(team ? client : pausedClient, save);
        return pause;
    }

    private HttpClient? pausedClient;
    public void Dispose()
    {
        account.Dispose();
        pausedClient?.Dispose();
        client.Dispose();
        drive.Dispose();
        profile.Dispose();
    }

    [Fact]
    public async Task SameRowChangedDuringDownloadRetainsBothVersionsAndLocalTombstone()
    {
        var target = new SyncedConnection(Guid.NewGuid().ToString(), "Server", "before.test");
        var remove = new SyncedConnection(Guid.NewGuid().ToString(), "Retire", "old.test");
        account.Edit(s => { s.Upsert(target); s.Upsert(remove); });
        await Connect();
        var api = drive.Client;
        var vault = Assert.Single(await api.DiscoverAsync(Ct));
        var phone = await api.RestoreAsync(vault, code, Ct);
        phone.Upsert(target with { Host = "phone.test" });
        await api.SyncAsync(phone, Ct);
        using var pause = Pause();
        var download = account.Run(false, null, null, Ct);
        await pause.Started.Task.WaitAsync(Deadline, Ct);
        account.Edit(s => { s.Upsert(target with { Host = "desktop.test" }); s.DeleteConnection(remove.Id); });
        pause.Resume.SetResult();
        await download.WaitAsync(Deadline, Ct);
        Assert.True(account.State.HasPendingChanges);
        Assert.Contains(target.Id, account.State.BlockedConnections);
        using var restarted = new Account(profile.Store) { ClientFactory = account.ClientFactory };
        await restarted.Run(false, null, null, Ct);
        var recovered = await api.RestoreAsync(vault, code, Ct);
        Assert.Equal("Connection:" + target.Id, Assert.Single(recovered.Conflicts));
        Assert.DoesNotContain(recovered.Connections, x => x.Id == remove.Id);
        Assert.Equal(new[] { "desktop.test", "phone.test" },
            recovered.Snapshot.Records["Connection:" + target.Id].Select(x => x.Record!.Get("address")).Order());
    }

    [Fact]
    public async Task PendingUploadAllowsBackupAndTeamOperationsWithoutReusingItsSequence()
    {
        var imported = SyncState.CreateLocal();
        imported.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "Imported", "echo test"));
        using var backup = new MemoryStream();
        await LocalBackup.ExportAsync(imported, backup, "fixture", Ct);
        backup.Position = 0;
        await Connect();
        account.Edit(s => s.Upsert(new SyncedGroup(Guid.NewGuid().ToString(), "Personal")));
        using var pause = Pause(upload: true);
        var upload = account.Run(false, null, null, Ct);
        await pause.Started.Task.WaitAsync(Deadline, Ct);
        var pending = account.State.Data.PendingUpload;
        Assert.NotNull(pending);
        await account.Import(backup, "fixture").WaitAsync(Deadline, Ct);
        var file = Path.Combine(profile.Folder, "export.json");
        await account.Backup(file, "fixture", true).WaitAsync(Deadline, Ct);
        await using (var exported = File.OpenRead(file))
        {
            var saved = await LocalBackup.ImportAsync(SyncState.CreateLocal(), exported, "fixture", Ct);
            Assert.Single(saved.Snippets);
            Assert.Single(saved.Groups);
        }
        await account.Team(new("create", "root", "Support", DriveSyncClient.NewRecoveryCode())).WaitAsync(Deadline, Ct);
        var link = Assert.Single(account.State.Collections);
        var view = await account.Team(new("read", link.Id)).WaitAsync(Deadline, Ct);
        Assert.Equal(link, view!.Collection);
        Assert.False(upload.IsCompleted);
        Assert.Equal(pending, account.State.Data.PendingUpload);
        pause.Resume.SetResult();
        await upload.WaitAsync(Deadline, Ct);
        Assert.Null(account.State.Data.PendingUpload);
        Assert.True(account.State.HasPendingChanges);
        await account.Run(false, null, null, Ct);
        var api = drive.Client;
        var personal = await api.RestoreAsync(Assert.Single(await api.DiscoverAsync(Ct)), code, Ct);
        Assert.Equal(link, Assert.Single(personal.Collections));
        Assert.Single(personal.Snippets);
        Assert.Single(personal.Groups);
        Assert.Empty(personal.Conflicts);
    }

    [Fact]
    public async Task SignOutCancelsActiveAndQueuedOperationsWithoutDiscardingLocalChanges()
    {
        await Connect();
        profile.Store.Set("Drive.DesktopClient", new Google.Apis.Auth.OAuth2.ClientSecrets
            { ClientId = "test", ClientSecret = "fixture" });
        profile.Store.Set("Google.test", "fixture");
        using var pause = Pause();
        var active = account.Run(false, null, null, Ct);
        await pause.Started.Task.WaitAsync(Deadline, Ct);
        var queued = account.Run(true, null, code, Ct);
        account.Edit(s => s.Upsert(new SyncedGroup(Guid.NewGuid().ToString(), "Keep")));
        Assert.True(account.CanSignOut);
        account.SignOut();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(Deadline, Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Deadline, Ct));
        Assert.False(account.Busy);
        Assert.False(account.CanSignOut);
        Assert.Contains("Signed out", account.Status);
        Assert.Equal("Keep", Assert.Single(account.State.Groups).Name);
        var store = new RefreshStore(profile.Store, "test");
        store.Revoke();
        await store.StoreAsync("user", new Google.Apis.Auth.OAuth2.Responses.TokenResponse { RefreshToken = "late" });
        Assert.Null(profile.Store.Get<string>("Google.test"));
    }
}
