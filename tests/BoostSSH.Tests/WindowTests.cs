using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Terminal;
using System.Threading.Channels;
using System.Text.Json;

namespace BoostSSH.Tests;

/// <summary>These windows talk only to an in-process pipe and a temporary profile.</summary>
public sealed class WindowTests
{
    internal sealed class Desktop : IDisposable
    {
        private readonly ProfileFixture profile = new();
        private readonly PipePair pair = new();
        private readonly Channel<Packet> sent = Channel.CreateUnbounded<Packet>();
        private readonly List<Session> sessions = [];
        internal readonly App App = (App)Application.Current!;
        internal Launcher Main => App.Launcher!;
        internal Account Account => App.Account;
        internal Profiles Store => profile.Store;
        internal string Folder => profile.Folder;

        internal IReadOnlyList<SyncedConnection>? Available;
        private readonly Dictionary<Guid, LoginRequest> issued = [];

        internal Desktop()
        {
            App.InitializeProfile(profile.Store, request =>
            {
                issued.Add(request.Session, request);
                return request.Session.ToString("N");
            });
            App.Hub = pair.A;
            _ = Task.Run(Receive);
            App.ShowLauncher();
            Pump();
        }

        private async Task Receive()
        {
            try
            {
                while (sent.Writer.TryWrite(await pair.B.Read().ConfigureAwait(false))) { }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { }
            finally { sent.Writer.TryComplete(); }
        }

        internal Session Add(string name = "workspace", SessionWindow? target = null, bool focus = true,
                             bool hidden = false, SessionAddress? address = null)
        {
            var window = target ?? App.GetWindow(new Placement(Guid.NewGuid(), Hidden: hidden));
            var session = new Session(App, Guid.NewGuid(), name, address);
            sessions.Add(session);
            window.Add(session, focus);
            Main.Refresh();
            Pump();
            return session;
        }

        internal async Task<Packet> Read(Op kind)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while (true)
            {
                var packet = await sent.Reader.ReadAsync(timeout.Token);
                if (packet.Kind != kind) continue;
                if (kind != Op.Open) return packet;
                // Simulate redemption for headless layout tests. BrokerWindowTests
                // covers the real ticket exchange on a second authenticated link.
                Assert.Null(packet.Start);
                Assert.Equal(packet.Id.ToString("N"), packet.Text);
                var request = issued[packet.Id];
                issued.Remove(packet.Id);
                var p = request.Target;
                StartSpec Spec(SyncedConnection hop) => new(hop.Host, hop.Port, hop.Username, hop.Protocol, PqOnly: App.Options.PqOnly);
                return packet with { Text = p.DisplayName(), Start = Spec(p) with
                {
                    Startup = request.Startup, Forwards = request.Forwards, MoshCommand = p.MoshCommand,
                    JumpHosts = App.Route(p, Available ?? Account.State.Connections).Select(Spec).ToArray()
                }, Address = Guid.TryParse(p.Id, out var id) ? new("", "", id) : null };
            }
        }

        internal Session Attach(Guid id, Placement? place = null)
        {
            App.Dispatch(new(Op.Attached, id, Place: place));
            Pump();
            var attached = App.Windows.Values.SelectMany(w => w.LiveSessions).Single(s => s.Id == id);
            sessions.Add(attached);
            return attached;
        }

        public void Dispose()
        {
            foreach (var s in sessions)
                if (App.Windows.ContainsKey(s.Window.Group)) s.Window.Remove(s);
            App.Launcher?.Close();
            Pump();
            Account.Dispose();
            pair.Dispose();
            profile.Dispose();
        }
    }

    private static string Id() => Guid.NewGuid().ToString();

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static T Find<T>(Window dialog, string id) where T : Control =>
        dialog.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == id);

    private static Window Child(Window owner)
    {
        Pump();
        return Assert.Single(owner.OwnedWindows);
    }

    private static ListBoxItem[] ProfilesIn(ListBox list) =>
        list.Items.OfType<ListBoxItem>().Where(item => item.Tag is SyncedConnection).ToArray();

    private static void ClickSaved(Window main)
    {
        Pump();
        var row = Assert.IsType<ListBoxItem>(Find<ListBox>(main, "Connections").SelectedItem);
        Click(main, "Connect-" + Assert.IsType<SyncedConnection>(row.Tag).Id);
    }

    private static void Click(Window window, string name)
    {
        if (window is SessionWindow terminal && name is "CloseTab" or "Detach")
        {
            TerminalMenu.Invoke(terminal, name);
            return;
        }
        Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static void Fill(Window dialog, string id, string? value)
    {
        Find<TextBox>(dialog, id).Text = value;
        Pump();
    }

    private static void Select(Window dialog, string id, int index)
    {
        Find<ComboBox>(dialog, id).SelectedIndex = index;
        Pump();
    }

    private static void Keypress(Window window, Key key, RawInputModifiers mods = RawInputModifiers.None)
    {
        window.KeyPress(key, mods, PhysicalKey.None, null);
        if (window.IsVisible) window.KeyRelease(key, mods, PhysicalKey.None, null);
        Pump();
    }


    [AvaloniaFact]
    public async Task QuickConnectionValidatesLocallyThenSendsOnlyAfterConfirmation()
    {
        using var d = new Desktop();
        var main = d.Main;
        var host = Find<TextBox>(main, "Host");
        Assert.True(host.IsFocused);
        Assert.False(Find<Button>(main, "SaveQuick").IsEnabled);
        Assert.DoesNotContain(main.GetVisualDescendants().OfType<Button>(), b =>
            AutomationProperties.GetAutomationId(b)?.StartsWith("Connect-") == true);
        Fill(main, "Host", "invalid host");
        Click(main, "Connect");
        var error = Find<TextBlock>(main, "QuickError");
        Assert.True(error.IsVisible);
        Assert.Contains("host:2222", error.Text);
        Assert.Equal("invalid host", host.SelectedText);
        Fill(main, "Host", "user@example.invalid:2222");
        Assert.False(error.IsVisible);
        host.Focus();
        Keypress(main, Key.Enter);
        var packet = await d.Read(Op.Open);
        Assert.Equal("example.invalid", packet.Start!.Host);
        Assert.Equal(2222, packet.Start.Port);
        Assert.Equal("user", packet.Start.User);

        Fill(main, "Host", "example.invalid");
        Click(main, "Connect");
        Click(Child(main), "Cancel");
        Click(main, "Connect");
        var prompt = Child(main);
        Assert.Equal("SSH login", prompt.Title);
        Fill(prompt, "Response", "operator");
        Click(prompt, "Continue");
        Assert.Equal("operator", (await d.Read(Op.Open)).Start!.User);

        Select(main, "Protocol", 1);
        Assert.Contains("host:port", host.PlaceholderText);
        Click(main, "Connect");
        var telnet = Child(main);
        Assert.Equal("Unencrypted Telnet", telnet.Title);
        Click(telnet, "Cancel");
        Click(main, "Connect");
        Click(Child(main), "Connect");
        var plain = (await d.Read(Op.Open)).Start!;
        Assert.Equal("telnet", plain.Protocol);
        Assert.Equal(23, plain.Port);

        Select(main, "Protocol", 2);
        Click(main, "SaveQuick");
        Assert.Contains(Launcher.ShellHint, error.Text);
        Fill(main, "Host", " ");
        Click(main, "Connect");
        Assert.Equal("bash", (await d.Read(Op.Open)).Start!.Host);
        foreach (var shell in LocalPty.Choices)
        {
            Fill(main, "Host", shell.ToUpperInvariant());
            Click(main, "Connect");
            Assert.Equal(shell, (await d.Read(Op.Open)).Start!.Host);
        }
        Select(main, "Protocol", 0);
        Assert.Contains("user@host", host.PlaceholderText);
    }

    [AvaloniaFact]
    public async Task SaveQuickEditDuplicateFindOpenAndDelete()
    {
        using var d = new Desktop();
        var main = d.Main;
        var list = Find<ListBox>(main, "Connections");
        Fill(main, "Host", "sample@example.invalid:2222");
        Click(main, "SaveQuick");
        var editor = Child(main);
        Assert.Equal("example.invalid", Find<TextBox>(editor, "ProfileHost").Text);
        Assert.Equal("2222", Find<TextBox>(editor, "Port").Text);
        Fill(editor, "ProfileName", "Development");
        Fill(editor, "Group", "Engineering");
        Click(editor, "SaveProfile");
        var saved = Assert.Single(d.Account.State.Connections);
        Assert.Equal("sample", saved.Username);
        Assert.Equal(Assert.Single(d.Account.State.Groups).Id, saved.GroupId);
        list.SelectedItem = Assert.Single(ProfilesIn(list));
        d.Main.Refresh();
        Assert.Same(Assert.Single(ProfilesIn(list)), list.SelectedItem);
        Click(main, "Edit");
        var edit = Child(main);
        Assert.Equal("Engineering", Find<TextBox>(edit, "Group").Text);
        Select(edit, "ProfileIdentity", 0);
        Fill(edit, "ProfileHost", "operator@other.invalid");
        Fill(edit, "ProfileName", "Backup");
        Click(edit, "Duplicate");
        Assert.Equal(2, d.Account.State.Connections.Count);
        Assert.Single(d.Account.State.Groups);
        Fill(main, "Search", "zzz");
        Assert.Empty(list.Items);
        Fill(main, "Search", "BACKUP");
        list.SelectedItem = Assert.Single(ProfilesIn(list));
        ClickSaved(main);
        Assert.Equal("operator", (await d.Read(Op.Open)).Start!.User);
        Assert.True(((ListBoxItem)list.SelectedItem!).Focus());
        Keypress(main, Key.Enter);
        Assert.Equal("other.invalid", (await d.Read(Op.Open)).Start!.Host);
        LauncherMenuTests.Choose(main, "More", "Delete");
        Click(Child(main), "Cancel");
        Assert.Equal(2, d.Account.State.Connections.Count);
        LauncherMenuTests.Choose(main, "More", "Delete");
        Click(Child(main), "Delete");
        Assert.Equal(saved.Id, Assert.Single(d.Account.State.Connections).Id);
        Fill(main, "Search", "");
        list.SelectedItem = Assert.Single(ProfilesIn(list));
        Click(main, "Edit");
        edit = Child(main);
        Fill(edit, "ProfileName", "Renamed");
        Click(edit, "SaveProfile");
        Assert.Equal("Renamed", Assert.Single(d.Account.State.Connections).Name);
    }

    [AvaloniaFact]
    public async Task UnrelatedCheckpointsDoNotCancelReviewedLaunchesOrDeletes()
    {
        using var d = new Desktop();
        var snippet = new SyncedSnippet(Id(), "Startup", "pwd");
        var profile = new SyncedConnection(Id(), "One", "one.invalid", Username: "sam", SnippetId: snippet.Id);
        d.Account.Edit(state => { state.Upsert(snippet); state.Upsert(profile); });
        var main = d.Main;
        var list = Find<ListBox>(main, "Connections");
        list.SelectedItem = Assert.Single(ProfilesIn(list));
        ClickSaved(main);
        var launch = Child(main);
        d.Account.Edit(state => state.Upsert(snippet with { Count = 1 }));
        Click(launch, "Run");
        Assert.Empty(main.OwnedWindows);
        Assert.Equal("pwd", (await d.Read(Op.Open)).Start!.Startup);

        list.SelectedItem = Assert.Single(ProfilesIn(list));
        LauncherMenuTests.Choose(main, "More", "Delete");
        var delete = Child(main);
        var other = new SyncedConnection(Id(), "Other", "two.invalid");
        d.Account.Edit(state => state.Upsert(other));
        Click(delete, "Delete");
        Assert.Empty(main.OwnedWindows);
        Assert.Equal(other, Assert.Single(d.Account.State.Connections));
    }

    [AvaloniaFact]
    public void LaunchAndDeleteStillRequireReviewWhenRelevantDataChanges()
    {
        using var d = new Desktop();
        var snippet = new SyncedSnippet(Id(), "Startup", "pwd");
        var profile = new SyncedConnection(Id(), "One", "one.invalid", Username: "sam", SnippetId: snippet.Id);
        d.Account.Edit(state => { state.Upsert(snippet); state.Upsert(profile); });
        var main = d.Main;
        var list = Find<ListBox>(main, "Connections");
        list.SelectedItem = Assert.Single(ProfilesIn(list));
        ClickSaved(main);
        var launch = Child(main);
        d.Account.Edit(state => state.Upsert(snippet with { Content = "ls" }));
        Click(launch, "Run");
        Child(main).Close();
        Assert.False(d.App.HasConnections);

        list.SelectedItem = Assert.Single(ProfilesIn(list));
        LauncherMenuTests.Choose(main, "More", "Delete");
        var delete = Child(main);
        d.Account.Edit(state => state.Upsert(new SyncedForward(Id(), "Site", profile.Id, "localhost", 8080, 80)));
        Click(delete, "Delete");
        Child(main).Close();
        Assert.Single(d.Account.State.Connections);
        Assert.Single(d.Account.State.Forwards);
    }

    [AvaloniaFact]
    public void TestSnippetDoesNotLaunchAgainstAnOutdatedTarget()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "One", "before.invalid", Username: "sam");
        d.Account.Edit(state => state.Upsert(profile));
        LauncherMenuTests.Choose(d.Main, "Manage", "Snippets");
        var edit = Child(d.Main);
        Select(edit, "TestTarget", 1);
        Fill(edit, "Commands", "pwd");
        Click(edit, "TestSnippet");
        var confirm = Child(edit);
        d.Account.Edit(state => state.Upsert(Assert.Single(state.Connections) with { Host = "after.invalid" }));
        Click(confirm, "Run");
        Assert.False(d.App.HasConnections);
        Child(edit).Close();
    }

    [AvaloniaFact]
    public async Task SavedConnectionSearchSupportsKeyboardSelectionAndOnlyOpensUniqueMatches()
    {
        using var d = new Desktop();
        var main = d.Main;
        var search = Find<TextBox>(main, "Search");
        var list = Find<ListBox>(main, "Connections");
        var alpha = new SyncedConnection(Id(), "Alpha", "alpha.invalid", Username: "guest");
        var beta = new SyncedConnection(Id(), "Beta", "beta.invalid", Username: "guest");
        d.Account.Edit(state => { state.Upsert(beta); state.Upsert(alpha); });
        Assert.True(search.Focus());
        Fill(main, "Search", "missing");
        Keypress(main, Key.Down);
        Assert.True(search.IsFocused);
        Fill(main, "Search", ".invalid");
        list.SelectedIndex = 1;
        Keypress(main, Key.Enter);
        Assert.True(search.IsFocused);
        Assert.Equal(1, list.SelectedIndex);
        Keypress(main, Key.Down);
        Assert.Equal(0, list.SelectedIndex);
        Assert.True(((ListBoxItem)list.SelectedItem!).IsFocused);
        Keypress(main, Key.Enter);
        Assert.Equal(alpha.Host, (await d.Read(Op.Open)).Start!.Host);
        Assert.True(search.Focus());
        Fill(main, "Search", "beta");
        Keypress(main, Key.Left);
        Keypress(main, Key.Enter, RawInputModifiers.Shift);
        Assert.Null(list.SelectedItem);
        Keypress(main, Key.Enter);
        Assert.Equal(beta.Host, (await d.Read(Op.Open)).Start!.Host);
        Assert.True(Find<Button>(main, "Edit").IsEnabled);
    }

    [AvaloniaFact]
    public void ProfileValidationAndCreationSurviveAnUnrelatedChange()
    {
        using var d = new Desktop();
        Click(d.Main, "NewProfile");
        var edit = Child(d.Main);
        Click(edit, "SaveProfile");
        Click(Child(edit), "OK");
        Assert.Empty(d.Account.State.Connections);
        Fill(edit, "ProfileHost", "example.invalid");
        Fill(edit, "Port", "invalid");
        Click(edit, "SaveProfile");
        Click(Child(edit), "OK");
        Select(edit, "ProfileProtocol", 1);
        Assert.Equal("23", Find<TextBox>(edit, "Port").Text);
        Select(edit, "ProfileProtocol", 2);
        Assert.False(Find<TextBox>(edit, "Port").IsEffectivelyVisible);
        Assert.False(Find<TextBox>(edit, "Username").IsEffectivelyVisible);
        Click(edit, "SaveProfile");
        Click(Child(edit), "OK");
        Fill(edit, "ProfileName", "Console");
        Fill(edit, "ProfileHost", "BASH");
        Click(edit, "SaveProfile");
        var local = Assert.Single(d.Account.State.Connections);
        Assert.Equal("local", local.Protocol);
        Assert.Equal("bash", local.Host);
        Click(d.Main, "NewProfile");
        edit = Child(d.Main);
        Fill(edit, "ProfileHost", "new.invalid");
        d.Account.Edit(state => state.Upsert(new SyncedGroup(Id(), "New group")));
        Click(edit, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Equal("New group", Assert.Single(d.Account.State.Groups).Name);
        Assert.Contains(local, d.Account.State.Connections);
        Assert.Contains(d.Account.State.Connections, c => c.Host == "new.invalid");
    }

    [AvaloniaFact]
    public async Task IdentitiesSnippetsAndJumpRoutesAreLinkedToSavedConnections()
    {
        using var d = new Desktop();
        var main = d.Main;
        LauncherMenuTests.Choose(main, "Manage", "Identities");
        var edit = Child(main);
        Click(edit, "SaveIdentity");
        Click(Child(edit), "OK");
        Fill(edit, "IdentityName", "Developer");
        Fill(edit, "User", "developer");
        Fill(edit, "Password", "synthetic");
        Assert.NotEqual('\0', Find<TextBox>(edit, "Password").PasswordChar);
        Click(edit, "SaveIdentity");
        var identity = Assert.Single(d.Account.State.Identities);
        LauncherMenuTests.Choose(main, "Manage", "Identities");
        edit = Child(main);
        Select(edit, "Identity", 1);
        Assert.Equal("Developer", Find<TextBox>(edit, "IdentityName").Text);
        Fill(edit, "Passphrase", "test");
        Click(edit, "ClearKey");
        Assert.Empty(Find<TextBox>(edit, "Passphrase").Text!);
        Select(edit, "Identity", 0);
        Select(edit, "Identity", 1);
        Fill(edit, "IdentityName", "Copy");
        Click(edit, "CopyIdentity");
        Assert.Equal(2, d.Account.State.Identities.Count);

        LauncherMenuTests.Choose(main, "Manage", "Snippets");
        edit = Child(main);
        Assert.False(Find<Button>(edit, "TestSnippet").IsEnabled);
        Click(edit, "SaveSnippet");
        Click(Child(edit), "OK");
        Fill(edit, "SnippetName", "Overview");
        Fill(edit, "Commands", "status");
        Click(edit, "SaveSnippet");
        var snippet = Assert.Single(d.Account.State.Snippets);
        var hop = new SyncedConnection(Id(), "Gateway", "gateway.invalid", Username: "guest", IdentityId: identity.Id);
        d.Account.Edit(state => state.Upsert(hop));
        Click(main, "NewProfile");
        edit = Child(main);
        Fill(edit, "ProfileName", "Destination");
        Fill(edit, "ProfileHost", "target.invalid");
        int identityIndex = d.Account.State.Identities.ToList().FindIndex(item => item.Id == identity.Id) + 1;
        Select(edit, "ProfileIdentity", identityIndex);
        Assert.False(Find<TextBox>(edit, "Username").IsEffectivelyVisible);
        Select(edit, "ProfileIdentity", 0);
        Assert.True(Find<TextBox>(edit, "Username").IsEffectivelyVisible);
        Select(edit, "ProfileIdentity", identityIndex);
        Select(edit, "ProfileSnippet", 1);
        Select(edit, "Jump", 1);
        Fill(edit, "ProfileHost", "wrong@target.invalid");
        Click(edit, "SaveProfile");
        Click(Child(edit), "OK");
        Fill(edit, "ProfileHost", "target.invalid");
        Click(edit, "SaveProfile");
        var target = d.Account.State.Connections.Single(c => c.Name == "Destination");
        Assert.Equal("developer", target.Username);
        Assert.Equal(hop.Id, target.ViaId);
        Assert.Equal(identity.Id, target.IdentityId);
        Assert.Equal(snippet.Id, target.SnippetId);
        Find<ListBox>(main, "Connections").SelectedIndex = 0;
        ClickSaved(main);
        Click(Child(main), "Cancel");
        ClickSaved(main);
        Click(Child(main), "Run");
        var spec = (await d.Read(Op.Open)).Start!;
        Assert.Equal("status", spec.Startup);
        Assert.Equal(hop.Host, Assert.Single(spec.JumpHosts!).Host);

        LauncherMenuTests.Choose(main, "Manage", "Snippets");
        edit = Child(main);
        Select(edit, "Snippet", 1);
        Assert.Equal("status", Find<TextBox>(edit, "Commands").Text);
        Select(edit, "TestTarget", 1);
        Fill(edit, "Commands", "draft");
        Click(edit, "TestSnippet");
        Click(Child(edit), "Cancel");
        Click(edit, "TestSnippet");
        Click(Child(edit), "Run");
        Assert.Equal("draft", (await d.Read(Op.Open)).Start!.Startup);
        Assert.Equal("status", Assert.Single(d.Account.State.Snippets).Content);
        Select(edit, "Snippet", 0);
        Select(edit, "Snippet", 1);
        Fill(edit, "Commands", "saved");
        Click(edit, "SaveSnippet");
        Assert.Equal("saved", Assert.Single(d.Account.State.Snippets).Content);
    }

    [AvaloniaFact]
    public void EditorsRefuseToOverwriteAConcurrentStateChange()
    {
        using var d = new Desktop();
        var snippet = new SyncedSnippet(Id(), "Status", "uptime");
        var identity = new SyncedIdentity(Id(), "Developer", "sam", "");
        d.Account.Edit(state => { state.Upsert(snippet); state.Upsert(identity); });
        foreach (var (button, item) in new[] { ("Snippets", "Snippet"), ("Identities", "Identity") })
        {
            LauncherMenuTests.Choose(d.Main, "Manage", button);
            var dialog = Child(d.Main);
            Select(dialog, item, 1);
            Fill(dialog, item == "Snippet" ? "Commands" : "IdentityName", "Draft");
            d.Account.Edit(state =>
            {
                if (item == "Snippet") state.Upsert(snippet with { Content = "hostname" });
                else state.Upsert(identity with { Username = "alex" });
            });
            Click(dialog, "Save" + item);
            var warning = Child(dialog);
            Assert.Contains(warning.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains(item + " changed", StringComparison.OrdinalIgnoreCase) == true);
            Click(warning, "OK");
            Click(dialog, "Cancel");
        }
        Assert.Equal(identity with { Username = "alex" }, Assert.Single(d.Account.State.Identities));
        Assert.Equal(snippet with { Content = "hostname" }, Assert.Single(d.Account.State.Snippets));
    }

    [AvaloniaFact]
    public async Task SyncedConnectionWithoutNicknameShowsHostAndFlagWithoutRenaming()
    {
        using var d = new Desktop();
        var group = new SyncedGroup(Id(), "Filtering");
        var p = new SyncedConnection(Id(), "  ", "edge.example.test", Username: "user", GroupId: group.Id);
        Assert.Equal(p.Host, (p with { Name = "" }).DisplayName());
        d.Account.Edit(s =>
        {
            s.Upsert(group);
            s.Upsert(p);
            new ConnectionIcon("network", "🇺🇸").Save(s, p.Id);
        });
        var before = d.Account.State;
        var list = Find<ListBox>(d.Main, "Connections");
        list.SelectedItem = Assert.Single(ProfilesIn(list));
        Pump();
        var row = Assert.IsType<ListBoxItem>(list.SelectedItem);
        Assert.StartsWith("Filtering / edge.example.test,", AutomationProperties.GetName(row));
        var badge = Assert.Single(row.GetVisualDescendants().OfType<EmojiBadge>(), b => b.Text == "🇺🇸");
        Assert.Equal("🇺🇸", AutomationProperties.GetName(badge));
        ClickSaved(d.Main);
        var open = await d.Read(Op.Open);
        Assert.Equal(p.Host, open.Text);
        Assert.Same(before, d.Account.State);
        Assert.Equal(Guid.Parse(p.Id), Supervisor.SessionHeader(open).Address!.ProfileId);
    }

    [AvaloniaFact]
    public async Task MostUsedSortIsLocalSearchableAndCountsSavedOpensOnly()
    {
        using var d = new Desktop();
        var a = new SyncedConnection(Id(), "Alpha", "a.example.test", Username: "user");
        var z = new SyncedConnection(Id(), "Zulu", "z.example.test", Username: "user");
        d.Account.Edit(s => { s.Upsert(a); s.Upsert(z); });
        var main = d.Main;
        var rows = Find<ListBox>(main, "Connections");
        string First() => ((SyncedConnection)((ListBoxItem)rows.Items[0]!).Tag!).Id;
        Assert.Equal(a.Id, First());
        rows.SelectedIndex = 1;
        ClickSaved(main);
        var saved = await d.Read(Op.Open);
        Assert.Equal(Guid.Parse(z.Id), saved.Address!.ProfileId);
        Assert.Equal(z.Id, Assert.Single(d.Store.Get<Dictionary<string, int>>("localOpenCounts")!).Key);
        Find<ComboBox>(main, "Sort").SelectedIndex = 1;
        Pump();
        Assert.Equal(z.Id, First());
        Assert.Equal("frequent", d.Store.Get<string>("savedSort"));
        Fill(main, "Search", "Alpha");
        Assert.Equal(a.Id, First());
        Click(main, "ClearSearch");
        Assert.Equal(z.Id, First());
        Fill(main, "Search", "Alpha");
        Find<TextBox>(main, "Search").Focus();
        main.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        Pump();
        Assert.Equal(2, rows.ItemCount);
        Fill(main, "Host", "user@a.example.test");
        Click(main, "Connect");
        await d.Read(Op.Open);
        Assert.Single(d.Store.Get<Dictionary<string, int>>("localOpenCounts")!);
        Find<ComboBox>(main, "Sort").SelectedIndex = 0;
        Assert.Equal(a.Id, First());
    }

    [AvaloniaFact]
    public async Task SettingsSaveCancelAndThemeChangesAffectLaterSessions()
    {
        using var d = new Desktop();
        var main = d.Main;
        var defaults = d.App.Options;
        main.WindowState = WindowState.Minimized;
        d.App.ShowLauncher();
        Assert.Equal(WindowState.Normal, main.WindowState);
        Click(main, "Settings");
        var settings = Child(main);
        var tabs = Find<TabControl>(settings, "SettingsTabs");
        Assert.Equal(0, tabs.SelectedIndex);
        tabs.SelectedItem = Find<TabItem>(settings, "SettingsSync");
        Pump();
        Assert.False(Find<Button>(settings, "SignOut").IsEnabled);
        tabs.SelectedItem = Find<TabItem>(settings, "SettingsGeneral");
        Pump();
        Assert.DoesNotContain(settings.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetAutomationId(b) == "Logs");
        Assert.Equal(OperatingSystem.IsWindows(), settings.GetVisualDescendants().OfType<Button>()
            .Any(b => AutomationProperties.GetAutomationId(b) == "InstallPowerToys"));
        tabs.SelectedItem = Find<TabItem>(settings, "SettingsSecurity");
        Pump();
        Assert.True(Find<Button>(settings, "Security").IsEnabled);
        tabs.SelectedItem = Find<TabItem>(settings, "SettingsGeneral");
        Pump();
        Find<CheckBox>(settings, "Tabs").IsChecked = true;
        Click(settings, "Cancel");
        Assert.Equal(defaults, d.App.Options);
        Click(main, "Settings");
        settings = Child(main);
        Find<CheckBox>(settings, "Tabs").IsChecked = true;
        Find<CheckBox>(settings, "Dark").IsChecked = true;
        Find<TabControl>(settings, "SettingsTabs").SelectedItem = Find<TabItem>(settings, "SettingsSecurity");
        Pump();
        Find<CheckBox>(settings, "PQ").IsChecked = true;
        Find<TabControl>(settings, "SettingsTabs").SelectedItem = Find<TabItem>(settings, "SettingsGeneral");
        Pump();
        Find<CheckBox>(settings, "AskBeforeClosing").IsChecked = false;
        Find<TabControl>(settings, "SettingsTabs").SelectedItem = Find<TabItem>(settings, "SettingsTerminal");
        Pump();
        Find<NumericUpDown>(settings, "TerminalFontSize").Value = 20;
        Click(settings, "SaveSettings");
        Assert.Equal(new Preferences(true, false, true, 20, true), d.Store.Get<Preferences>("options"));
        Assert.Equal("true", d.Account.State.GetPreference("theme:dark"));
        var first = d.Add();
        Assert.Equal(20, first.View.FontSize);
        Fill(main, "Host", "tester@host.invalid");
        Click(main, "Connect");
        var open = await d.Read(Op.Open);
        Assert.True(open.Start!.PqOnly);
        Assert.Equal(first.Window.Group, open.Place!.Group);
        d.App.Configure(defaults);
        Assert.Equal("false", d.Account.State.GetPreference("theme:dark"));
    }


    [AvaloniaFact]
    public async Task SessionInputFramesLayoutAndRepliesAreRoutedById()
    {
        using var d = new Desktop();
        d.App.Dispatch(new(Op.Launch));
        d.App.Dispatch(new(Op.Ready, Guid.NewGuid()));
        d.App.Dispatch(new(Op.Fail));
        Click(Child(d.Main), "OK");
        Guid id = Guid.NewGuid();
        var session = d.Attach(id);
        var window = session.Window;
        Assert.Contains("Connecting", window.Title);
        var layout = await d.Read(Op.Layout);
        Assert.True(layout.Place!.Active);
        Assert.False(layout.Place.Hidden);
        Assert.Equal(window.Group, layout.Place.Group);
        session.View.Focus();
        d.App.Configure(d.App.Options with { Font = 17 });
        Assert.Equal(17, session.View.FontSize);
        d.App.Dispatch(new(Op.Ready, id));
        Assert.DoesNotContain("Connecting", window.Title!);
        using var terminal = new TerminalEngine(20, 2);
        terminal.Feed("one\r\ntwo\r\nthree"u8);
        d.App.Dispatch(new(Op.Frame, id, Data: JsonSerializer.SerializeToUtf8Bytes(terminal.Snapshot())));
        Assert.Equal(id, (await d.Read(Op.Drawn)).Id);
        Assert.Equal("two\nthree", session.View.Snapshot!.VisibleText());
        Pump();
        var point = session.View.TranslatePoint(new Point(10, 10), window)!.Value;
        window.MouseWheel(point, new(0, 1));
        Assert.Equal(1, (await d.Read(Op.Scroll)).A);
        window.KeyTextInput(new string('a', 33000));
        Assert.Equal(32768, (await d.Read(Op.Input)).Data!.Length);
        Assert.Equal(232, (await d.Read(Op.Input)).Data!.Length);
        var request = session.Call(new(Op.Files));
        var outgoing = await d.Read(Op.Files);
        Assert.Equal(session.Id, outgoing.Id);
        d.App.Dispatch(new(Op.Result, id, "done", Request: outgoing.Request));
        Assert.Equal("done", (await request).Text);
        d.App.Dispatch(new(Op.Result, id, "background"));
        Assert.Equal("background", session.Message);
        d.App.Dispatch(new(Op.Result, id));
        var failed = session.Call(new(Op.Download));
        var transfer = await d.Read(Op.Download);
        session.Complete(new(Op.Result, id, "error", A: -1, Request: transfer.Request));
        await Assert.ThrowsAsync<IOException>(() => failed);
        var pending = session.Call(new(Op.Upload));
        d.App.Dispatch(new(Op.Fail, id, "failed"));
        d.App.Dispatch(new(Op.Ended, id));
        await Assert.ThrowsAsync<IOException>(() => pending);
        await Assert.ThrowsAsync<IOException>(() => session.Call(new(Op.Files)));
        Assert.False(session.Alive);
        Assert.StartsWith("Failed", session.Message);
        Click(window, "CloseTab");
        Assert.Empty(d.App.Windows);
    }

    [AvaloniaFact]
    public async Task TerminalTabsCanDetachMoveReturnAndCloseWithKeyboard()
    {
        using var d = new Desktop();
        var a = d.Add("First");
        var first = a.Window;
        Assert.Same(first, d.App.GetWindow(new(first.Group)));
        Assert.False(TerminalMenu.Item(first, "MoveTab").IsEnabled);
        var b = d.Add("Second", first, false);
        Assert.Equal("First", first.Caption);
        Assert.DoesNotContain(d.Main.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetAutomationId(b) == "Sessions");
        var firstTab = Find<Button>(first, "Tab-" + a.Id);
        var secondTab = Find<Button>(first, "Tab-" + b.Id);
        Click(first, "Tab-" + b.Id);
        Assert.Same(firstTab, Find<Button>(first, "Tab-" + a.Id));
        Assert.Same(secondTab, Find<Button>(first, "Tab-" + b.Id));
        Assert.DoesNotContain("accent", firstTab.Classes);
        Assert.Contains("accent", secondTab.Classes);
        Assert.Equal("Second", first.Caption);
        const RawInputModifiers ctrlShift = RawInputModifiers.Control | RawInputModifiers.Shift;
        Keypress(first, Key.N, ctrlShift);
        Assert.True(d.Main.IsVisible);
        first.Resume(b);
        Pump();
        Keypress(first, Key.X, ctrlShift);
        Keypress(first, Key.D, ctrlShift);
        Assert.NotSame(a.Window, b.Window);
        Assert.Equal(2, d.App.Windows.Count);
        d.App.Move(b, first.Group);
        d.App.Move(b, first.Group);
        Assert.Single(d.App.Windows);
        Click(first, "Detach");
        Assert.NotSame(first, b.Window);
        d.App.Move(a, b.Window.Group);
        var owner = b.Window;
        Assert.Single(d.App.Windows);
        owner.Resume(a);
        Pump();
        Assert.True(owner.IsVisible);
        Click(d.Main, "Exit");
        Click(Child(d.Main), "Cancel");
        owner.Resume(b);
        Pump();
        Keypress(owner, Key.W, ctrlShift);
        Click(Child(owner), "Cancel");
        Assert.False(b.Closing);
        Click(owner, "CloseTab");
        var prompt = Child(owner);
        Assert.DoesNotContain(prompt.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Run in background"));
        Assert.Same(a.Window, b.Window);
        Click(Child(b.Window), "Disconnect");
        Assert.True(b.Closing);
        Assert.Equal(b.Id, (await d.Read(Op.Close)).Id);
        await Assert.ThrowsAsync<IOException>(() => b.Call(new(Op.Files)));
        d.App.Handle(b, new(Op.Ended, b.Id));
        d.App.Configure(d.App.Options with { Ask = false });
        Click(a.Window, "CloseTab");
        Assert.Equal(a.Id, (await d.Read(Op.Close)).Id);
        Assert.True(a.Closing);
        d.App.Handle(a, new(Op.Ended, a.Id));
        Assert.Empty(d.App.Windows);
    }

    [AvaloniaFact]
    public void DraggingTabsDistinguishesClickInWindowAndTearOff()
    {
        using var d = new Desktop();
        var a = d.Add("First");
        var source = a.Window;
        var b = d.Add("Second", source);
        void Drag(Session item, Point? target, MouseButton button = MouseButton.Left)
        {
            var tab = Find<Button>(source, "Tab-" + item.Id);
            var origin = tab.TranslatePoint(new Rect(tab.Bounds.Size).Center, source)!.Value;
            source.MouseDown(origin, button);
            source.MouseMove(target ?? origin, button == MouseButton.Left
                ? RawInputModifiers.LeftMouseButton : RawInputModifiers.RightMouseButton);
            source.MouseUp(target ?? origin, button);
            Pump();
        }
        Drag(a, null, MouseButton.Right);
        Drag(a, null);
        Assert.Equal("First", source.Caption);
        Drag(b, new(200, 200));
        Assert.Same(source, b.Window);
        Drag(b, new(source.Bounds.Width + 20, 80));
        Assert.NotSame(source, b.Window);
        var c = d.Add("Third", source);
        b.Window.Position = source.Position;
        source.Activate();
        Pump();
        Drag(c, new(200, 200));
        Assert.Same(source, c.Window);
        b.Window.Position = new PixelPoint(source.Position.X + 900, source.Position.Y);
        var destination = source.PointToClient(b.Window.PointToScreen(new Point(40, 40)));
        Drag(c, destination);
        Assert.Same(b.Window, c.Window);
        Assert.Equal("Third", b.Window.Caption);
        var next = d.Add("Fourth", source);
        b.Window.WindowState = WindowState.Minimized;
        Drag(next, destination);
        Assert.NotSame(source, next.Window);
        Assert.NotSame(b.Window, next.Window);
        b.Window.WindowState = WindowState.Normal;
        next.Window.Position = new PixelPoint(b.Window.Position.X, b.Window.Position.Y + 130);
        var last = d.Add("Fifth", source);
        Drag(last, source.PointToClient(next.Window.PointToScreen(new Point(20, 12))));
        Assert.Same(next.Window, last.Window);
    }

    [AvaloniaFact]
    public void RecoveryRestoresPreviouslyHiddenSessionsAsNormalWindows()
    {
        using var d = new Desktop();
        d.Main.Close();
        Assert.Null(d.App.Launcher);
        var first = d.Attach(Guid.NewGuid(), new Placement(Guid.NewGuid(), Hidden: true));
        var second = d.Attach(Guid.NewGuid(), new Placement(Guid.NewGuid(), Hidden: true));
        d.App.Dispatch(new(Op.Launch));
        Pump();
        Assert.True(d.Main.IsVisible);
        Assert.True(first.Window.IsVisible && second.Window.IsVisible);
        Assert.False(first.LastPlacement!.Hidden);
        Assert.False(second.LastPlacement!.Hidden);
        d.App.Dispatch(new(Op.Ended, first.Id));
        d.App.Dispatch(new(Op.Ended, second.Id));
    }

    [AvaloniaFact]
    public void CancellingACloseLeavesTheTerminalVisibleUntilDisconnect()
    {
        using var d = new Desktop();
        var s = d.Attach(Guid.NewGuid(), new Placement(Guid.NewGuid(), Hidden: true, Width: 740, Height: 385));
        var w = s.Window;
        Assert.True(w.IsVisible);
        d.Main.Close();
        Assert.Null(d.App.Launcher);
        w.Close();
        Pump();
        Click(Child(w), "Cancel");
        Assert.True(w.IsVisible);
        Assert.False(s.Closing);
        d.App.Dispatch(new(Op.Ended, s.Id));
        Assert.True(w.IsVisible);
        Assert.Equal("Disconnected", s.Message);
        Click(w, "CloseTab");
        Assert.Empty(d.App.Windows);
    }

    [AvaloniaFact]
    public async Task TrustChoiceIsBoundToThePresentedHostAndRequest()
    {
        using var d = new Desktop();
        var session = d.Add();
        var window = session.Window;
        Packet Ask(string key, string host = "example.invalid") => new(
            Op.AskHost, session.Id, host, JsonSerializer.SerializeToUtf8Bytes(new[] { "ssh-ed25519", key, "fixture" }),
            2222, Request: Guid.NewGuid());
        var first = Ask("YQ==");
        d.App.Handle(session, first);
        var prompt = Child(window);
        Assert.True(Find<Button>(prompt, "Cancel").IsFocused);
        Assert.Equal("example.invalid", Find<TextBlock>(prompt, "TrustHost").Text);
        Assert.Equal("2222", Find<TextBlock>(prompt, "TrustPort").Text);
        Assert.Equal("ssh-ed25519", Find<TextBlock>(prompt, "TrustAlgorithm").Text);
        Assert.True(Find<TextBox>(prompt, "Fingerprint").IsReadOnly);
        Assert.Equal("fixture", Find<TextBox>(prompt, "Fingerprint").Text);
        Click(prompt, "Cancel");
        var denied = await d.Read(Op.Answer);
        Assert.Equal(first.Request, denied.Request);
        Assert.Null(denied.Text);
        d.App.Handle(session, Ask("YQ=="));
        Click(Child(window), "Once");
        Assert.Equal("once", (await d.Read(Op.Answer)).Text);
        Assert.Empty(d.Account.State.Hosts);
        d.App.Handle(session, Ask("YQ=="));
        Click(Child(window), "Save");
        Assert.Equal("save", (await d.Read(Op.Answer)).Text);
        Assert.Equal("example.invalid:2222", Assert.Single(d.Account.State.Hosts).Hostname);
        d.App.Handle(session, Ask("YQ==", "EXAMPLE.INVALID"));
        Assert.Equal("once", (await d.Read(Op.Answer)).Text);
        d.App.Handle(session, Ask("Yg=="));
        var blocked = Child(window);
        Assert.True(Find<Button>(blocked, "OK").IsFocused);
        Assert.DoesNotContain(blocked.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetAutomationId(button) is "Save" or "Once");
        Click(blocked, "OK");
        Assert.Null((await d.Read(Op.Answer)).Text);
        Assert.Equal("YQ==", Assert.Single(d.Account.State.Hosts).Key);
        d.App.Handle(session, Ask("Yw==", "new.invalid"));
        d.Account.Edit(s => s.Upsert(new SyncedHost(Id(), "new.invalid:2222", "ssh-ed25519", "new", "Yg==")));
        Click(Child(window), "Save");
        Click(Child(window), "OK");
        Assert.Null((await d.Read(Op.Answer)).Text);
    }

    [AvaloniaFact]
    public async Task WindowNeverAutomaticallySuppliesSavedLoginReplies()
    {
        using var d = new Desktop();
        var identity = new SyncedIdentity(Id(), "test", "operator", "synthetic", "placeholder", "phrase");
        var connection = new SyncedConnection(Id(), "target", "example.invalid", IdentityId: identity.Id, Username: identity.Username);
        d.Account.Edit(s => { s.Upsert(identity); s.Upsert(connection); });
        d.App.Open(connection, null);
        var sent = await d.Read(Op.Open);
        var session = d.Attach(sent.Id, sent.Place);
        foreach (var kind in new[] { Op.Password, Op.Passphrase, Op.Challenge })
        {
            d.App.Dispatch(new(kind, sent.Id, A: kind == Op.Challenge ? 1 : 0));
            var prompt = Child(session.Window);
            Assert.Equal(kind == Op.Challenge, Find<TextBox>(prompt, "Response").PasswordChar == '\0');
            Fill(prompt, "Response", "response");
            Click(prompt, "Continue");
            Assert.Equal("response", (await d.Read(Op.Answer)).Text);
        }
        d.App.Dispatch(new(Op.Challenge, sent.Id, "Test challenge"));
        Click(Child(session.Window), "Cancel");
        Assert.Null((await d.Read(Op.Answer)).Text);
        d.App.Dispatch(new(Op.Ready, sent.Id));
        d.App.Dispatch(new(Op.Ended, sent.Id));
        Click(session.Window, "CloseTab");
    }

    [AvaloniaFact]
    public void SettingsAppLockCreateChangeAndRemoveWithNestedPrompts()
    {
        using var d = new Desktop();
        LauncherMenuTests.Choose(d.Main, "Manage", "Teams");
        Click(Child(d.Main), "OK");
        Click(d.Main, "Settings");
        var settings = Child(d.Main);
        Find<TabControl>(settings, "SettingsTabs").SelectedItem = Find<TabItem>(settings, "SettingsSecurity");
        Pump();
        void Enter(string pin)
        {
            var prompt = Child(settings);
            Assert.NotEqual('\0', Find<TextBox>(prompt, "Response").PasswordChar);
            Fill(prompt, "Response", pin);
            Click(prompt, "Continue");
        }
        Assert.True(d.App.ValidatePin(""));
        Click(settings, "Security");
        Click(Child(settings), "Cancel");
        Click(settings, "Security");
        Enter("123");
        Click(Child(settings), "OK");
        Click(settings, "Security");
        Enter("1234");
        Enter("4321");
        Click(Child(settings), "OK");
        Assert.Null(d.Store.Get<LockCode>("pin"));
        Click(settings, "Security");
        Enter("1234");
        Enter("1234");
        Click(Child(settings), "OK");
        Assert.True(d.App.ValidatePin("1234"));
        Click(settings, "Security");
        Click(Child(settings), "Cancel");
        Click(settings, "Security");
        Enter("2222");
        Click(Child(settings), "OK");
        Click(settings, "Security");
        Enter("1234");
        Click(Child(settings), "Cancel");
        Click(settings, "Security");
        Enter("1234");
        Click(Child(settings), "Change");
        Enter("5678");
        Enter("5678");
        Click(Child(settings), "OK");
        Assert.True(d.App.ValidatePin("5678"));
        Click(settings, "Security");
        Enter("5678");
        Click(Child(settings), "Remove");
        Assert.Null(d.Store.Get<LockCode>("pin"));
        Click(settings, "Cancel");
    }


    [AvaloniaFact]
    public async Task PrivateKeySelectionValidatesSizeAndTypeBeforeSaving()
    {
        using var d = new Desktop();
        var path = Path.Combine(d.Folder, "fixture.txt");
        await File.WriteAllTextAsync(path, "not a key", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => Editors.ReadPrivateKey(path));
        const string sample = "-----BEGIN OPENSSH PRIVATE KEY-----\nplaceholder\n-----END OPENSSH PRIVATE KEY-----";
        await File.WriteAllTextAsync(path, sample, TestContext.Current.CancellationToken);
        Assert.Equal(sample, await Editors.ReadPrivateKey(path));
        using (var file = File.OpenWrite(path)) file.SetLength(1024 * 1024 + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => Editors.ReadPrivateKey(path));
        var existing = new SyncedIdentity(Id(), "Saved", "test", PrivateKey: sample);
        d.Account.Edit(state => state.Upsert(existing));
        LauncherMenuTests.Choose(d.Main, "Manage", "Identities");
        var edit = Child(d.Main);
        Select(edit, "Identity", 1);
        Click(edit, "ClearKey");
        Click(edit, "SaveIdentity");
        Assert.Empty(Assert.Single(d.Account.State.Identities).PrivateKey);
    }

    [AvaloniaFact]
    public void MoveSubmenuMovesOnlyTheChosenTab()
    {
        using var d = new Desktop();
        var a = d.Add("First");
        var b = d.Add("Second", a.Window);
        Click(a.Window, "Tab-" + a.Id);
        var dest = d.Add("Other");
        var move = TerminalMenu.Item(a.Window, "MoveTab");
        Assert.True(move.IsEnabled);
        var chooseDest = Assert.IsType<MenuItem>(Assert.Single(move.Items));
        Assert.Equal("Other", chooseDest.Header);
        chooseDest.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Pump();
        Assert.Same(dest.Window, a.Window);
        Assert.Equal("First", dest.Window.Caption);
        Assert.NotSame(a.Window, b.Window);
    }

    [AvaloniaFact]
    public async Task PromptDismissalByEscapeOrEmptyInputNeverReturnsAnUnselectedAction()
    {
        using var d = new Desktop();
        var task = Ui.Choose(d.Main, "Confirm", "Confirm action?", "Remove", "Cancel");
        var prompt = Child(d.Main);
        Find<Button>(prompt, "Cancel").Focus();
        Keypress(prompt, Key.Escape);
        Assert.Null(await task);
        var answer = Ui.Ask(d.Main, "Question", "Value");
        prompt = Child(d.Main);
        Fill(prompt, "Response", null);
        Click(prompt, "Continue");
        Assert.Equal("", await answer);
        await Ui.Warn(new Window(), "not shown");
    }

    [AvaloniaFact]
    public async Task ReopeningAndClosingTheLauncherKeepsTheSession()
    {
        using var d = new Desktop();
        var session = d.Add("idle");
        var launcher = d.Main;
        launcher.Close();
        d.App.Dispatch(new(Op.Fail, Guid.NewGuid(), "unrelated"));
        Assert.Null(d.App.Launcher);
        session.Window.Resume();
        Pump();
        Keypress(session.Window, Key.N, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.True(d.Main.IsVisible);
        session.Window.Resume();
        using var engine = new TerminalEngine();
        engine.Feed("https://example.invalid/"u8);
        session.View.Snapshot = engine.Snapshot();
        Pump();
        var point = session.View.TranslatePoint(new Point(7, 8), session.Window)!.Value;
        session.Window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        session.Window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        Click(Child(session.Window), "Cancel");
        Click(d.Main, "Exit");
        Click(Child(d.Main), "Disconnect");
        Assert.True(session.Alive);
        var layout = await d.Read(Op.Layout);
        Assert.False(layout.Place!.Hidden);
    }

    [AvaloniaFact]
    public void ReviewHeadlessLayout()
    {
        // Optional visual review uses synthetic fixtures only. Normal test runs write no images.
        bool render = Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") == "1";
        {
            using var d = new Desktop();
            void Capture(Window w, string file)
            {
                Pump();
                Assert.True(w.IsVisible);
                Assert.True(w.Bounds.Width >= 300);
                Assert.True(w.Bounds.Height > 70);
                Assert.Contains(w.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible);
                if (!render) return;
                using var picture = w.CaptureRenderedFrame();
                Assert.NotNull(picture);
                picture.Save(Path.Combine(AppContext.BaseDirectory, file + ".png"), PngBitmapEncoderOptions.Default);
            }
            Capture(d.Main, "launcher");
            var group = new SyncedGroup(Id(), "Development");
            d.Account.Edit(state =>
            {
                state.Upsert(group);
                state.Upsert(new SyncedConnection(Id(), "Application server", "api.example.test", 22, "developer", GroupId: group.Id));
                state.Upsert(new SyncedConnection(Id(), "Build host", "builder.example.test", 2222, "engineer"));
                state.Upsert(new SyncedConnection(Id(), "Local terminal", "powershell", Protocol: "local"));
                state.Upsert(new SyncedConnection(Id(), "Legacy router", "192.0.2.5", 23, Protocol: "telnet"));
            });
            d.Main.Height = 690;
            var list = Find<ListBox>(d.Main, "Connections");
            list.SelectedItem = ProfilesIn(list).Single(p => p.Tag is SyncedConnection { Name: "Application server" });
            Capture(d.Main, "saved");
            d.App.Configure(d.App.Options with { Dark = true });
            Capture(d.Main, "saved-dark");
            d.App.Configure(d.App.Options with { Dark = false });
            foreach (var action in new[] { "Settings", "Edit", "Identities", "Snippets" })
            {
                if (action is "Identities" or "Snippets") LauncherMenuTests.Choose(d.Main, "Manage", action);
                else Click(d.Main, action);
                var dialog = Child(d.Main);
                Capture(dialog, action);
                Click(dialog, "Cancel");
            }
            Fill(d.Main, "Host", "bad host");
            Click(d.Main, "Connect");
            Capture(d.Main, "error");
            var first = d.Add("Application server", address: new("SSH", "ssh://developer@api.example.test"));
            d.Add("Build host", first.Window, false, address: new("SSH", "ssh://engineer@builder.example.test:2222"));
            using var engine = new TerminalEngine();
            engine.Feed("\e[32mdeveloper@api\e[0m:\e[34m~/src\e[0m$ ls\r\nREADME.md  app  docs  src  tests\r\n\e[32mdeveloper@api\e[0m:\e[34m~/src\e[0m$ "u8);
            first.View.Snapshot = engine.Snapshot();
            first.Status("");
            Capture(first.Window, "terminal");
            if (render)
            {
                var menu = TerminalMenu.Open(first.Window);
                using var frame = TopLevel.GetTopLevel(menu)!.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(AppContext.BaseDirectory, "terminal-menu.png"), PngBitmapEncoderOptions.Default);
                menu.Close();
                Pump();
            }
            Fill(d.Main, "Host", "");
            Capture(d.Main, "running");
            Click(first.Window, "CloseTab");
            Capture(Child(first.Window), "close");
            Click(Child(first.Window), "Cancel");
            if (render)
            {
                var rows = d.Account.State.Connections.OrderBy(c => c.Name).ToArray();
                d.Account.Edit(s =>
                {
                    s.Upsert(rows[0] with { Name = "" });
                    new ConnectionIcon("network", "🇺🇸").Save(s, rows[0].Id);
                    new ConnectionIcon("linux", "⭐").Save(s, rows[1].Id);
                    new ConnectionIcon("server", "👨🏿‍💻").Save(s, rows[2].Id);
                    new ConnectionIcon("computer", "☁️").Save(s, rows[3].Id);
                });
                Capture(d.Main, "emoji");
                LauncherMenuTests.Choose(d.Main, "More", "ConnectionIcon");
                Capture(Child(d.Main), "flag-picker");
                Click(Child(d.Main), "Cancel");
                d.App.Configure(d.App.Options with { Dark = true, CompactTabs = true });
                foreach (string symbol in new[] { "cloud", "linux", "database", "terminal", "network", "firewall", "windows" })
                {
                    var profile = Guid.NewGuid();
                    d.Account.Edit(s => new ConnectionIcon(symbol, symbol == "network" ? "🇺🇸" : "").Save(s, profile.ToString()));
                    d.Add(symbol, first.Window, false, address: new("SSH", "ssh://" + symbol + ".example.test", profile));
                }
                Capture(first.Window, "compact-tabs");
                Click(d.Main, "Settings");
                Capture(Child(d.Main), "settings-dark");
                Click(Child(d.Main), "Cancel");
                _ = Ui.ReviewHost(d.Main, "build.example.test", 22, "ssh-ed25519",
                    "SHA256:9eWPT9T3LW2K7bw4AJD6rTgBfL0y98TNRzTVDV6WBQg", false);
                Capture(Child(d.Main), "review-host");
                Click(Child(d.Main), "Cancel");
            }
        }
    }
}
