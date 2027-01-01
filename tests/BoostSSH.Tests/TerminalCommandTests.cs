using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;

namespace BoostSSH.Tests;

public sealed class TerminalCommandTests
{
    private static T Get<T>(Window w, string id) where T : Control =>
        w.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == id);

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window w, string id)
    {
        if (w is SessionWindow terminal && id is "RunSnippet" or "Paste" or "CloseTab")
        {
            TerminalMenu.Invoke(terminal, id);
            return;
        }
        var button = Get<Button>(w, id);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, id);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    [AvaloniaFact]
    public async Task SyncedBackspaceAppliesOnAttachAndUpdatesDuringTheSession()
    {
        using var d = new WindowTests.Desktop();
        d.Account.Edit(s => s.SetPreference("terminal:backspace", "8"));
        var session = d.Attach(Guid.NewGuid());
        async Task CheckByte(Session active, byte expected)
        {
            active.View.Focus();
            Pump();
            active.Window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            active.Window.KeyRelease(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            var sent = await d.Read(Op.Input);
            Assert.Equal(active.Id, sent.Id);
            Assert.Equal(new[] { expected }, sent.Data);
        }
        await CheckByte(session, 8);
        d.Account.Edit(s => s.SetPreference("terminal:backspace", "127"));
        await CheckByte(session, 127);
        d.Account.Edit(s => s.SetPreference("terminal:backspace", "8"));
        await CheckByte(session, 8);
        var recovered = d.Attach(Guid.NewGuid());
        await CheckByte(recovered, 8);
        d.Account.Edit(s => s.SetPreference("terminal:backspace", "legacy"));
        await CheckByte(recovered, 127);
    }

    [Fact]
    public void RecoveryHeaderHasOnlyDisplayFields()
    {
        var id = Guid.NewGuid();
        var layout = new Placement(Guid.NewGuid());
        var source = new StartSpec("::1", 2200, "alice", "ssh", "startup",
            JumpHosts:[new("jump", 22, "bastion-user", "ssh")]);
        var packet = Supervisor.SessionHeader(new(Op.Open, id, "Build", Start: source, Place: layout));
        Assert.Equal(new Packet(Op.Attached, id, "Build", Place: layout,
            Address:new("SSH","ssh://alice@[::1]:2200")), packet);
        Assert.Equal("Local shell",Supervisor.SessionHeader(new(Op.Open, Start:
            new("do not display",22,"","local"))).Address!.Endpoint);
        Assert.Equal("bash",Supervisor.SessionHeader(new(Op.Open, Start:
            new("bash",22,"","local"))).Address!.Endpoint);
    }

    [AvaloniaFact]
    public void LocalWindowShowsDestinationAndStatusWithoutSshControls()
    {
        using var d = new WindowTests.Desktop();
        var id = Guid.NewGuid();
        var place = new Placement(Guid.NewGuid());
        d.App.Dispatch(new(Op.Attached, id, "My terminal", Place: place, Address: new("Local", "cmd")));
        var w = d.App.Windows[place.Group];
        var session = Assert.Single(w.LiveSessions);
        Pump();
        Assert.Equal("cmd", Get<TextBlock>(w, "Destination").Text);
        Assert.EndsWith("Connecting…", Get<TextBlock>(w, "SessionStatus").Text);
        Assert.False(Get<ScrollViewer>(w, "TabStrip").IsVisible);
        var menu = TerminalMenu.Open(w);
        Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), i =>
            AutomationProperties.GetAutomationId(i) is "Files" or "Ports" or "Detach");
        menu.Close();
        d.App.Dispatch(new(Op.Ready, id));
        Assert.Equal("Local · Connected", Get<TextBlock>(w, "SessionStatus").Text);
        d.App.Dispatch(new(Op.Ended, id));
        Assert.False(TerminalMenu.Item(w, "Paste").IsEnabled);
        Assert.False(TerminalMenu.Item(w, "RunSnippet").IsEnabled);
        Assert.EndsWith("Disconnected", Get<TextBlock>(w, "SessionStatus").Text);
        w.Remove(session);
    }

    [AvaloniaFact]
    public void TabStripExposesNamedInvokableButtonsWithoutDecorativeChildren()
    {
        using var d = new WindowTests.Desktop();
        var first = d.Add("First");
        var w = first.Window;
        d.Add("Second", w);
        Pump();
        void Invoke(string id, string name)
        {
            var peer = ControlAutomationPeer.CreatePeerForElement(Get<Button>(w, id))!;
            Assert.Equal(AutomationControlType.Button, peer.GetAutomationControlType());
            Assert.Equal(id, peer.GetAutomationId());
            Assert.Equal(name, peer.GetName());
            Assert.Empty(peer.GetChildren());
            Assert.IsAssignableFrom<IInvokeProvider>(peer).Invoke();
            Pump();
        }
        Invoke("Tab-" + first.Id, "First");
        Assert.True(first.View.IsFocused);
        Invoke("AllTabs", "All tabs");
        Get<Button>(w, "AllTabs").ContextMenu!.Close();
    }

    [AvaloniaFact]
    public void HundredTabsKeepHeadersBoundedAndKeyboardCanWrapToOffscreenSessions()
    {
        using var d = new WindowTests.Desktop();
        var first = d.Add("Session 1");
        var w = first.Window;
        w.Width = 500;
        var other = Enumerable.Range(2, 99).Select(i => d.Add($"Session {i}", w)).ToArray();
        var last = other[^1];
        void Check(Session session)
        {
            Pump();
            Assert.Equal(100, w.LiveSessions.Count());
            var strip = Assert.IsType<ItemsControl>(Get<ScrollViewer>(w, "TabStrip").Content);
            Assert.InRange(strip.GetRealizedContainers().Count(), 1, 15);
            var header = Get<Button>(w, "Tab-" + session.Id);
            Assert.Equal(session.Name, AutomationProperties.GetName(header));
            var x = header.TranslatePoint(new Point(), w)!.Value.X;
            Assert.InRange(x, 0, w.Bounds.Width - header.Bounds.Width + 1);
            Assert.Contains("accent", header.Classes);
            Assert.True(session.View.IsFocused);
        }
        Check(last);
        w.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.None, null);
        Check(first);
        w.KeyPress(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.None, null);
        Check(last);
        w.Resume(other[49]);
        Check(other[49]);
        d.App.Configure(d.App.Options with { CompactTabs = true });
        Check(other[49]);
        w.Resume(first);
        Check(first);
        w.KeyPress(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.None, null);
        Check(last);
        w.Width = 850;
        Check(last);
    }

    [AvaloniaFact]
    public void CompactTabsRequireOptInKeepTheActiveLabelAndExpandAgain()
    {
        using var d = new WindowTests.Desktop();
        var profile = Guid.NewGuid();
        d.Account.Edit(s => new ConnectionIcon("cloud").Save(s, profile.ToString()));
        var header = Supervisor.SessionHeader(new(Op.Open, Guid.NewGuid(), "Cloud",
            Start: new("cloud.test", 22, "dev", "ssh"), Address: new("", "", profile)));
        var a = d.Add("Cloud", address: header.Address);
        var w = a.Window;
        var b = d.Add("Builder", w);
        var c = d.Add("App", w);
        w.Width = 520;
        Pump();
        Button Tab(Session item) => Get<Button>(w, "Tab-" + item.Id);
        bool LabelShown(Session item) => Tab(item).GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == item.Name && t.IsEffectivelyVisible);
        Assert.True(w.ExtendClientAreaToDecorationsHint);
        Assert.True(LabelShown(a));
        Assert.True(Get<Button>(w, "CloseTab-" + a.Id).IsEffectivelyVisible);
        Assert.False(d.App.Options.CompactTabs);
        d.App.Configure(d.App.Options with { CompactTabs = true });
        Pump();
        Assert.False(LabelShown(a));
        Assert.False(LabelShown(b));
        Assert.True(LabelShown(c));
        Assert.False(Get<Button>(w, "CloseTab-" + a.Id).IsEffectivelyVisible);
        Assert.True(Get<Button>(w, "CloseTab-" + c.Id).IsEffectivelyVisible);
        Assert.Equal("Cloud", AutomationProperties.GetName(Tab(a).GetVisualDescendants().OfType<Grid>()
            .Single(g => AutomationProperties.GetAutomationId(g) == "ConnectionIconPreview")));
        Assert.Equal("Cloud · ssh://dev@cloud.test", ToolTip.GetTip(Tab(a)));
        Click(w, "Tab-" + a.Id);
        Assert.True(LabelShown(a));
        Assert.False(LabelShown(c));
        Click(w, "AllTabs");
        var menu = Get<Button>(w, "AllTabs").ContextMenu!;
        Assert.Equal(3, menu.Items.Count);
        var item = menu.Items.OfType<MenuItem>().Single(i => (string?)i.Header == b.Name);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        Pump();
        Assert.True(LabelShown(b));
        Assert.Null(Get<Button>(w, "AllTabs").ContextMenu);
        w.Width = 900;
        Pump();
        Assert.True(LabelShown(a) && LabelShown(b) && LabelShown(c));
        Click(w, "CloseTab-" + a.Id);
        Click(Assert.Single(w.OwnedWindows), "Cancel");
        Assert.Equal(3, w.LiveSessions.Count());
        var p = Tab(c).TranslatePoint(new Rect(Tab(c).Bounds.Size).Center, w)!.Value;
        w.MouseDown(p, MouseButton.Middle);
        w.MouseUp(p, MouseButton.Middle);
        Pump();
        Click(Assert.Single(w.OwnedWindows), "Cancel");
        Assert.Equal(b.Name, w.Caption);
    }

    [AvaloniaFact]
    public void DragReordersTheStripAndItsRecoveryLayoutWithoutMovingAnySession()
    {
        using var d = new WindowTests.Desktop();
        var a = d.Add("One");
        var w = a.Window;
        var b = d.Add("Two", w);
        var c = d.Add("Three", w);
        Point Center(Session session)
        {
            var tab = Get<Button>(w, "Tab-" + session.Id);
            return tab.TranslatePoint(new Rect(tab.Bounds.Size).Center, w)!.Value;
        }
        w.MouseDown(Center(a), MouseButton.Left);
        w.MouseMove(Center(c), RawInputModifiers.LeftMouseButton);
        w.MouseUp(Center(c), MouseButton.Left);
        Pump();
        Assert.Equal(new[] { b, c, a }, w.LiveSessions);
        Assert.Equal(new[] { 0, 1, 2 }, w.LiveSessions.Select(s => s.LastPlacement!.Index));
        Assert.True(a.LastPlacement!.Active);
        var positions = w.GetVisualDescendants().OfType<Button>()
            .Where(x => AutomationProperties.GetAutomationId(x)?.StartsWith("Tab-") == true)
            .OrderBy(x => x.TranslatePoint(default, w)!.Value.X).Select(AutomationProperties.GetName);

        Assert.Equal(new[] { "Two", "Three", "One" }, positions);
        w.Remove(a);
        Assert.Equal("Three", w.Caption);
        w.Remove(b);
        Assert.False(w.ExtendClientAreaToDecorationsHint);
        Assert.False(Get<Button>(w, "NewTab").IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task RequestedTabPrefersANormalWindowAndRestoresAnExplicitDestination()
    {
        using var d = new WindowTests.Desktop();
        d.App.Configure(d.App.Options with { Tabs = true });
        var minimized = d.Add("First").Window;
        minimized.WindowState = WindowState.Minimized;
        var visible = d.Add("Second").Window;
        var profile = new SyncedConnection(Guid.NewGuid().ToString(), "Target", "example.invalid");
        d.App.Open(profile, null);
        var implicitTab = await d.Read(Op.Open);
        Assert.Equal(visible.Group, implicitTab.Place!.Group);
        d.Attach(implicitTab.Id, implicitTab.Place);
        Assert.Equal(WindowState.Minimized, minimized.WindowState);

        d.App.Open(profile, null, group: minimized.Group);
        var explicitTab = await d.Read(Op.Open);
        var shown = d.Attach(explicitTab.Id, explicitTab.Place);
        Assert.Same(minimized, shown.Window);
        Assert.Equal(WindowState.Normal, minimized.WindowState);
    }

    [AvaloniaFact]
    public async Task RequestedTabRestoresTheOnlyMinimizedWindow()
    {
        using var d = new WindowTests.Desktop();
        d.App.Configure(d.App.Options with { Tabs = true });
        var first = d.Add().Window;
        first.WindowState = WindowState.Minimized;
        d.App.Open(new SyncedConnection("id", "New", "example.invalid"), null);
        var packet = await d.Read(Op.Open);
        var session = d.Attach(packet.Id, packet.Place);
        Assert.Same(first, session.Window);
        Assert.Equal(WindowState.Normal, first.WindowState);
    }

    [AvaloniaFact]
    public void RecoveryDoesNotRestoreAMinimizedWindowForABackgroundTab()
    {
        using var d = new WindowTests.Desktop();
        var first = d.Add().Window;
        first.WindowState = WindowState.Minimized;
        d.Attach(Guid.NewGuid(), new(first.Group));
        Assert.Equal(WindowState.Minimized, first.WindowState);
    }

    [AvaloniaFact]
    public void NewTabTargetCaptionFollowsSelectionInTheSameWindow()
    {
        using var d = new WindowTests.Desktop();
        var a = d.Add("One");
        d.Add("Two", a.Window);
        Click(a.Window, "NewTab");
        var hint = d.Main.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "New tab in Two");
        a.Window.Resume(a);
        Pump();
        Assert.Equal("New tab in One", hint.Text);
    }

    [AvaloniaFact]
    public async Task NewTabTargetsThatWindowOnlyForTheNextSuccessfulOpen()
    {
        using var d = new WindowTests.Desktop();
        var a = d.Add("One");
        var w = a.Window;
        d.Add("Two", w);
        d.Add("Other window");
        Assert.False(d.App.Options.Tabs);
        Click(w, "NewTab");
        Click(d.Main, "CancelNewTab");
        var host = Get<TextBox>(d.Main, "Host");
        host.Text = "dev@example.test";
        Click(d.Main, "Connect");
        Assert.NotEqual(w.Group, (await d.Read(Op.Open)).Place!.Group);
        w.Resume();
        Pump();
        w.KeyPress(Key.T, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.None, null);
        Pump();
        host.Text = "bad address";
        Click(d.Main, "Connect");
        Assert.True(Get<Button>(d.Main, "CancelNewTab").IsVisible);
        host.Text = "dev@example.test";
        Click(d.Main, "Connect");
        Assert.Equal(w.Group, (await d.Read(Op.Open)).Place!.Group);
        Assert.False(Get<Button>(d.Main, "CancelNewTab").IsVisible);
        Click(d.Main, "Connect");
        Assert.NotEqual(w.Group, (await d.Read(Op.Open)).Place!.Group);
    }

    [AvaloniaFact]
    public void NarrowWindowUsesTheFullWorkAreaAndRightClickTargetsTheChosenTab()
    {
        using var d = new WindowTests.Desktop();
        var a = d.Add("First");
        var w = a.Window;
        w.Width = 500;
        w.Height = 240;
        Pump();
        Assert.InRange(a.View.TranslatePoint(default, w)!.Value.Y, 0, 1);
        var b = d.Add("Second", w);
        var before = b.View.Bounds;
        var strip = Get<ScrollViewer>(w, "TabStrip");
        Assert.True(strip.IsVisible);
        Assert.InRange(b.View.TranslatePoint(default, w)!.Value.Y, 41, 43);
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<Button>(), b =>
            AutomationProperties.GetAutomationId(b) is "Paste" or "RunSnippet" or "Files" or "Detach" or "Background"
                or "MoreTerminal" or "NewConnection" or "NewFromMenu" or "MoveTab" or "CloseTab" or "Ports");

        var header = Get<Button>(w, "Tab-" + a.Id);
        var point = header.TranslatePoint(new Rect(header.Bounds.Size).Center, w)!.Value;
        w.MouseDown(point, MouseButton.Right);
        w.MouseUp(point, MouseButton.Right);
        Pump();
        var menu = Assert.IsType<ContextMenu>(w.ContextMenu);
        Assert.True(menu.IsOpen);
        Assert.Equal("First", w.Caption);
        Assert.Equal(before, a.View.Bounds);
        Assert.Equal(new[] { "Copy", "SelectAll", "Paste", "RunSnippet", "Files", "Ports", "TerminalSettings", "SessionInfo", "Detach", "MoveTab", "CloseTab" },
            menu.Items.OfType<MenuItem>().Select(AutomationProperties.GetAutomationId));
        Assert.False(Assert.IsType<MenuItem>(menu.Items[0]).IsEnabled);
        menu.Close();
        Pump();
        Assert.Null(w.ContextMenu);
        Click(w, "CloseTab");
        Click(Assert.Single(w.OwnedWindows), "Cancel");
        Assert.False(a.Closing);
    }

    [AvaloniaFact]
    public void MouseReportingLeavesRightClicksToTheShellAndKeyboardMenuRemainsAvailable()
    {
        using var d = new WindowTests.Desktop();
        var s = d.Add();
        var w = s.Window;
        using var engine = new TerminalEngine();
        engine.Feed("output"u8);
        s.View.Snapshot = engine.Snapshot();
        var point = new Point(60, 80);
        void RightClick()
        {
            w.MouseDown(point, MouseButton.Right);
            w.MouseUp(point, MouseButton.Right);
            Pump();
        }
        RightClick();
        var menu = Assert.IsType<ContextMenu>(w.ContextMenu);
        Assert.True(menu.IsOpen);
        menu.Close();
        Pump();
        TerminalMenu.Invoke(w, "SelectAll");
        Assert.True(TerminalMenu.Item(w, "Copy").IsEnabled);
        engine.Feed("\e[?1000h"u8);
        s.View.Snapshot = engine.Snapshot();
        RightClick();
        Assert.Null(w.ContextMenu);
        w.KeyPress(Key.Apps, RawInputModifiers.None, PhysicalKey.None, null);
        Pump();
        Assert.True(w.ContextMenu!.IsOpen);
        w.ContextMenu.Close();
    }

    [AvaloniaFact]
    public void StaleMenuCannotCloseAnUnrelatedTabOrMoveToAVanishedWindow()
    {
        using var d = new WindowTests.Desktop();
        var first = d.Add();
        var w = first.Window;
        var other = d.Add("Other");
        var move = TerminalMenu.Item(w, "MoveTab");
        var target = Assert.IsType<MenuItem>(Assert.Single(move.Items));
        other.Window.Remove(other);
        target.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Same(w, first.Window);
        var close = TerminalMenu.Item(w, "CloseTab");
        d.Add("Another tab", w);
        close.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Empty(w.OwnedWindows);
    }

    [AvaloniaFact]
    public async Task SnippetRequiresReviewAndRunsOnlyInTheSelectedSession()
    {
        using var d = new WindowTests.Desktop();
        var first = d.Add("First");
        var w = first.Window;
        Click(w, "RunSnippet");
        var empty = Assert.Single(w.OwnedWindows);
        Assert.Equal("Snippets",empty.Title);
        Assert.True(empty.CanResize);
        Click(empty, "Cancel");
        d.Account.Edit(s =>
        {
            s.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "A", "first"));
            s.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "B", "second\nnext\n"));
        });
        Click(w, "RunSnippet");
        Click(Assert.Single(w.OwnedWindows), "Cancel");
        var second = d.Add("Second",w);
        Click(w, "RunSnippet");
        var dialog = Assert.Single(w.OwnedWindows);
        var preview = Get<TextBox>(dialog, "RunSnippetPreview");
        Assert.True(dialog.CanResize);
        Assert.True(preview.IsReadOnly);
        Assert.Equal("first",preview.Text);
        var choices = Get<ComboBox>(dialog, "RunSnippetChoice");
        choices.SelectedIndex = -1;
        Assert.True(string.IsNullOrEmpty(preview.Text));
        Assert.False(Get<Button>(dialog, "Run").IsEnabled);
        choices.SelectedIndex = 1;
        Assert.True(Get<Button>(dialog, "Run").IsEnabled);
        Assert.Equal("second\rnext",preview.Text);
        Click(dialog, "Run");
        var input = await d.Read(Op.Input);
        Assert.Equal(second.Id,input.Id);
        Assert.Equal("second\rnext\r",Encoding.UTF8.GetString(input.Data!));
        second.View.UseUtf8 = false;
        d.Account.Edit(state => state.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "C", "café")));
        Click(w, "RunSnippet");
        var legacy = Assert.Single(w.OwnedWindows);
        Get<ComboBox>(legacy, "RunSnippetChoice").SelectedIndex = 2;
        Click(legacy, "Run");
        Assert.Equal(new byte[] { 0x63, 0x61, 0x66, 0xe9, 0x0d }, (await d.Read(Op.Input)).Data);
        Click(w, "RunSnippet");
        dialog = Assert.Single(w.OwnedWindows);
        second.Alive = false;
        Click(dialog, "Run");
        first.SendInput("still first"u8.ToArray());
        Assert.Equal(first.Id,(await d.Read(Op.Input)).Id);
    }

    [AvaloniaFact]
    public async Task ContextMenuPasteUsesNegotiatedBracketedPaste()
    {
        using var d = new WindowTests.Desktop();
        var s = d.Add();
        using var engine = new TerminalEngine();
        engine.Feed("\e[?2004h"u8);
        s.View.Snapshot = engine.Snapshot();
        await s.Window.Clipboard!.SetTextAsync("hello");
        Click(s.Window, "Paste");
        var input = await d.Read(Op.Input);
        Assert.Equal("\e[200~hello\e[201~",Encoding.UTF8.GetString(input.Data!));
    }

    [AvaloniaFact]
    public void CaptureViewerKeepsKeyboardNavigationLocalAndPreservesSelectionWhileTyping()
    {
        using var lifetime = new ClassicDesktopStyleApplicationLifetime();
        var window = CaptureViewer.CreateWindow(lifetime);
        try
        {
            window.Show();
            Pump();
            var terminal = Get<TerminalControl>(window, "Terminal");
            terminal.Focus();
            var frame = terminal.Snapshot!;
            terminal.Snapshot = frame with { HistoryCount = frame.Rows * 3 };
            var scrolls = new List<int>();
            var input = new List<byte[]>();
            terminal.ScrollRequested += scrolls.Add;
            terminal.Input += input.Add;
            window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.Equal([frame.Rows], scrolls);
            terminal.SelectAll();
            string selected = terminal.SelectedText;
            Assert.Contains("BoostSSH", selected);
            window.KeyTextInput("x");
            Assert.Equal(selected, terminal.SelectedText);
            Assert.Empty(input);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DisconnectedTabKeepsSelectionAndRegainsItsMouseMenu()
    {
        using var d = new WindowTests.Desktop();
        var session = d.Attach(Guid.NewGuid());
        var window = session.Window;
        d.App.Dispatch(new(Op.Ready, session.Id));
        using var engine = new TerminalEngine();
        engine.Feed("last output\e[?1000h"u8);
        session.View.Snapshot = engine.Snapshot();
        Assert.False(session.View.IsReadOnly);
        d.App.Dispatch(new(Op.Ended, session.Id));
        Pump();
        session.View.Focus();
        session.View.SelectAll();
        window.KeyTextInput("x");
        Assert.Contains("last output", session.View.SelectedText);
        var point = new Point(60, 80);
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        Pump();
        Assert.True(window.ContextMenu?.IsOpen);
        window.ContextMenu!.Close();
    }
}
