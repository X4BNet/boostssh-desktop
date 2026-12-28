using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Sync.Tests;

namespace BoostSSH.Tests;

// No Google token, system browser, user profile or remote host is used in these scenarios.
public sealed class AccountTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static string Code() => DriveSyncClient.NewRecoveryCode();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Desktop : IDisposable
    {
        private readonly ProfileFixture profile = new();
        private readonly PipePair pair = new();
        private readonly HttpClient transport;
        internal readonly TestDrive Drive = new();
        internal readonly App App = (App)Application.Current!;
        internal Launcher Main => App.Launcher!;
        internal Account Account => App.Account;
        internal Profiles Store => profile.Store;
        internal readonly List<bool> RequestedTeamScopes = [];
        internal LoginRequest? Issued;
        internal async Task<Packet> ReadWorkerRequest() => await pair.B.Read();

        internal Desktop()
        {
            transport = new HttpClient(Drive);
            App.InitializeProfile(profile.Store, request => { Issued = request; return "ticket"; });
            Account.ClientFactory = (teams, checkpoint) =>
            {
                RequestedTeamScopes.Add(teams);
                return new DriveSyncClient(transport, checkpoint);
            };
            App.Hub = pair.A;
            App.ShowLauncher();
            Pump();
        }

        internal async Task<string> Create()
        {
            Click(Main, "Sync");
            var prompt = await Child(Main, "Set up Google Drive");
            var code = Find<TextBox>(prompt, "RecoveryCode");
            Assert.True(code.IsReadOnly);
            Assert.StartsWith("BSR1-", code.Text);
            string saved = code.Text!;
            Click(prompt, "CreateVault");
            await Until(() => !Account.Busy);
            Assert.True(Account.State.IsLinked);
            return saved;
        }

        public void Dispose()
        {
            App.Launcher?.Close();
            Pump();
            Account.Dispose();
            transport.Dispose();
            pair.Dispose();
            profile.Dispose();
        }
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Until(Func<bool> ready)
    {
        for (int i = 0; i < 1000; i++)
        {
            Pump();
            if (ready()) return;
            await Task.Delay(10, Token);
        }
        Assert.True(ready(), "Timed out waiting for a headless account action.");
    }

    private static T Find<T>(Window owner, string id) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void Click(Window owner, string id)
    {
        Find<Button>(owner, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static async Task<Window> SyncSettings(Window main)
    {
        var settings = await Child(main, "Settings");
        Find<TabControl>(settings, "SettingsTabs").SelectedItem = Find<TabItem>(settings, "SettingsSync");
        Pump();
        return settings;
    }

    private static async Task<Window> Child(Window owner, string title)
    {
        await Until(() => owner.OwnedWindows.Any(w => w.IsVisible && w.Title == title));
        return owner.OwnedWindows.Single(w => w.IsVisible && w.Title == title);
    }

    private static async Task Answer(Window owner, string title, string response)
    {
        var prompt = await Child(owner, title);
        Find<TextBox>(prompt, "Response").Text = response;
        Click(prompt, "Continue");
    }

    private static async Task<Window> EditHost(Desktop d, SyncedConnection profile, string draft)
    {
        Find<ListBox>(d.Main, "Connections").SelectedItem = Find<ListBoxItem>(d.Main, "Profile-" + profile.Id);
        Click(d.Main, "Edit");
        var editor = await Child(d.Main, "Save connection");
        var host = Find<TextBox>(editor, "ProfileHost");
        Assert.Equal(profile.Host, host.Text);
        host.Text = draft;
        return editor;
    }

    [AvaloniaFact]
    public async Task UnchangedBackgroundSyncDuringEditAllowsSaveAndDriveRoundTrip()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "Development", "before.test");
        d.Account.Edit(s => s.Upsert(profile));
        string code = await d.Create();
        var api = d.Drive.Client;
        var vault = Assert.Single(await api.DiscoverAsync(Token));
        var updated = profile with { Host = "after.test" };
        var editor = await EditHost(d, profile, updated.Host);

        int reads = d.Drive.ListCount, writes = d.Drive.Uploads;
        await d.Account.BackgroundSync();
        Assert.True(d.Drive.ListCount > reads);
        Assert.Equal(writes, d.Drive.Uploads);
        Assert.Equal(profile, Assert.Single(d.Account.State.Connections));
        Assert.Equal(updated.Host, Find<TextBox>(editor, "ProfileHost").Text);
        Click(editor, "SaveProfile");
        Assert.False(editor.IsVisible);
        Assert.Equal(updated, Assert.Single(d.Account.State.Connections));

        await d.Account.BackgroundSync();
        Assert.False(d.Account.State.HasPendingChanges);
        var restored = await api.RestoreAsync(vault, code, Token);
        Assert.Equal(updated, Assert.Single(restored.Connections));
        Assert.Empty(restored.Conflicts);
    }

    [AvaloniaFact]
    public async Task RemoteHostChangeDuringEditKeepsSyncedHostAndUnsavedDraft()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "Development", "before.test");
        d.Account.Edit(s => s.Upsert(profile));
        string code = await d.Create();
        var api = d.Drive.Client;
        var vault = Assert.Single(await api.DiscoverAsync(Token));
        var phone = await api.RestoreAsync(vault, code, Token);
        const string draft = "desktop.test";
        var editor = await EditHost(d, profile, draft);

        var changed = profile with { Host = "phone.test" };
        phone.Upsert(changed);
        await api.SyncAsync(phone, Token);
        await d.Account.BackgroundSync();
        // The desktop draft is still uncommitted. The remote edit merges cleanly,
        // so the editor itself must prevent overwriting the new address.
        Assert.Empty(d.Account.State.Conflicts);
        Assert.Equal(changed, Assert.Single(d.Account.State.Connections));
        Click(editor, "SaveProfile");
        Assert.True(editor.IsVisible);
        Click(await Child(editor, "BoostSSH"), "OK");
        Assert.True(editor.IsVisible);
        Assert.Equal(draft, Find<TextBox>(editor, "ProfileHost").Text);
        Assert.Equal(changed, Assert.Single(d.Account.State.Connections));
        Assert.False(d.Account.State.HasPendingChanges);
        Click(editor, "Cancel");
        using var reopened = new Account(d.Store);
        Assert.Equal(changed, Assert.Single(reopened.State.Connections));
        Assert.Equal(changed, Assert.Single((await api.RestoreAsync(vault, code, Token)).Connections));
    }

    [AvaloniaFact]
    public async Task CreatesVaultReviewsAConcurrentEditAndPersistsChosenRevision()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "Initial", "saved.test");
        d.Account.Edit(s => s.Upsert(profile));
        Click(d.Main, "Sync");
        Click(await Child(d.Main, "Set up Google Drive"), "Cancel");
        await Until(() => !d.Account.Busy);
        Assert.False(d.Account.State.IsLinked);
        string code = await d.Create();
        var api = d.Drive.Client;
        var vault = Assert.Single(await api.DiscoverAsync(Token));
        var phone = await api.RestoreAsync(vault, code, Token);
        phone.Upsert(profile with { Name = "Phone" });
        d.Account.Edit(s => s.Upsert(profile with { Name = "Desktop" }));
        await api.SyncAsync(phone, Token);
        Click(d.Main, "Sync");
        Click(await Child(d.Main, "Review conflicting changes"), "Later");
        Assert.Single(d.Account.State.Conflicts);
        Pump();
        Assert.True(Find<Button>(d.Main, "Connect-" + profile.Id).IsEnabled); // name only
        Click(d.Main, "Sync");
        var review = await Child(d.Main, "Review conflicting changes");
        Click(review, "Resolve");
        Click(await Child(d.Main, "Apply change"), "Cancel");
        Assert.Single(d.Account.State.Conflicts);
        Click(d.Main, "Sync");
        review = await Child(d.Main, "Review conflicting changes");
        var choices = review.GetVisualDescendants().OfType<ListBox>().Single();
        choices.SelectedIndex = choices.Items[0]!.ToString()!.Contains("Phone") ? 0 : 1;
        Click(review, "Resolve");
        Click(await Child(d.Main, "Apply change"), "Confirm");
        await Until(() => d.Account.State.Conflicts.Count == 0);
        Assert.Equal("Phone", Assert.Single(d.Account.State.Connections).Name);
        await d.Account.BackgroundSync();
        using var restarted = new Account(d.Store);
        Assert.True(restarted.State.IsLinked);
        Assert.False(restarted.State.HasPendingChanges);
        Assert.Equal("Phone", Assert.Single((await api.RestoreAsync(vault, code, Token)).Connections).Name);
        Assert.DoesNotContain(true, d.RequestedTeamScopes);
    }

    [AvaloniaFact]
    public async Task DivergentSyncedHostsDisableRowConnectUntilReview()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "", "saved.test");
        d.Account.Edit(s => s.Upsert(profile));
        string code = await d.Create();
        var api = d.Drive.Client;
        var vault = Assert.Single(await api.DiscoverAsync(Token));
        var phone = await api.RestoreAsync(vault, code, Token);
        phone.Upsert(profile with { Host = "phone.test" });
        d.Account.Edit(s => s.Upsert(profile with { Host = "desktop.test" }));
        await api.SyncAsync(phone, Token);
        Click(d.Main, "Sync");
        Click(await Child(d.Main, "Review conflicting changes"), "Later");
        await Until(() => !d.Account.Busy);
        Assert.False(Find<Button>(d.Main, "Connect-" + profile.Id).IsEnabled);
        var blocked = Find<ListBoxItem>(d.Main, "Profile-" + profile.Id);
        Find<ListBox>(d.Main, "Connections").SelectedItem = blocked;
        Assert.True(blocked.Focus());
        d.Main.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        d.Main.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Pump();
        Assert.Empty(d.Main.OwnedWindows);
        Assert.EndsWith(", Review", AutomationProperties.GetName(blocked));
        Assert.Contains(blocked.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Review");
        LauncherMenuTests.Choose(d.Main, "Manage", "Groups");
        var groups = await Child(d.Main, "Groups");
        Assert.EndsWith(", Review", AutomationProperties.GetName(Find<ListBoxItem>(groups, "ManageProfile-" + profile.Id)));
        Click(groups, "Close");
        Click(d.Main, "Sync");
        var review = await Child(d.Main, "Review conflicting changes");
        Click(review, "Resolve");
        Click(await Child(d.Main, "Apply change"), "Confirm");
        await Until(() => d.Account.State.Conflicts.Count == 0);
        Pump();
        Assert.True(Find<Button>(d.Main, "Connect-" + profile.Id).IsEnabled);
    }

    [AvaloniaFact]
    public async Task RecoveryKeepsOfflineEditsAndFailedAttemptDoesNotChangeAccount()
    {
        using var d = new Desktop();
        var phone = SyncState.CreateLocal();
        phone.Upsert(new SyncedConnection(Id(), "Android", "android.test"));
        string code = Code();
        await d.Drive.Client.CreateAsync(code, phone, Token);
        d.Account.Edit(s => s.Upsert(new SyncedConnection(Id(), "Windows", "desktop.test")));
        LauncherMenuTests.Choose(d.Main, "Manage", "Teams");
        Click(await Child(d.Main, "BoostSSH"), "OK");
        Click(d.Main, "Sync");
        Click(await Child(d.Main, "Recover configuration"), "Cancel");
        await Until(() => !d.Account.Busy);
        Click(d.Main, "Sync");
        var recover = await Child(d.Main, "Recover configuration");
        var password = Find<TextBox>(recover, "RecoveryCode");
        Assert.NotEqual('\0', password.PasswordChar);
        password.Text = "wrong";
        Click(recover, "Recover");
        Click(await Child(d.Main, "BoostSSH"), "OK");
        Assert.False(d.Account.State.IsLinked);
        Assert.Single(d.Account.State.Connections);
        Click(d.Main, "Sync");
        recover = await Child(d.Main, "Recover configuration");
        Find<TextBox>(recover, "RecoveryCode").Text = code;
        Click(recover, "Recover");
        await Until(() => !d.Account.Busy);
        Assert.Equal(2, d.Account.State.Connections.Count);
        Assert.True(d.Account.State.IsLinked);
        Assert.Equal(2, Find<ListBox>(d.Main, "Connections").ItemCount);
    }

    [AvaloniaFact]
    public async Task SignOutIsAvailableAfterDiscoveryIsCancelledBeforeLinking()
    {
        using var profile = new ProfileFixture();
        string config = Path.Combine(profile.Folder, "test-client.json");
        await File.WriteAllTextAsync(config, """{"installed":{"client_id":"pre-link","client_secret":"synthetic"}}""", Token);
        string? prior = Environment.GetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT");
        try
        {
            Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", config);
            using var d = new Desktop();
            d.Account.Edit(s => s.Upsert(new SyncedConnection(Id(), "Offline", "offline.test")));
            d.Store.Set("Google.pre-link", "synthetic");
            d.Store.Set("Google.pre-link.collections", "synthetic");
            Click(d.Main, "Sync");
            Click(await Child(d.Main, "Set up Google Drive"), "Cancel");
            await Until(() => !d.Account.Busy);
            Click(d.Main, "Settings");
            var settings = await SyncSettings(d.Main);
            Assert.True(Find<Button>(settings, "SignOut").IsEnabled);
            Assert.False(Find<Button>(settings, "RecoverLinked").IsEnabled);
            Click(settings, "SignOut");
            Assert.Null(d.Store.Get<string>("Google.pre-link"));
            Assert.Null(d.Store.Get<string>("Google.pre-link.collections"));
            Assert.False(d.Account.State.IsLinked);
            Assert.Equal("Offline", Assert.Single(d.Account.State.Connections).Name);
        }
        finally { Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", prior); }
    }

    [AvaloniaFact]
    public async Task SettingsConnectsInPlaceAndMergesThePhoneVault()
    {
        using var d = new Desktop();
        var phone = SyncState.CreateLocal();
        phone.Upsert(new SyncedConnection(Id(), "Phone fixture", "device.example"));
        var code = Code();
        await d.Drive.Client.CreateAsync(code, phone, Token);
        Click(d.Main, "Settings");
        var settings = await SyncSettings(d.Main);
        Assert.Equal("Connect Google Drive…", Find<Button>(settings, "ConnectDrive").Content);
        Click(settings, "ConnectDrive");
        var recover = await Child(settings, "Recover configuration");
        var key = Find<TextBox>(recover, "RecoveryCode");
        Assert.Equal("Personal recovery key", AutomationProperties.GetName(key));
        Assert.True(key.IsFocused);
        Assert.False(Find<Button>(recover, "Recover").IsEnabled);
        Assert.True(Find<Button>(settings, "ConnectDrive").IsEnabled);
        key.Text = code;
        Pump();
        Assert.True(Find<Button>(recover, "Recover").IsEnabled);
        Click(recover, "Recover");
        await Until(() => !d.Account.Busy);
        Assert.True(d.Account.State.IsLinked);
        Assert.Equal("Phone fixture", Assert.Single(d.Account.State.Connections).Name);
        Assert.True(Find<Button>(settings, "ConnectDrive").IsEnabled);
        Assert.StartsWith("Synced at", Find<TextBlock>(settings, "DriveStatus").Text);
        Click(settings, "Cancel");
    }

    internal sealed class PausedDrive(TestDrive drive, Func<HttpRequestMessage, bool>? pause = null)
        : DelegatingHandler(drive)
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (pause?.Invoke(request) != false && Started.TrySetResult())
                await Resume.Task.WaitAsync(ct).ConfigureAwait(false);
            return await base.SendAsync(request, ct).ConfigureAwait(false);
        }
    }

    [AvaloniaFact]
    public async Task PendingDownloadLeavesEditorAndDriveActionsAvailableAndHonorsRecovery()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "Development", "before.test");
        d.Account.Edit(state => state.Upsert(profile));
        await d.Create();
        var row = Find<ListBoxItem>(d.Main, "Profile-" + profile.Id);
        var editor = await EditHost(d, profile, "after.test");
        var pause = new PausedDrive(d.Drive);
        using var http = new HttpClient(pause);
        d.Account.ClientFactory = (_, checkpoint) => new DriveSyncClient(http, checkpoint);
        var download = d.Account.BackgroundSync();
        await pause.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Same(row, Find<ListBoxItem>(d.Main, "Profile-" + profile.Id));
        Assert.True(Find<Button>(d.Main, "Sync").IsEnabled);
        Click(editor, "SaveProfile");
        Assert.False(editor.IsVisible);
        Assert.Equal("after.test", Assert.Single(d.Account.State.Connections).Host);
        Click(d.Main, "Settings");
        var settings = await SyncSettings(d.Main);
        Assert.True(Find<Button>(settings, "ConnectDrive").IsEnabled);
        Assert.True(Find<Button>(settings, "RecoverLinked").IsEnabled);
        Assert.True(Find<Button>(settings, "Export").IsEnabled);
        Assert.True(Find<Button>(settings, "Import").IsEnabled);
        Click(settings, "RecoverLinked");
        // A wrong key must produce a recovery error, even if another sync
        // was already active when the user confirmed the recovery.
        await Answer(settings, "Recover linked vault", Code());
        Click(await Child(settings, "Confirm recovery"), "Recover");
        Assert.True(settings.IsVisible);
        pause.Resume.TrySetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Click(await Child(settings, "BoostSSH"), "OK");
        Assert.Equal("after.test", Assert.Single(d.Account.State.Connections).Host);
        Click(settings, "Cancel");
    }

    [AvaloniaFact]
    public async Task TrustAndSaveAnswersTheWorkerWhileDriveIsPending()
    {
        using var d = new WindowTests.Desktop();
        var session = d.Add();
        var pause = new PausedDrive(new TestDrive());
        using var http = new HttpClient(pause);
        d.Account.ClientFactory = (_, checkpoint) => new DriveSyncClient(http, checkpoint);
        var sync = d.Account.Run(true, _ => Task.FromResult<(DriveVault?, string)?>((null, Code())), null, Token);
        await pause.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var challenge = new Packet(Op.AskHost, session.Id, "example.test",
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[] { "ssh-ed25519", "YQ==", "fixture" }),
            2222, Request: Guid.NewGuid());
        d.App.Handle(session, challenge);
        Click(await Child(session.Window, "Verify host key"), "Save");
        var answer = await d.Read(Op.Answer);
        Assert.Equal(challenge.Request, answer.Request);
        Assert.Equal("save", answer.Text);
        Assert.False(sync.IsCompleted);
        pause.Resume.TrySetResult();
        await sync.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal("example.test:2222", Assert.Single(d.Account.State.Hosts).Hostname);
    }

    private static (Window Gate, Task Pending) StartLock(App app, params Window[] surfaces)
    {
        Window? gate = null;
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (window.Title == "BoostSSH · Locked") gate = window;
        });
        var pending = app.Unlock(surfaces);
        Pump();
        return (Assert.IsType<Window>(gate), pending);
    }

    [AvaloniaFact]
    public async Task LockDiscardsTheOldVaultChoiceWithoutReopeningItAfterUnlock()
    {
        using var d = new Desktop();
        const string pin = "629413";
        d.Store.Set("pin", LockCode.Create(pin));
        Click(d.Main, "Sync");
        var chooser = await Child(d.Main, "Set up Google Drive");
        var (gate, pending) = StartLock(d.App, d.Main, chooser);
        await Until(() => !chooser.IsVisible && !d.Account.Busy);
        Find<TextBox>(gate, "UnlockPin").Text = pin;
        Click(gate, "Unlock");
        await pending.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Empty(d.Main.OwnedWindows);
        Assert.False(d.Account.State.IsLinked);
        Click(d.Main, "Sync");
        Click(await Child(d.Main, "Set up Google Drive"), "Cancel");
        await Until(() => !d.Account.Busy);
    }

    [AvaloniaFact]
    public async Task UnlockFetchesBrokerChangesBeforeResumingDeferredDrivePrompts()
    {
        const string pin = "629413";
        using var profile = new ProfileFixture();
        using var pair = await Task.Run(() => new PipePair(), Token);
        using var broker = new CredentialBroker(profile.Store);
        broker.Attach(new BrokerChannel(pair.A));
        using var client = new BrokerChannel(pair.B);
        client.Listen((_, _) => throw new InvalidOperationException());
        using var store = new Profiles(client);
        var app = (App)Application.Current!;
        app.InitializeProfile(store);
        using var account = app.Account;
        account.RefreshBroker();
        profile.Store.Set("pin", LockCode.Create(pin));
        var owner = new Window { Content = new TextBlock() };
        owner.Show();
        var (gate, pending) = StartLock(app, owner);
        var deferred = app.CanPrompt(owner);
        Assert.False(deferred.IsCompleted);
        broker.Account.Edit(state => state.Upsert(new SyncedConnection(Id(), "Updated", "remote.test")));
        Assert.Empty(account.State.Connections);
        Find<TextBox>(gate, "UnlockPin").Text = pin;
        Click(gate, "Unlock");
        Assert.True(await deferred.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal("remote.test", Assert.Single(account.State.Connections).Host);
        await pending.WaitAsync(TimeSpan.FromSeconds(5), Token);
        owner.Close();
        Assert.False(await app.CanPrompt(owner));
    }

    [AvaloniaFact]
    public async Task MultipleVaultsRequireAnExplicitChoiceBeforeRecovery()
    {
        using var d = new Desktop();
        DriveVault first = new(Id(), 1, "First");
        DriveVault second = new(Id(), 1, "Second");
        var result = Launcher.SelectVault(d.Main, [first, second]);
        var dialog = await Child(d.Main, "Recover configuration");
        var list = Find<ComboBox>(dialog, "DriveVault");
        Assert.Equal(-1, list.SelectedIndex);
        var code = Code();
        Find<TextBox>(dialog, "RecoveryCode").Text = code;
        Pump();
        Assert.False(Find<Button>(dialog, "Recover").IsEnabled);
        list.SelectedIndex = 1;
        Pump();
        Assert.True(Find<Button>(dialog, "Recover").IsEnabled);
        Click(dialog, "Recover");
        Assert.Equal((second, code), await result);
    }

    [AvaloniaFact]
    public async Task BrowserSignInIsCancellableFromSettingsAndLauncher()
    {
        using var file = new ProfileFixture();
        string path = Path.Combine(file.Folder, "desktop.json");
        await File.WriteAllTextAsync(path, """{"installed":{"client_id":"fixture","client_secret":"fixture"}}""", Token);
        var prior = Environment.GetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT");
        try
        {
            Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", path);
            using var d = new Desktop();
            var browser = new WaitingBrowser();
            d.Account.CodeReceiver = browser;
            d.Account.ClientFactory = null;
            Click(d.Main, "Sync");
            await Until(() => browser.Attempts == 1);
            Assert.Contains("browser", d.Account.Status);
            Assert.True(Find<Button>(d.Main, "CancelSignIn").IsVisible);
            Click(d.Main, "CancelSignIn");
            await Until(() => !d.Account.Busy);
            Assert.Contains("try again", d.Account.Status);
            Assert.False(d.Account.CanSignOut);
            Assert.True(Find<Button>(d.Main, "Sync").IsVisible);
            Click(d.Main, "Settings");
            var settings = await SyncSettings(d.Main);
            Click(settings, "ConnectDrive");
            await Until(() => browser.Attempts == 2);
            Assert.Equal("Cancel sign-in", Find<Button>(settings, "ConnectDrive").Content);
            Click(settings, "ConnectDrive");
            await Until(() => !d.Account.Busy);
            Assert.False(d.Account.State.IsLinked);
            Assert.Equal("Connect Google Drive…", Find<Button>(settings, "ConnectDrive").Content);
            Click(settings, "ConnectDrive");
            await Until(() => browser.Attempts == 3);
            Click(settings, "Cancel");
            await Until(() => !d.Account.Busy);
            Assert.True(browser.ListenerToken.IsCancellationRequested);
            Assert.False(d.Account.SigningIn);
            Assert.True(Find<Button>(d.Main, "Sync").IsVisible);
        }
        finally { Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", prior); }
    }

    [AvaloniaFact]
    public async Task DeferredBrowserResponseCanBeDeclinedRetriedAndCancelledByShutdown()
    {
        using var file = new ProfileFixture();
        string path = Path.Combine(file.Folder, "desktop.json");
        await File.WriteAllTextAsync(path, """{"installed":{"client_id":"fixture","client_secret":"fixture"}}""", Token);
        var prior = Environment.GetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT");
        try
        {
            Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", path);
            var browser = new WaitingBrowser();
            using var account = new Account(file.Store) { CodeReceiver = browser };
            var signIn = account.Run(true, null, null, Token);
            await Until(() => browser.Attempts == 1);
            Assert.True(account.SigningIn);
            Assert.Contains("Keep this window open", account.Status);
            await account.BackgroundSync();
            Assert.False(browser.ListenerToken.IsCancellationRequested);
            Assert.False(signIn.IsCompleted);
            // Denial terminates before the SDK can attempt any token exchange.
            browser.Response.SetResult(new() { Error = "access_denied", ErrorDescription = "private fixture detail" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => signIn);
            Assert.Contains("declined", account.Status);
            Assert.DoesNotContain("private fixture detail", account.Status);
            Assert.False(account.Busy);
            Assert.False(account.SigningIn);
            Assert.False(account.CanSignOut);

            var retry = account.Run(true, null, null, Token);
            await Until(() => browser.Attempts == 2);
            browser.Response.SetException(new HttpListenerException(5, "private fixture detail"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => retry);
            Assert.Contains("browser response", account.Status);
            Assert.Contains("Sync to try again", account.Status);
            Assert.DoesNotContain("private fixture detail", account.Status);

            var pending = account.Run(true, null, null, Token);
            await Until(() => browser.Attempts == 3);
            account.Dispose();
            await pending.WaitAsync(Token);
            Assert.True(browser.ListenerToken.IsCancellationRequested);
            Assert.False(account.Busy);
            Assert.False(account.SigningIn);
            Assert.False(account.State.IsLinked);
        }
        finally { Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", prior); }
    }

    private sealed class WaitingBrowser : Google.Apis.Auth.OAuth2.ICodeReceiver
    {
        public string RedirectUri => "http://127.0.0.1:51235/";
        public int Attempts { get; private set; }
        public CancellationToken ListenerToken { get; private set; }
        public TaskCompletionSource<Google.Apis.Auth.OAuth2.Responses.AuthorizationCodeResponseUrl> Response { get; private set; } = null!;
        public async Task<Google.Apis.Auth.OAuth2.Responses.AuthorizationCodeResponseUrl> ReceiveCodeAsync(
            Google.Apis.Auth.OAuth2.Requests.AuthorizationCodeRequestUrl url, CancellationToken cancellationToken)
        {
            Assert.Equal("https://www.googleapis.com/auth/drive.appdata", url.Scope);
            Assert.Contains("code_challenge=", url.Build().Query);
            ListenerToken = cancellationToken;
            Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Attempts++;
            return await Response.Task.WaitAsync(cancellationToken);
        }
    }

    [AvaloniaFact]
    public async Task MissingSignInExplainsHowToUpdateWithoutAClientPicker()
    {
        using var file = new ProfileFixture();
        var prior = Environment.GetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT");
        try
        {
            Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", Path.Combine(file.Folder, "missing.json"));
            using var d = new Desktop();
            d.Account.ClientFactory = null;
            Click(d.Main, "Sync");
            var warning = await Child(d.Main, "BoostSSH");
            Assert.Contains("Install the latest BoostSSH", d.Account.Status);
            Assert.DoesNotContain("JSON", d.Account.Status);
            Assert.False(d.Account.CanSignOut);
            Click(warning, "OK");
            Assert.False(d.Account.State.IsLinked);
        }
        finally { Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", prior); }
    }

    [AvaloniaFact]
    public async Task FreshLauncherOffersDirectSignInWithoutAFilePicker()
    {
        using var d = new Desktop();
        Assert.Contains(d.Main.GetVisualDescendants().OfType<TextBlock>(),
            b => b.Text == "Save a connection or sync your address book.");
        Click(d.Main, "Sync");
        var empty = await Child(d.Main, "Set up Google Drive");
        Assert.True(Find<Button>(empty, "Cancel").IsFocused);
        Assert.Equal([false], d.RequestedTeamScopes);
        Click(empty, "Cancel");
        await Until(() => !d.Account.Busy);
        Assert.False(d.Account.State.IsLinked);
        Assert.Empty(await d.Drive.Client.DiscoverAsync(Token));
    }

    [Fact]
    public void DesktopResourceUsesInstalledClientFields()
    {
        using var data = new MemoryStream("""{"installed":{"client_id":"desktop","client_secret":"fixture"}}"""u8.ToArray());
        var client = Account.ReadClient(data);
        Assert.Equal("desktop", client.ClientId);
        Assert.Equal("fixture", client.ClientSecret);
    }

    [Fact]
    public void RejectsNonDesktopOrIncompleteClientFilesBeforeSaving()
    {
        using var profile = new ProfileFixture();
        string path = Path.Combine(profile.Folder, "test-client.json");
        foreach (string invalid in new[]
        {
            "[]", "{}", """{"installed":null}""", """{"installed":{}}""",
            """{"installed":{"client_id":123}}""", """{"installed":{"client_id":"sample"}}""",
            """{"installed":{"client_id":"sample","client_secret":null}}""",
            """{"installed":{"client_id":"","client_secret":"sample"}}""",
            """{"installed":{"client_id":"sample","client_secret":""}}"""
        })
        {
            File.WriteAllText(path, invalid);
            Assert.Throws<InvalidDataException>(() => Account.ReadClient(path));
        }
    }

    [AvaloniaFact]
    public async Task LinkedVaultRecoveryConfirmsBeforeMergingAndKeepsOfflineEdits()
    {
        using var d = new Desktop();
        await d.Create();
        var original = d.Account.State;
        var remote = new SyncState(new LocalVault { Version = 1, Device = Id(), Snapshot = original.Copy().Snapshot });
        remote.Upsert(new SyncedSnippet(Id(), "Android", "echo phone"));
        var code = Code();
        byte[] root = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        d.Drive.Add(VaultCrypto.Encrypt(root, VaultCrypto.RecoverySecret(code), "key-wrap",
            original.VaultId, 2, remote.Data.Device, 1));
        d.Drive.Add(VaultCrypto.Encrypt(Wire.Encode(remote.Snapshot), root, "snapshot",
            original.VaultId, 2, remote.Data.Device, 2));
        d.Account.Edit(s => s.Upsert(new SyncedConnection(Id(), "Unsynced", "desktop.test")));
        await d.Account.BackgroundSync();
        Assert.Contains("paused", d.Account.Status);
        int uploads = d.Drive.Uploads;
        Click(d.Main, "Settings");
        var settings = await SyncSettings(d.Main);
        Assert.True(Find<Button>(settings, "RecoverLinked").IsEnabled);
        Click(settings, "RecoverLinked");
        Click(await Child(settings, "Recover linked vault"), "Cancel");
        async Task Enter(string value, string choice)
        {
            Click(settings, "RecoverLinked");
            await Answer(settings, "Recover linked vault", value);
            Click(await Child(settings, "Confirm recovery"), choice);
        }
        await Enter(code, "Cancel");
        await Enter(Code(), "Recover");
        Click(await Child(settings, "BoostSSH"), "OK");
        Assert.Equal(uploads, d.Drive.Uploads);
        Assert.Equal(1, d.Account.State.Data.Epoch);
        Assert.True(d.Account.State.HasPendingChanges);
        await Enter(code, "Recover");
        await Until(() => !settings.IsVisible && !d.Account.Busy);
        using var reopened = new Account(d.Store);
        Assert.Equal(2, reopened.State.Data.Epoch);
        Assert.Equal(original.Data.Device, reopened.State.Data.Device);
        Assert.Equal("Android", Assert.Single(reopened.State.Snippets).Name);
        Assert.Equal("Unsynced", Assert.Single(reopened.State.Connections).Name);
        var api = d.Drive.Client;
        var merged = await api.RestoreAsync(Assert.Single(await api.DiscoverAsync(Token)), code, Token);
        Assert.Equal(reopened.State.Connections, merged.Connections);
        Assert.Equal(reopened.State.Snippets, merged.Snippets);
    }

    [Fact]
    public async Task RecoveryRejectsRollbackUnrelatedVaultAndMissingNewHistory()
    {
        using var drive = new TestDrive();
        var api = drive.Client;
        string code = Code();
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.RecoverAsync(SyncState.CreateLocal(), code, Token));
        var current = await api.CreateAsync(code, Token);
        var before = current.Export();
        var rollback = current.Copy();
        rollback.Data.Epoch = 2;
        await Assert.ThrowsAsync<InvalidDataException>(() => api.RecoverAsync(rollback, code, Token));
        var header = drive.Items[0];
        drive.Items.Remove(header);
        drive.Add(header.Envelope with { VaultId = Id() });
        await Assert.ThrowsAsync<InvalidDataException>(() => api.RecoverAsync(current, code, Token));
        var different = drive.Add(VaultCrypto.Encrypt(new byte[32], VaultCrypto.RecoverySecret(code),
            "key-wrap", current.VaultId, 1, Id(), 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.RecoverAsync(current, code, Token));
        drive.Items.Remove(different);
        drive.Add(VaultCrypto.Encrypt(current.Data.Root!, VaultCrypto.RecoverySecret(code),
            "key-wrap", current.VaultId, 1, Id(), 1));
        var rewrapped = await api.RecoverAsync(current, code, Token);
        Assert.NotEqual(current.Data.HeaderDigest, rewrapped.Data.HeaderDigest);
        Assert.Equal(current.Data.Received, rewrapped.Data.Received);
        drive.Add(VaultCrypto.Encrypt(new byte[32], VaultCrypto.RecoverySecret(code),
            "key-wrap", current.VaultId, 2, Id(), 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.RecoverAsync(current, code, Token));
        Assert.Equal(before, current.Export());
        Assert.Equal(2, drive.Uploads);
    }

    [AvaloniaFact]
    public async Task TeamDialogsReviewSecretsRefreshBeforeOpeningAndForgetRevokedViews()
    {
        using var d = new Desktop();
        d.Account.Edit(s => s.Upsert(new SyncedConnection(Id(), "Host", "team.test", Username: "tester")));
        await d.Create();
        LauncherMenuTests.Choose(d.Main, "Manage", "Teams");
        var teams = await Child(d.Main, "Shared collections");
        var rows = teams.GetVisualDescendants().OfType<ListBox>().Single();
        Click(teams, "OpenShared");
        Click(teams, "Join");
        Click(await Child(teams, "Join shared collection"), "Cancel");
        Click(teams, "Join");
        await Answer(teams, "Join shared collection", "folder");
        Click(await Child(teams, "Join shared collection"), "Cancel");
        Click(teams, "NewCollection");
        Click(await Child(teams, "Create collection"), "Cancel");
        Click(teams, "NewCollection");
        await Answer(teams, "Create collection", "Cancelled");
        Click(await Child(teams, "Create collection"), "Cancel");
        Click(teams, "NewCollection");
        await Answer(teams, "Create collection", "Cancelled");
        await Answer(teams, "Create collection", "root");
        Click(await Child(teams, "Save the collection recovery code"), "Cancel");
        Assert.Empty(d.Account.State.Collections);
        Click(teams, "Load");
        Assert.Empty(rows.Items);
        Click(teams, "NewCollection");
        await Answer(teams, "Create collection", "Example");
        await Answer(teams, "Create collection", "root");
        var confirmation = await Child(teams, "Save the collection recovery code");
        var code = Find<TextBox>(confirmation, "CollectionKey");
        Assert.True(code.IsReadOnly);
        string secret = code.Text!;
        Click(confirmation, "Create");
        await Until(() => !d.Account.Busy && d.Account.State.Collections.Count == 1);
        var collection = Assert.Single(d.Account.State.Collections);
        Assert.Equal("Example", collection.Name);
        Assert.Contains(true, d.RequestedTeamScopes);
        Click(teams, "Load");
        await Until(() => !d.Account.Busy);
        Click(teams, "Publish");
        Assert.Empty(rows.Items);
        Find<ComboBox>(teams, "PublishSource").SelectedIndex = 0;
        Find<CheckBox>(teams, "IncludeCredentials").IsChecked = true;
        Click(teams, "Publish");
        Click(await Child(teams, "Publish including credentials"), "Cancel");
        Assert.Empty(rows.Items);
        Find<CheckBox>(teams, "IncludeCredentials").IsChecked = false;
        Click(teams, "Publish");
        Click(await Child(teams, "Publish shared copy"), "Publish");
        await Until(() => rows.ItemCount == 1);
        rows.SelectedIndex = 0;
        Click(teams, "OpenShared");
        Click(await Child(teams, "SSH login"), "Cancel");
        Click(teams, "OpenShared");
        await Answer(teams, "SSH login", "tester");
        Click(await Child(teams, "Connect to shared host"), "Cancel");
        d.Drive.DeniedFolder = collection.FolderId;
        Click(teams, "OpenShared");
        await Until(() => rows.ItemCount == 0);
        d.Drive.DeniedFolder = null;
        var folder = d.Drive.Folders[collection.FolderId];
        d.Drive.Folders[collection.FolderId] = folder with { Capabilities = new(false, false) };
        Click(teams, "Load");
        await Until(() => rows.ItemCount == 1);
        Assert.Contains(teams.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Read only");
        d.Drive.Folders[collection.FolderId] = folder;
        Click(teams, "Leave");
        Click(await Child(teams, "Leave collection"), "Cancel");
        Click(teams, "Leave");
        Click(await Child(teams, "Leave collection"), "Leave");
        await Until(() => d.Account.State.Collections.Count == 0);
        Click(teams, "Join");
        await Answer(teams, "Join shared collection", collection.FolderId);
        await Answer(teams, "Join shared collection", secret);
        await Until(() => !d.Account.Busy && d.Account.State.Collections.Count == 1);
        Click(teams, "Load");
        await Until(() => rows.ItemCount == 1);
        Click(teams, "Close");
        Assert.Empty(d.Main.OwnedWindows);
    }

    [AvaloniaFact]
    public async Task ExplicitPublicationSendsTheReviewedRouteAndStartupToTheBrokerAndOnlyATicketToTheWorker()
    {
        using var d = new Desktop();
        var snippet = new SyncedSnippet(Id(), "Start", "echo ready");
        var login = new SyncedIdentity(Id(), "Example identity", "demo", "synthetic-password",
            "synthetic-private-key", SnippetId: snippet.Id);
        var jump = new SyncedConnection(Id(), "Gateway", "gateway.test", IdentityId: login.Id);
        var target = new SyncedConnection(Id(), "Roaming", "roam.test", IdentityId: login.Id,
            Protocol: "mosh", ViaId: jump.Id, MoshCommand: "mosh-server new");
        d.Account.Edit(s =>
        {
            s.Upsert(snippet);
            s.Upsert(login);
            s.Upsert(jump);
            s.Upsert(target);
        });
        await d.Create();
        await d.Account.SaveCollection((api, state, ct) => api.CreateCollectionAsync(state, "root", "Group", Code(), ct));
        LauncherMenuTests.Choose(d.Main, "Manage", "Teams");
        var teams = await Child(d.Main, "Shared collections");
        var source = Find<ComboBox>(teams, "PublishSource");
        source.SelectedIndex = source.Items.Cast<string>().ToList().IndexOf(target.Name);
        var include = Find<CheckBox>(teams, "IncludeCredentials");
        Assert.False(include.IsChecked);
        include.IsChecked = true;
        Click(teams, "Publish");
        var preview = await Child(teams, "Publish including credentials");
        var text = string.Join(" ", preview.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        Assert.Contains("gateway.test", text);
        Assert.Contains("roam.test", text);
        Assert.Contains("passwords and keys", text);
        Assert.DoesNotContain(login.Password, text);
        Assert.DoesNotContain(login.PrivateKey, text);
        Click(preview, "Publish");
        var sessions = teams.GetVisualDescendants().OfType<ListBox>().Single();
        await Until(() => sessions.ItemCount == 2);
        Assert.False(include.IsChecked);
        sessions.SelectedItem = sessions.Items.OfType<ListBoxItem>().Single(i => Equals(i.Content, target.Name));
        Click(teams, "OpenShared");
        var confirm = await Child(teams, "Connect to shared host");
        Assert.Contains(confirm.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(snippet.Content) == true);
        Click(confirm, "Connect");
        var request = await d.ReadWorkerRequest().WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(Op.Open, request.Kind);
        Assert.Equal("ticket", request.Text);
        Assert.Null(request.Start);
        var issued = Assert.IsType<LoginRequest>(d.Issued);
        Assert.Equal(request.Id, issued.Session);
        var collection = Assert.Single(d.Account.State.Collections);
        Assert.Equal(collection.Id, issued.Collection);
        Assert.Equal((target.Host, target.Protocol, login.Username, snippet.Content, target.MoshCommand),
            (issued.Target.Host, issued.Target.Protocol, issued.Target.Username, issued.Startup, issued.Target.MoshCommand));
        var shared = await d.Drive.Client.OpenCollectionAsync(d.Account.State, collection.Id, Token);
        Assert.Equal(jump.Host, Assert.Single(App.Route(issued.Target, shared.Connections)).Host);
        Assert.Empty(d.Main.OwnedWindows);
    }

    [AvaloniaFact]
    public async Task TeamLaunchRefusesUnsupportedTransportOrChangesSinceTheListWasShown()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "Local", "cmd", Protocol: "local");
        d.Account.Edit(s => s.Upsert(profile));
        await d.Create();
        await d.Account.SaveCollection((api, state, ct) => api.CreateCollectionAsync(state, "root", "Team", Code(), ct));
        var collection = Assert.Single(d.Account.State.Collections);
        var copy = await d.Account.Shared(async (api, state, ct) =>
            await api.PublishConnectionAsync(state, collection.Id, state.PreviewPublication(profile.Id), ct));
        var shared = Assert.Single(copy!.Connections);
        LauncherMenuTests.Choose(d.Main, "Manage", "Teams");
        var teams = await Child(d.Main, "Shared collections");
        var sessions = teams.GetVisualDescendants().OfType<ListBox>().Single();
        async Task Load()
        {
            Click(teams, "Load");
            await Until(() => sessions.ItemCount == 1);
            sessions.SelectedIndex = 0;
        }
        async Task Refuse(string reason)
        {
            Click(teams, "OpenShared");
            await Until(() => sessions.ItemCount == 0);
            Assert.Contains(teams.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(reason) == true);
            Assert.Empty(teams.OwnedWindows);
        }
        await Load();
        await Refuse("SSH and Mosh");
        await Load();

        // A second synthetic team member makes a concurrent route edit, then deletes it.
        string device = Id();
        var incoming = VaultSnapshot.Empty(collection.Id);
        var link = d.Account.State.ReadLink(collection.Id);
        void Publish(VaultRow? row, int sequence)
        {
            incoming.Write("Connection:" + shared.Id, row, device);
            d.Drive.Add(VaultCrypto.Encrypt(Wire.Encode(incoming), Convert.FromBase64String(link.Key),
                "snapshot", collection.Id, collection.Epoch, device, sequence), collection.FolderId);
        }
        Publish(new(shared.Id, 1, new() { ["type"] = "0", ["address"] = "changed.test" }), 1);
        await Refuse("conflict review");
        await Load();
        Publish(null, 2);
        await Refuse("conflict review");
        Click(teams, "Close");
    }

    [AvaloniaFact]
    public async Task SettingsBackupRequiresConfirmationAndOnlyPublishesCompleteFiles()
    {
        using var d = new Desktop();
        using var files = new ProfileFixture();
        var path = Path.Combine(files.Folder, "exported.json");
        var record = new SyncedIdentity(Id(), "Example", "alice", "synthetic-password");
        d.Account.Edit(s => s.Upsert(record));
        Click(d.Main, "Settings");
        var dialog = await SyncSettings(d.Main);
        d.Main.SelectBackupPath = _ => Task.FromResult<string?>(null);
        Click(dialog, "Export");
        Assert.Empty(dialog.OwnedWindows);
        d.Main.SelectBackupPath = _ => Task.FromResult<string?>(path);
        Click(dialog, "Export");
        Click(await Child(dialog, "Encrypted backup"), "Cancel");
        Assert.False(File.Exists(path));
        Click(dialog, "Export");
        await Answer(dialog, "Encrypted backup", "pass");
        await Answer(dialog, "Encrypted backup", "mismatch");
        Click(await Child(dialog, "BoostSSH"), "OK");
        Assert.False(File.Exists(path));
        Click(dialog, "Export");
        await Answer(dialog, "Encrypted backup", "pass");
        await Answer(dialog, "Encrypted backup", "pass");
        Click(await Child(dialog, "BoostSSH"), "OK");
        Assert.True(File.Exists(path));
        Assert.DoesNotContain(record.Password, await File.ReadAllTextAsync(path, Token));
        Click(dialog, "Import");
        await Answer(dialog, "Encrypted backup", "pass");
        Click(await Child(dialog, "Import"), "Cancel");
        Click(dialog, "Import");
        await Answer(dialog, "Encrypted backup", "pass");
        Click(await Child(dialog, "Import"), "Import");
        var success = await Child(dialog, "BoostSSH");
        Assert.Contains(success.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Backup imported.");
        Click(success, "OK");
        Assert.Equal(record, Assert.Single(d.Account.State.Identities));
        Assert.Empty(Directory.GetFiles(files.Folder, "*.partial"));
        Click(dialog, "Cancel");
    }

    [Fact]
    public async Task ManualSyncConsumesPendingEditsWithoutASecondAutomaticRequest()
    {
        using var profile = new ProfileFixture();
        using var drive = new TestDrive();
        using var transport = new HttpClient(drive, false);
        using var account = new Account(profile.Store);
        int calls = 0;
        account.ClientFactory = (_, checkpoint) =>
        {
            Interlocked.Increment(ref calls);
            return new DriveSyncClient(transport, checkpoint);
        };
        await account.Run(true, _ => Task.FromResult<(DriveVault?, string)?>((null, Code())), null, Token);
        account.Edit(state => state.Upsert(new SyncedGroup(Id(), "A")));
        account.Edit(state => state.Upsert(new SyncedGroup(Id(), "B")));
        await account.Run(true, null, null, Token);
        Assert.False(account.State.HasPendingChanges);
        int afterSync = Volatile.Read(ref calls);
        // Wait beyond the normal five-second debounce period.
        await Task.Delay(TimeSpan.FromSeconds(6), Token);
        Assert.Equal(afterSync, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task SerializedSyncCheckpointsAndRetrySurviveRestart()
    {
        using var profile = new ProfileFixture();
        using var drive = new TestDrive();
        using var transport = new HttpClient(drive, false);
        using var account = new Account(profile.Store);
        account.ClientFactory = (_, checkpoint) => new DriveSyncClient(transport, checkpoint);
        await Assert.ThrowsAsync<InvalidOperationException>(account.TranscriptClient);
        await Assert.ThrowsAsync<InvalidOperationException>(() => account.Shared((_, _, _) => Task.FromResult<TeamView?>(null)));
        await account.Run(true, null, null, Token);
        await account.Run(true, async vaults =>
        {
            Assert.Empty(vaults);
            Assert.True(account.Busy);
            Assert.False(account.CanSignOut);
            account.Edit(s => s.Upsert(new SyncedGroup(Id(), "During setup")));
            await Task.Yield();
            return (null, Code());
        }, null, Token);
        Assert.Equal("During setup", Assert.Single(account.State.Groups).Name);
        await account.Shared(async (_, _, _) =>
        {
            account.Edit(s => s.Upsert(new SyncedGroup(Id(), "During collection read")));
            await account.BackgroundSync();
            Assert.False(account.State.HasPendingChanges);
            return null;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(account.TranscriptClient);
        using var otherProfile = new ProfileFixture();
        using var other = new Account(otherProfile.Store) { ClientFactory = account.ClientFactory };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            other.Run(true, _ => Task.FromResult<(DriveVault?, string)?>((null, Code())), null, Token));
        Assert.False(other.State.IsLinked);
        account.Edit(s => s.Upsert(new SyncedIdentity(Id(), "A", "Alice", Password: "synthetic")));
        drive.LoseReceipt = true;
        await account.BackgroundSync();
        Assert.Contains("paused", account.Status);
        int count = drive.Uploads;
        using var next = new Account(profile.Store) { ClientFactory = account.ClientFactory };
        Assert.True(next.State.HasPendingChanges);
        Assert.NotNull(next.State.Data.PendingUpload);
        drive.LoseReceipt = false;
        await next.BackgroundSync();
        Assert.Equal(count, drive.Uploads);
        Assert.Null(next.State.Data.PendingUpload);
        Assert.Equal("synthetic", Assert.Single(next.State.Identities).Password);
        drive.Fail = HttpStatusCode.Unauthorized;
        await next.BackgroundSync();
        Assert.Contains("paused", next.Status);
    }

    [Fact]
    public async Task AtomicBackupImportAndSignOutKeepTheProtectedLocalProfile()
    {
        using var profile = new ProfileFixture();
        using var drive = new TestDrive();
        using var transport = new HttpClient(drive, false);
        using var account = new Account(profile.Store);
        account.ClientFactory = (_, checkpoint) => new DriveSyncClient(transport, checkpoint);
        int changes = 0;
        account.Changed += () => changes++;
        await account.Run(true, _ => Task.FromResult<(DriveVault?, string)?>((null, Code())), null, Token);
        var source = SyncState.CreateLocal();
        source.Upsert(new SyncedSnippet(Id(), "Imported", "echo hello"));
        string path = Path.Combine(profile.Folder, "fixture.json");
        await AtomicFile.Write(path, stream => LocalBackup.ExportAsync(source, stream, "fixture", Token), false);
        await using (var file = File.OpenRead(path))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => account.Import(file, "wrong"));
            Assert.Empty(account.State.Snippets);
            file.Position = 0;
            await account.Import(file, "fixture");
        }
        Assert.Single(account.State.Snippets);
        string config = Path.Combine(profile.Folder, "synthetic-client.json");
        await File.WriteAllTextAsync(config, """{"installed":{"client_id":"fixture","client_secret":"synthetic"}}""", Token);
        string? old = Environment.GetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT");
        try
        {
            Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", config);
            profile.Store.Set("Google.fixture", "synthetic");
            profile.Store.Set("Google.fixture.collections", "synthetic");
            account.SignOut();
            Assert.Null(profile.Store.Get<string>("Google.fixture"));
            Assert.Null(profile.Store.Get<string>("Google.fixture.collections"));
            Assert.Contains("Signed out", account.Status);
            using var reopened = new Account(profile.Store);
            Assert.Single(reopened.State.Snippets);
            await reopened.BackgroundSync(); // No refresh token. Background requests must not launch a browser.
            Assert.Contains("reconnect", reopened.Status);
            File.Delete(config);
            Assert.True(reopened.CanSignOut);
            reopened.SignOut();
            Assert.False(reopened.CanSignOut);
            Assert.True(changes > 0);
            await File.WriteAllTextAsync(config, "{}", Token);
            await Assert.ThrowsAsync<InvalidDataException>(() => reopened.Shared((_, _, _) => Task.FromResult<TeamView?>(null)));
            File.Delete(config);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.Run(true, null, null, Token));
            Assert.Contains("Google Drive sign-in is unavailable", reopened.Status);
        }
        finally { Environment.SetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT", old); }
    }
}
