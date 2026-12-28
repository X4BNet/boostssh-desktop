using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;
using BoostSSH.Transport;

namespace BoostSSH.Tests;

public sealed partial class LocaleUiTests
{
    private static readonly string[] SessionInventory =
    [
        "connection-progress", "connection-failed", "terminal", "terminal-menu", "tabs",
        "compact-tabs", "all-tabs", "run-snippet", "host-review", "host-change", "password",
        "passphrase", "challenge", "disconnect", "files", "download-error", "upload-confirm",
        "local-forwards", "forward-error", "capture-viewer", "merge-source", "merge-target", "open-link",
        "session-info", "session-info-disconnected", "session-settings", "session-settings-narrow"
    ];


    private static T SessionControl<T>(Window owner, string id) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void SessionClick(Window owner, string id)
    {
        var button = SessionControl<Button>(owner, id);
        Assert.True(button.IsEffectivelyEnabled, id);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void CheckTerminalPeer(TerminalControl terminal, string output)
    {
        Assert.Equal(FlowDirection.LeftToRight, terminal.FlowDirection);
        var peer = ControlAutomationPeer.CreatePeerForElement(terminal)!;
        Assert.Equal(AutomationControlType.Document, peer.GetAutomationControlType());
        Assert.Equal(Strings.Get("Terminal"), peer.GetName());
        var value = Assert.IsAssignableFrom<IValueProvider>(peer);
        Assert.True(value.IsReadOnly);
        Assert.Contains(output, value.Value);
    }

    private async Task SessionScreens(WindowTests.Desktop desktop)
    {
        var first = desktop.Add("Release dashboard", address: new("SSH", "ssh://demo@build.example.test:2222"));
        var window = first.Window;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        first.Notice(new(Op.Notice, A: (int)SshConnectionPhase.VerifyingHost));
        Observe("connection-progress", window);
        Assert.False(first.View.IsEffectivelyEnabled);
        first.ConnectionReady();
        using var engine = new TerminalEngine();
        engine.Feed("TEST OUTPUT\r\n"u8);
        first.View.Snapshot = engine.Snapshot();
        Observe("terminal", window);
        CheckTerminalPeer(first.View, "TEST OUTPUT");
        Assert.Equal(FlowDirection.LeftToRight, SessionControl<TextBlock>(window, "Destination").FlowDirection);

        await SessionInfoScreens(desktop, first);

        await SessionPrompts(desktop, first);
        await SessionFiles(desktop, first);

        if (!desktop.App.Options.Ask || desktop.App.Options.CompactTabs)
            desktop.App.Configure(desktop.App.Options with { Ask = true, CompactTabs = false });
        var other = desktop.Add("Staging", window);
        other.Notice(new(Op.Notice, A: (int)SshConnectionPhase.Connecting));
        other.ConnectionFailed(new(Op.Fail));
        desktop.App.Handle(other, new(Op.Ended, other.Id));
        Observe("connection-failed", window);
        Assert.Equal(Strings.Get("Close"), SessionControl<Button>(window, "CancelConnection").Content);
        window.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.None, null);
        window.KeyRelease(Key.Tab, RawInputModifiers.Control, PhysicalKey.None, null);
        Observe("tabs", window);
        Assert.True(first.View.IsFocused);
        Assert.Equal(first.Name, AutomationProperties.GetName(SessionControl<Button>(window, "Tab-" + first.Id)));
        desktop.Add("Workspace", window, focus: false);
        desktop.App.Configure(desktop.App.Options with { CompactTabs = true });
        Observe("compact-tabs", window);
        SessionClick(window, "AllTabs");
        var list = Assert.IsType<ContextMenu>(SessionControl<Button>(window, "AllTabs").ContextMenu);
        Observe("all-tabs", list);
        Assert.Equal(3, list.Items.Count);
        list.Close();
        Dispatcher.UIThread.RunJobs();

        window.Height = 440;
        var target = desktop.Add("Local shell", address: new("Local", "shell")).Window;
        window.PreviewWindowMerge(target.PointToScreen(new Point(80, 8)));
        Assert.True(SessionControl<Border>(target, "MergeHint").IsVisible);
        Observe("merge-source", window);
        Observe("merge-target", target);
        window.ClearMergeHint();

        var menu = TerminalMenu.Open(window);
        Observe("terminal-menu", menu);
        var commands = menu.Items.OfType<MenuItem>().ToDictionary(i => AutomationProperties.GetAutomationId(i)!);
        Assert.Equal(Strings.Get("Files"), commands["Files"].Header);
        Assert.True(commands["MoveTab"].IsEnabled);
        menu.Close();
        Dispatcher.UIThread.RunJobs();
        commands["TerminalSettings"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var settings = Assert.Single(window.OwnedWindows);
        Observe("session-settings", settings);
        settings.Width = settings.MinWidth;
        Observe("session-settings-narrow", settings);
        Assert.Equal(FlowDirection.LeftToRight, SessionControl<ComboBox>(settings, "TerminalFont").FlowDirection);
        Assert.Equal(FlowDirection.LeftToRight, SessionControl<TerminalControl>(settings, "TerminalPreview").FlowDirection);
        SessionClick(settings, "Cancel");
        desktop.Account.Edit(s => s.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "Build status", "status")));
        commands["RunSnippet"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var dialog = Assert.Single(window.OwnedWindows);
        Observe("run-snippet", dialog);
        Assert.Equal(FlowDirection.LeftToRight, SessionControl<TextBox>(dialog, "RunSnippetPreview").FlowDirection);
        SessionClick(dialog, "Cancel");
        commands["CloseTab"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        dialog = Assert.Single(window.OwnedWindows);
        Observe("disconnect", dialog);
        Assert.True(SessionControl<Button>(dialog, "Cancel").IsFocused);
        SessionClick(dialog, "Cancel");
        Assert.False(first.Closing);

        using var lifetime = new ClassicDesktopStyleApplicationLifetime();
        var capture = CaptureViewer.CreateWindow(lifetime);
        try
        {
            capture.Width = capture.MinWidth;
            capture.Height = capture.MinHeight;
            capture.Show();
            Observe("capture-viewer", capture);
            CheckTerminalPeer(SessionControl<TerminalControl>(capture, "Terminal"), "BoostSSH");
        }
        finally { capture.Close(); }
    }

    private async Task SessionInfoScreens(WindowTests.Desktop desktop, Session session)
    {
        var showing = SessionInformation.Show(session);
        var query = await desktop.Read(Op.Info);
        Assert.Equal(session.Id, query.Id);
        var details = new SessionDetails("ssh", "Connected", 123456789, 987654321,
            new("mlkem768x25519-sha256", "aes256-gcm@openssh.com", "aes256-gcm@openssh.com",
                "aead-gcm", "aead-gcm", "SSH-2.0-localized-fixture"));
        session.Complete(new(Op.Result, session.Id, Request: query.Request, Details: details));
        var dialog = Assert.Single(session.Window.OwnedWindows);
        var text = SessionControl<TextBox>(dialog, "SessionInfoDetails");
        bool alive = session.Alive;
        async Task Rendered(string value)
        {
            var elapsed = Stopwatch.StartNew();
            while (text.Text?.Contains(value, StringComparison.Ordinal) != true)
            {
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), value);
                await Task.Delay(1, TestContext.Current.CancellationToken);
                PumpLayout();
            }
        }
        try
        {
            await Rendered("aes256-gcm@openssh.com");
            Observe("session-info", dialog);
            Assert.True(text.IsReadOnly && text.AcceptsReturn);
            Assert.Equal(FlowDirection.LeftToRight, text.FlowDirection);
            Assert.Contains("SSH-2.0-localized-fixture", text.Text);
            Assert.Equal(Strings.Get("Refresh"), SessionControl<Button>(dialog, "RefreshSessionInfo").Content);
            Assert.True(SessionControl<Button>(dialog, "CloseSessionInfo").IsCancel);

            session.Alive = false;
            session.FailPending();
            SessionClick(dialog, "RefreshSessionInfo");
            await Rendered(Strings.Get("Disconnected"));
            Observe("session-info-disconnected", dialog);
            Assert.Contains("aes256-gcm@openssh.com", text.Text);
            SessionClick(dialog, "CloseSessionInfo");
            await showing;
        }
        finally
        {
            dialog.Close();
            session.Alive = alive;
        }
    }

    private async Task SessionPrompts(WindowTests.Desktop desktop, Session session)
    {
        var open = Ui.Choose(session.Window, "Open link", "https://example.test/fixture", "Open", "Cancel");
        var notice = Assert.Single(session.Window.OwnedWindows);
        Observe("open-link", notice);
        SessionClick(notice, "Cancel");
        Assert.Equal("Cancel", await open);

        foreach (bool changed in new[] { false, true })
        {
            var review = Ui.ReviewHost(session.Window, "build.example.test", 2222, "ssh-ed25519",
                "SHA256:fixture0123456789abcdefghijklmnopqrstuvwxyz123456789", changed);
            var dialog = Assert.Single(session.Window.OwnedWindows);
            Observe(changed ? "host-change" : "host-review", dialog);
            Assert.Equal(FlowDirection.LeftToRight, SessionControl<TextBox>(dialog, "Fingerprint").FlowDirection);
            foreach (var key in new[] { "TrustHost", "TrustPort", "TrustAlgorithm" })
                Assert.Equal(FlowDirection.LeftToRight, SessionControl<TextBlock>(dialog, key).FlowDirection);
            var cancel = changed ? "OK" : "Cancel";
            Assert.True(SessionControl<Button>(dialog, cancel).IsFocused);
            SessionClick(dialog, cancel);
            Assert.Null(await review);
        }

        foreach (var (kind, id) in new[] { (Op.Password, "password"), (Op.Passphrase, "passphrase"), (Op.Challenge, "challenge") })
        {
            desktop.App.Handle(session, new(kind, session.Id, "Sample challenge", A: kind == Op.Challenge ? 1 : 0));
            var dialog = Assert.Single(session.Window.OwnedWindows);
            Observe(id, dialog);
            Assert.True(SessionControl<TextBox>(dialog, "Response").IsFocused);
            SessionClick(dialog, "Cancel");
            Assert.Null((await desktop.Read(Op.Answer)).Text);
        }
    }

    private async Task SessionFiles(WindowTests.Desktop desktop, Session session)
    {
        // Complete the same requests used by the app through the in-memory test peer.
        // File names are synthetic and the picker never opens an OS dialog.
        async Task Reply(Op kind, Control ready, object? rows = null, string? error = null)
        {
            var query = await desktop.Read(kind);
            Assert.Equal(session.Id, query.Id);
            session.Complete(new(Op.Result, session.Id, error, rows == null ? null : JsonSerializer.SerializeToUtf8Bytes(rows),
                A: error == null ? 0 : -1, Request: query.Request));
            Dispatcher.UIThread.RunJobs();
            var elapsed = Stopwatch.StartNew();
            while (!ready.IsEffectivelyEnabled)
            {
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), kind.ToString());
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }
        }

        FileActions.Browse(session, _ => Task.FromResult<string?>(Path.Combine(desktop.Folder, "report.txt")));
        Dispatcher.UIThread.RunJobs();
        var dialog = Assert.Single(session.Window.OwnedWindows);
        var list = SessionControl<ListBox>(dialog, "RemoteFiles");
        await Reply(Op.Files, list, new SshFileEntry[] {
            new("Build outputs", true, null, null), new("report-2026.txt", false, 123456, null) });
        Observe("files", dialog);
        Assert.Equal(FlowDirection.LeftToRight, SessionControl<TextBox>(dialog, "RemotePath").FlowDirection);
        list.SelectedIndex = 1;
        SessionClick(dialog, "Download");
        await Reply(Op.Download, list, error: "The destination already exists. Choose a different file name.");
        Observe("download-error", dialog);
        Assert.Contains("danger", SessionControl<TextBlock>(dialog, "RemoteStatus").Classes);
        SessionClick(dialog, "Upload");
        var confirm = Assert.Single(dialog.OwnedWindows);
        Observe("upload-confirm", confirm);
        SessionClick(confirm, "Cancel");
        SessionClick(dialog, "Close");

        FileActions.Forward(session);
        Dispatcher.UIThread.RunJobs();
        dialog = Assert.Single(session.Window.OwnedWindows);
        var forwards = SessionControl<ListBox>(dialog, "ForwardList");
        await Reply(Op.ListForwards, forwards, new[] { 2222, 8123 });
        forwards.SelectedIndex = 1;
        Observe("local-forwards", dialog);
        Assert.True(SessionControl<Button>(dialog, "StopForward").IsEffectivelyEnabled);
        Assert.Equal(FlowDirection.LeftToRight, SessionControl<TextBox>(dialog, "Destination").FlowDirection);
        SessionControl<TextBox>(dialog, "LocalPort").Text = "65536";
        SessionClick(dialog, "StartForward");
        Observe("forward-error", dialog);
        Assert.True(SessionControl<TextBox>(dialog, "LocalPort").IsFocused);
        SessionClick(dialog, "Close");
    }
}
