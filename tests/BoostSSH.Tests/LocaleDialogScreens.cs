using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Transcripts;

namespace BoostSSH.Tests;

public sealed partial class LocaleUiTests
{
    private static readonly string[] DialogInventory =
    [
        "launcher/manage-menu", "launcher/row-menu", "launcher/kube-row-menu", "launcher/saved",
        "profiles/groups-empty", "profiles/groups", "profiles/forwards",
        "profile/new", "profile/ssh", "profile/telnet", "profile/local", "profile/mosh",
        "profile/copy", "profile/delete", "profile/validation", "profile/login",
        "icon/picker", "icon/search", "icon/licenses",
        "forwards/new", "forwards/error", "forwards/saved", "forwards/review",
        "identity/new", "identity/saved", "snippet/new", "snippet/saved", "snippet/test",
        "settings", "settings/terminal", "settings/font-licenses", "settings/security-tab", "settings/security", "settings/backup", "settings/unlock", "settings/sync",
        "settings/assistants", "settings/assistants-enabled", "assistant/connections-empty",
        "assistant/rules-empty", "assistant/rules", "assistant/connections", "assistant/duplicate-alias",
        "sync/setup", "sync/recover", "sync/linked", "sync/linked-recovery", "sync/conflict",
        "sharing/collections", "sharing/join", "sharing/new", "sharing/recovery",
        "agent/request", "agent/restricted", "agent/rules", "agent/settings", "agent/aliases",
        "agent/setup", "agent/forward", "broker/request", "broker/retry",
        "logs/empty", "logs/populated", "logs/confirm"
    ];

    private static T DialogControl<T>(Window owner, string id) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void CheckTechnical(Window owner, params string[] ids)
    {
        foreach (var id in ids)
            Assert.Equal(FlowDirection.LeftToRight, DialogControl<Control>(owner, id).FlowDirection);
    }

    private static void PressDialog(Window owner, string id)
    {
        var button = DialogControl<Button>(owner, id);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, id);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static Window DialogChild(Window owner)
    {
        Dispatcher.UIThread.RunJobs();
        var child = Assert.Single(owner.OwnedWindows);
        child.UpdateLayout();
        return child;
    }

    private void InspectChild(Window owner, string id)
    {
        var window = DialogChild(owner);
        Observe(id, window);
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private void InspectMenu(Window owner, string opener, string id)
    {
        PressDialog(owner, opener);
        var menu = DialogControl<Button>(owner, opener).ContextMenu!;
        Assert.True(menu.IsOpen);
        Observe(id, menu);
        menu.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private async Task DialogScreens(WindowTests.Desktop desktop)
    {
        var main = desktop.Main;
        InspectMenu(main, "Manage", "launcher/manage-menu");
        var clusterLauncher = new Launcher(desktop.App, new SampleClusters { IncludeSaved = true });
        try
        {
            clusterLauncher.Show(main);
            PumpLayout();
            var clusters = DialogControl<ListBox>(clusterLauncher, "Connections");
            clusters.SelectedItem = Assert.Single(clusters.Items.OfType<ListBoxItem>(), item =>
                AutomationProperties.GetAutomationId(item)?.StartsWith("Profile-kube:", StringComparison.Ordinal) == true);
            PressDialog(clusterLauncher, "More");
            var menu = DialogControl<Button>(clusterLauncher, "More").ContextMenu!;
            Assert.True(menu.IsOpen);
            Assert.Equal(new[] { "RowEdit", "ConnectionIcon", "Delete" },
                menu.Items.OfType<MenuItem>().Select(AutomationProperties.GetAutomationId));
            Observe("launcher/kube-row-menu", menu);
            menu.Close();
            PumpLayout();
        }
        finally { clusterLauncher.Close(); }
        LauncherMenuTests.Choose(main, "Manage", "Groups");
        InspectChild(main, "profiles/groups-empty");

        PressDialog(main, "Settings");
        var settings = DialogChild(main);
        SelectSettings(settings, "SettingsAssistants");
        Observe("settings/assistants", settings);
        PressDialog(settings, "McpConnections");
        InspectChild(settings, "assistant/connections-empty");
        PressDialog(settings, "McpRules");
        InspectChild(settings, "assistant/rules-empty");
        settings.Close();

        static string Id() => Guid.NewGuid().ToString();
        var group = new SyncedGroup(Id(), "Development");
        var host = new SyncedConnection(Id(), "Build server", "build.example.test", 2200, "sam", GroupId: group.Id);
        desktop.Account.Edit(state =>
        {
            state.Upsert(group);
            state.Upsert(host);
            state.Upsert(new SyncedConnection(Id(), "Application server", "app.example.test", ViaId: host.Id));
            state.Upsert(new SyncedForward(Id(), "Dashboard", host.Id, "dashboard.example.test", 8080, 80));
            state.Upsert(new SyncedSnippet(Id(), "Status", "echo example"));
            state.Upsert(new SyncedIdentity(Id(), "Example", "sam", "sample"));
        });
        var list = DialogControl<ListBox>(main, "Connections");
        list.SelectedItem = list.Items.OfType<ListBoxItem>().Single(item => item.Tag is SyncedConnection p && p.Id == host.Id);
        Observe("launcher/saved", main);
        InspectMenu(main, "More", "launcher/row-menu");
        LauncherMenuTests.Choose(main, "More", "Delete");
        InspectChild(main, "profile/delete");
        LauncherMenuTests.Choose(main, "More", "DuplicateProfile");
        InspectChild(main, "profile/copy");
        LauncherMenuTests.Choose(main, "Manage", "Groups");
        InspectChild(main, "profiles/groups");
        LauncherMenuTests.Choose(main, "Manage", "PortForwards");
        InspectChild(main, "profiles/forwards");

        await EditorScreens(desktop, host);
        AssistantSettings(desktop, host);
        await SyncScreens(desktop);
        await AgentScreens(main);
        await LogScreens(desktop);
        await LockScreen(desktop);
        Assert.Empty(main.OwnedWindows);
    }

    private async Task EditorScreens(WindowTests.Desktop desktop, SyncedConnection host)
    {
        var main = desktop.Main;
        PressDialog(main, "NewProfile");
        var editor = DialogChild(main);
        Observe("profile/new", editor);
        CheckTechnical(editor, "ProfileHost", "Port", "Username");
        PressDialog(editor, "SaveProfile");
        InspectChild(editor, "profile/validation");
        var protocol = DialogControl<ComboBox>(editor, "ProfileProtocol");
        protocol.SelectedIndex = 1;
        Observe("profile/telnet", editor);
        protocol.SelectedIndex = 2;
        Observe("profile/local", editor);
        protocol.SelectedIndex = 3;
        Observe("profile/mosh", editor);
        editor.Close();

        var edit = Editors.Profile(main, desktop.Account, host);
        editor = DialogChild(main);
        Observe("profile/ssh", editor);
        PressDialog(editor, "SavedPorts");
        var forwards = DialogChild(editor);
        Observe("forwards/new", forwards);
        CheckTechnical(forwards, "PortNumber", "PortDestination");
        PressDialog(forwards, "ApplyPort");
        Observe("forwards/error", forwards);
        DialogControl<ListBox>(forwards, "PortRules").SelectedIndex = 0;
        Observe("forwards/saved", forwards);
        PressDialog(forwards, "Done");
        PressDialog(editor, "EditConnectionIcon");
        var picker = DialogChild(editor);
        Observe("icon/picker", picker);
        DialogControl<TextBox>(picker, "IconEmoji").Text = "sun";
        Observe("icon/search", picker);
        PressDialog(picker, "EmojiLicense");
        InspectChild(picker, "icon/licenses");
        picker.Close();
        editor.Close();
        await edit;

        var review = SavedForwards.Review(main, host, desktop.Account.State);
        InspectChild(main, "forwards/review");
        Assert.Null(await review);

        var login = Ui.Ask(main, Strings.Get("SSH login"), Strings.Get("Username"));
        InspectChild(main, "profile/login");
        Assert.Null(await login);

        Editors.Identities(main, desktop.Account);
        var identities = DialogChild(main);
        Observe("identity/new", identities);
        CheckTechnical(identities, "User");
        DialogControl<ComboBox>(identities, "Identity").SelectedIndex = 1;
        Observe("identity/saved", identities);
        identities.Close();
        Editors.Snippets(main, desktop.App);
        var snippets = DialogChild(main);
        Observe("snippet/new", snippets);
        DialogControl<ComboBox>(snippets, "Snippet").SelectedIndex = 1;
        DialogControl<ComboBox>(snippets, "TestTarget").SelectedIndex = 1;
        Observe("snippet/saved", snippets);
        CheckTechnical(snippets, "Commands");
        PressDialog(snippets, "TestSnippet");
        InspectChild(snippets, "snippet/test");
        snippets.Close();
    }

    private static void SelectSettings(Window settings, string tab)
    {
        var tabs = DialogControl<TabControl>(settings, "SettingsTabs");
        var page = DialogControl<TabItem>(settings, tab);
        tabs.SelectedItem = page;
        Dispatcher.UIThread.RunJobs();
        settings.UpdateLayout();
        Assert.True(page.IsSelected);
    }

    private void AssistantSettings(WindowTests.Desktop desktop, SyncedConnection host)
    {
        var main = desktop.Main;
        var assistant = desktop.App.Assistant;
        // The test profile has no listener. Keep it suspended even while the mock client
        // exercises the settings tabs.
        assistant.Suspend();
        using var client = new McpClientSession("Example assistant");
        try
        {
            var rule = new McpRule(Path.Combine(desktop.Folder, "example.exe"), McpAccess.Never);
            assistant.Apply(new(true, McpAccess.Prompt, [rule], [new(host.Id, "Preview")]));
            assistant.Add(client);

            PressDialog(main, "Settings");
            var settings = DialogChild(main);
            SelectSettings(settings, "SettingsAssistants");
            Observe("settings/assistants-enabled", settings);
            PressDialog(settings, "McpRules");
            InspectChild(settings, "assistant/rules");
            PressDialog(settings, "McpConnections");
            var aliases = DialogChild(settings);
            Observe("assistant/connections", aliases);
            var list = DialogControl<ListBox>(aliases, "McpConnectionList");
            var alias = DialogControl<TextBox>(aliases, "McpAlias");
            list.SelectedIndex = 0;
            alias.Text = "Example";
            list.SelectedIndex = 1;
            alias.Text = "Example";
            PressDialog(aliases, "McpAliasesDone");
            InspectChild(aliases, "assistant/duplicate-alias");
            aliases.Close();
            settings.Close();
        }
        finally
        {
            assistant.Apply(McpSettings.Off);
            assistant.Resume();
        }
    }

    private async Task SyncScreens(WindowTests.Desktop desktop)
    {
        var main = desktop.Main;
        PressDialog(main, "Settings");
        var settings = DialogChild(main);
        SelectSettings(settings, "SettingsGeneral");
        Observe("settings", settings);
        SelectSettings(settings, "SettingsTerminal");
        Observe("settings/terminal", settings);
        CheckTechnical(settings, "TerminalFont", "TerminalType", "TerminalBackspace", "TerminalFontSize", "TerminalMargin");
        PressDialog(settings, "TerminalFontLicenses");
        InspectChild(settings, "settings/font-licenses");
        SelectSettings(settings, "SettingsSecurity");
        Observe("settings/security-tab", settings);
        PressDialog(settings, "Security");
        InspectChild(settings, "settings/security");
        SelectSettings(settings, "SettingsSync");
        Observe("settings/sync", settings);
        main.SelectBackupPath = _ => Task.FromResult<string?>(Path.Combine(desktop.Folder, "example.json"));
        PressDialog(settings, "Export");
        InspectChild(settings, "settings/backup");
        main.SelectBackupPath = null;
        settings.Close();

        var setup = Launcher.SelectVault(main, []);
        CheckTechnical(DialogChild(main), "RecoveryCode");
        InspectChild(main, "sync/setup");
        Assert.Null(await setup);
        var restore = Launcher.SelectVault(main, [new(Guid.NewGuid().ToString(), 1, "Example")]);
        CheckTechnical(DialogChild(main), "RecoveryCode");
        InspectChild(main, "sync/recover");
        Assert.Null(await restore);

        // Project the linked UI in memory. Never sign in, create a vault or transmit data.
        var local = desktop.Account.State;
        local.LinkedView = true;
        try
        {
            PressDialog(main, "Settings");
            settings = DialogChild(main);
            SelectSettings(settings, "SettingsSync");
            Observe("sync/linked", settings);
            PressDialog(settings, "RecoverLinked");
            InspectChild(settings, "sync/linked-recovery");
            settings.Close();

            LauncherMenuTests.Choose(main, "Manage", "Teams");
            var collections = DialogChild(main);
            Observe("sharing/collections", collections);
            PressDialog(collections, "Join");
            InspectChild(collections, "sharing/join");
            PressDialog(collections, "NewCollection");
            var name = DialogChild(collections);
            Observe("sharing/new", name);
            DialogControl<TextBox>(name, "Response").Text = "Example";
            PressDialog(name, "Continue");
            PressDialog(DialogChild(collections), "Continue");
            CheckTechnical(DialogChild(collections), "CollectionKey");
            InspectChild(collections, "sharing/recovery");
            collections.Close();
        }
        finally { local.LinkedView = false; }

        // Two synthetic devices edit a copy of the same snapshot, then defer the choice.
        var remote = new SyncState(new LocalVault
        {
            Version = 1, Device = Guid.NewGuid().ToString(), Snapshot = local.Copy().Snapshot
        });
        var profile = local.Connections.First();
        remote.Upsert(profile with { Name = "Mobile" });
        local.Upsert(profile with { Name = "Desktop" });
        local.Snapshot.Merge(remote.Snapshot);
        var review = main.Review();
        InspectChild(main, "sync/conflict");
        await review;
    }

    private static async Task AwaitDialogState(Func<bool> ready)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(1, deadline.Token);
    }

    private async Task AgentScreens(Window main)
    {
        AgentCallerNode[] chain = [new(44, "ssh.exe", "", 2), new(43, "demo.exe", "", 1)];
        var request = new AgentCallerRequest(chain, 0, "Sign", "SHA256:Example", false, false, false, false, null);
        var prompt = AgentPrompt.Ask(main, request);
        CheckTechnical(DialogChild(main), "AgentTarget", "AgentFingerprint");
        InspectChild(main, "agent/request");
        Assert.Equal(new AgentCallerAnswer(), await prompt);
        prompt = AgentPrompt.Ask(main, request with
        {
            Wsl = true, WslInfo = "Example", Incomplete = true, Restricted = true, Operation = "List keys"
        });
        InspectChild(main, "agent/restricted");
        Assert.Equal(new AgentCallerAnswer(), await prompt);
        var policy = AgentPrompt.Settings(main, new());
        InspectChild(main, "agent/rules");
        Assert.Null(await policy);

        // Reuse the fake broker so the settings, keys and commands never touch a real agent.
        using var fixture = new AgentWindowsTests.Fixture();
        var key = fixture.Keys[0];
        fixture.Config = new(true, true, [key.Id], [key.Id], new(), new() { [key.Id] = key.Version });
        var target = fixture.Add();
        var preferences = AgentWindows.Settings(main, fixture.Account);
        await AwaitDialogState(() => main.OwnedWindows.Any());
        var window = DialogChild(main);
        Observe("agent/settings", window);
        PressDialog(window, "WindowsAliases");
        InspectChild(window, "agent/aliases");
        PressDialog(window, "WindowsAgentSetup");
        CheckTechnical(DialogChild(window), "AgentCommand");
        InspectChild(window, "agent/setup");
        window.Close();
        await preferences;
        var forward = AgentWindows.Forward(main, fixture.Api, target.Id,
            current: new ForwardChoice(AgentMode.Selected, [key.Id]));
        await AwaitDialogState(() => main.OwnedWindows.Any());
        InspectChild(main, "agent/forward");
        Assert.Null(await forward);

        foreach (var retry in new[] { false, true })
        {
            using var pair = new PipePair();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ready = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
            var response = BrokerConfirmation.Respond(pair.B, w => { w.Show(); ready.SetResult(w); }, deadline.Token);
            var result = BrokerConfirmation.Request(pair.A, "Example account\nPersonal profile", retry, deadline.Token);
            var broker = await ready.Task.WaitAsync(deadline.Token);
            Observe(retry ? "broker/retry" : "broker/request", broker);
            PressDialog(broker, "Cancel");
            Assert.Equal(0, await response);
            Assert.False(await result);
        }
    }

    private async Task LogScreens(WindowTests.Desktop desktop)
    {
        var close = TranscriptWindow.OpenAsync(desktop.Main, desktop.Folder, () => throw new InvalidOperationException());
        var logs = DialogChild(desktop.Main);
        bool Ready() => DialogControl<Button>(logs, "Transcripts.Apply").IsEffectivelyEnabled;
        try
        {
            await AwaitDialogState(Ready);
            Observe("logs/empty", logs);
            DialogControl<CheckBox>(logs, "Transcripts.Enabled").IsChecked = true;
            PressDialog(logs, "Transcripts.Apply");
            await AwaitDialogState(Ready);
            using (var writer = TranscriptWriter.Open(desktop.Folder, "build.example.test", "sam")!)
                writer.Append("Example transcript\n"u8);
            PressDialog(logs, "Transcripts.Search");
            await AwaitDialogState(Ready);
            Observe("logs/populated", logs);
            CheckTechnical(logs, "Transcripts.Output");
            PressDialog(logs, "Transcripts.Delete");
            logs.Width = logs.MinWidth;
            logs.Height = logs.MinHeight;
            Observe("logs/confirm", logs);
        }
        finally
        {
            logs.Close();
            await close;
        }
    }

    private const string SamplePin = "448917";
    private static readonly Lazy<LockCode> DemoCode = new(() => LockCode.Create(SamplePin));

    private async Task LockScreen(WindowTests.Desktop desktop)
    {
        Window? gate = null;
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => gate = window);
        desktop.Store.Set("pin", DemoCode.Value);
        var unlock = desktop.App.Unlock([desktop.Main]);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(gate);
        Observe("settings/unlock", gate);
        DialogControl<TextBox>(gate, "UnlockPin").Text = SamplePin;
        PressDialog(gate, "Unlock");
        await unlock.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        desktop.Store.Remove("pin");
    }
}
