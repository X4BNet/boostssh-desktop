using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;
using BoostSSH.TerminalView;

namespace BoostSSH.Tests;

/// <summary>Real desktop windows and workspace controls with an in-memory cluster transport.</summary>
public sealed class KubernetesSessionTests
{
    private sealed class Cluster : IKubeProfiles, IDisposable
    {
        private readonly App app;
        private readonly List<WorkspaceMessage> traffic = [];
        private readonly Dictionary<Guid, Channel<WorkspaceFrame>> streams = [];
        internal readonly KubeWorkspaceWindow Window;
        private static JsonObject Pod => JsonNode.Parse("""
            {"metadata":{"name":"api","namespace":"demo","uid":"pod-id"},
             "spec":{"containers":[{"name":"web"}]}}
            """)!.AsObject();

        internal Cluster(WindowTests.Desktop desktop, Guid? group = null, LiveClusterStream[]? resumed = null)
        {
            app = desktop.App;
            foreach (var stream in resumed ?? []) streams.Add(stream.Id, Channel.CreateUnbounded<WorkspaceFrame>());
            Window = new(new(this, Guid.NewGuid()), new(Guid.NewGuid(), "Test cluster", "test-context", "demo", "Auto"),
                "https://example.invalid", "Direct", resumed) { TerminalHost = app.CreateKubeHost(group) };
            Window.Show();
            Pump();
        }

        internal IEnumerable<Session> Hosted => app.Windows.Values.SelectMany(w => w.LiveSessions)
            .Where(s => s.Cluster != null);
        internal IEnumerable<WorkspaceMessage> Sent(string op) => traffic.Where(m => m.Operation == op);
        internal void Send(Guid stream, string text) =>
            Assert.True(streams[stream].Writer.TryWrite(new("data", Data: Encoding.UTF8.GetBytes(text))));
        internal void Finish(Guid stream) => Assert.True(streams[stream].Writer.TryWrite(new("result")));
        internal void OpenPodTool(string label)
        {
            var target = new JsonObject { ["resource"] = "pods", ["name"] = "api", ["namespace"] = "demo", ["uid"] = "pod-id" };
            var tools = Assert.IsType<WrapPanel>(Window.PodTools(target, Pod));
            Click(tools.Children.OfType<Button>().Single(b => b.Content?.ToString() == label));
        }

        public KubeProfileView[] List() => [];
        public KubeProfileView Import(byte[] data) => throw new NotSupportedException();
        public KubeProfileView[] Save(KubeEdit edit) => throw new NotSupportedException();
        public KubeProfileView[] Remove(Guid id) => throw new NotSupportedException();
        public void Close() { }
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage message, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            traffic.Add(message);
            switch (message.Operation)
            {
                case "exec": case "logs":
                    streams.Add(message.Request, Channel.CreateUnbounded<WorkspaceFrame>());
                    return Task.FromResult(new WorkspaceFrame("open"));
                case "next": return streams[message.Request].Reader.ReadAsync(token).AsTask();
                case "get": return Task.FromResult(new WorkspaceFrame("result", Pod));
                case "kubectl": return Task.FromResult(new WorkspaceFrame("result", JsonValue.Create("api Running")));
                default: return Task.FromResult(new WorkspaceFrame("result", new JsonObject()));
            }
        }

        public void Dispose()
        {
            foreach (var session in app.Windows.Values.SelectMany(w => w.ClusterSessions).ToArray())
            {
                session.Window.ContextMenu?.Close();
                foreach (var child in session.Window.OwnedWindows.ToArray()) child.Close();
                session.CloseCluster();
            }
            Pump();
            if (Window.IsVisible) Window.Close();
            Pump();
        }
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Until(Func<bool> done)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!done())
        {
            await Task.Delay(10, timeout.Token);
            Pump();
        }
    }

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static void Press(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        if (window.IsVisible) window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Pump();
    }

    private static void AssertActive(Session session)
    {
        Pump();
        Assert.Same(session.View, Assert.Single(session.Window.GetVisualDescendants().OfType<TerminalControl>()));
        Assert.True(session.View.IsFocused);
        Assert.Equal(session.Name, session.Window.Caption);
    }

    [AvaloniaFact]
    public void KubectlOpensSeparatelyAndKeepsItsPromptAcrossAnSshTabMoveAndDetach()
    {
        using var desktop = new WindowTests.Desktop();
        var ssh = desktop.Add("SSH", address: new("SSH", "ssh://example.invalid"));
        using var cluster = new Cluster(desktop);
        Click(Find<Button>(cluster.Window, "Workspace.Kubectl"));
        var console = Assert.Single(cluster.Hosted);
        Assert.Empty(cluster.Window.OwnedWindows);
        Assert.NotSame(ssh.Window, console.Window);
        Assert.StartsWith("kubectl", console.Cluster!.Title);
        Assert.Same(console.View, console.Cluster.View);
        AssertActive(console);
        console.Window.KeyTextInput("get po");
        var menu = TerminalMenu.Open(console.Window);
        var items = menu.Items.OfType<MenuItem>().ToDictionary(i => AutomationProperties.GetAutomationId(i)!);
        Assert.True(items["Paste"].IsEnabled);
        Assert.True(items["RunSnippet"].IsEnabled);
        Assert.True(items["SessionInfo"].IsEnabled);
        Assert.DoesNotContain("Files", items.Keys);
        Assert.DoesNotContain("Ports", items.Keys);
        var move = Assert.IsType<MenuItem>(Assert.Single(items["MoveTab"].Items));
        menu.Close();
        move.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Pump();
        Assert.Same(ssh.Window, console.Window);
        AssertActive(console);
        Press(console.Window, Key.Tab, RawInputModifiers.Control);
        AssertActive(ssh);
        Press(ssh.Window, Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
        AssertActive(console);
        TerminalMenu.Invoke(console.Window, "Detach");
        Assert.NotSame(ssh.Window, console.Window);
        AssertActive(console);
        console.Window.KeyTextInput("ds");
        Press(console.Window, Key.Enter);
        Assert.Equal("get pods", Assert.Single(cluster.Sent("kubectl")).Args.Str("line"));
        Assert.Contains("api Running", console.View.Snapshot!.VisibleText());
        console.Window.KeyTextInput("exit");
        Press(console.Window, Key.Enter);
        Assert.Empty(cluster.Hosted);
        Assert.Same(ssh.Window, Assert.Single(desktop.App.Windows.Values));
    }

    [AvaloniaFact]
    public async Task KubectlReviewsSingleCommandsAndNeverExecutesAPasteAsKeystrokes()
    {
        using var desktop = new WindowTests.Desktop();
        using var cluster = new Cluster(desktop);
        Click(Find<Button>(cluster.Window, "Workspace.Kubectl"));
        var console = Assert.Single(cluster.Hosted);
        var window = console.Window;
        desktop.Account.Edit(s => s.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "List pods", "get pods")));
        await window.Clipboard!.SetTextAsync("get pods\n");
        TerminalMenu.Invoke(window, "Paste");
        Assert.Empty(cluster.Sent("kubectl"));
        Assert.DoesNotContain("kubectl> get pods", console.View.Snapshot!.VisibleText());
        TerminalMenu.Invoke(window, "RunSnippet");
        var dialog = Assert.Single(window.OwnedWindows);
        Assert.Equal("get pods", Find<TextBox>(dialog, "RunSnippetPreview").Text);
        Assert.Empty(cluster.Sent("kubectl"));
        Click(Find<Button>(dialog, "Run"));
        await Until(() => cluster.Sent("kubectl").Any());
        Assert.Equal("get pods", Assert.Single(cluster.Sent("kubectl")).Args.Str("line"));
        Assert.Empty(cluster.Sent("write"));
        AssertActive(console);
    }

    [AvaloniaFact]
    public void KubectlCanSaveGlobalTerminalSettingsWithoutAnSshConnection()
    {
        using var desktop = new WindowTests.Desktop();
        using var cluster = new Cluster(desktop);
        Click(Find<Button>(cluster.Window, "Workspace.Kubectl"));
        var console = Assert.Single(cluster.Hosted);
        TerminalMenu.Invoke(console.Window, "TerminalSettings");
        var dialog = Assert.Single(console.Window.OwnedWindows);
        Find<NumericUpDown>(dialog, "TerminalFontSize").Value = 23;
        Click(Find<Button>(dialog, "SaveTerminalSettings"));
        Assert.Empty(console.Window.OwnedWindows);
        Assert.Equal(23, console.View.FontSize);
        Assert.Equal(23, desktop.App.TerminalOptions.Size);
    }

    [AvaloniaFact]
    public async Task AutomaticTabsRouteInputAndApprovedSnippetsToTheSelectedContainer()
    {
        using var desktop = new WindowTests.Desktop();
        desktop.App.Configure(desktop.App.Options with { Tabs = true, Ask = false });
        var ssh = desktop.Add("SSH", address: new("SSH", "ssh://example.invalid"));
        using var cluster = new Cluster(desktop);
        cluster.OpenPodTool("Terminal…");
        var shell = Assert.Single(cluster.Hosted);
        var exec = Assert.Single(cluster.Sent("exec"));
        Assert.Same(ssh.Window, shell.Window);
        AssertActive(shell);
        cluster.Send(exec.Request, "\e[32mready\e[0m");
        await Until(() => shell.View.Snapshot?.VisibleText().Contains("ready") == true);
        desktop.App.Configure(desktop.App.Options with { Font = 19 },
            desktop.App.TerminalOptions with { Margin = 7, Theme = 1 });
        Pump();
        Assert.Equal(19, shell.View.FontSize);
        Assert.Equal(7, shell.View.TerminalMargin);
        Assert.Equal(shell.View.BackgroundColor, shell.View.Snapshot!.Background);
        await Until(() => cluster.Sent("resize").Any(m => m.Request == exec.Request));
        desktop.Account.Edit(s => s.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "Show date", "date")));
        TerminalMenu.Invoke(shell.Window, "RunSnippet");
        var review = Assert.Single(shell.Window.OwnedWindows);
        Assert.Empty(cluster.Sent("write"));
        Click(Find<Button>(review, "Run"));
        await Until(() => cluster.Sent("write").Any());
        var snippet = Assert.Single(cluster.Sent("write"));
        Assert.Equal(exec.Request, snippet.Request);
        Assert.Equal("date\r", Encoding.UTF8.GetString(snippet.Data!));

        cluster.OpenPodTool("Attach…");
        Assert.Single(cluster.Sent("exec"));
        var consent = Assert.Single(cluster.Window.OwnedWindows);
        Click(consent.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Confirm"));
        await Until(() => cluster.Sent("exec").Count() == 2);
        var attached = cluster.Hosted.Single(s => s != shell);
        var request = cluster.Sent("exec").Last();
        Assert.True(request.Args["attach"]!.GetValue<bool>());
        Assert.Same(ssh.Window, attached.Window);
        AssertActive(attached);
        attached.Window.KeyTextInput("hello");
        await Until(() => cluster.Sent("write").Count() == 2);
        var typed = cluster.Sent("write").Last();
        Assert.Equal(request.Request, typed.Request);
        Assert.Equal("hello", Encoding.UTF8.GetString(typed.Data!));
        Press(attached.Window, Key.W, RawInputModifiers.Control | RawInputModifiers.Shift);
        await Until(() => cluster.Sent("cancel").Any());
        Assert.Equal(request.Request, Assert.Single(cluster.Sent("cancel")).Request);
        Assert.Same(shell, Assert.Single(cluster.Hosted));
        AssertActive(shell);
        TerminalMenu.Invoke(shell.Window, "CloseTab");
        await Until(() => cluster.Sent("cancel").Any(m => m.Request == exec.Request));
        AssertActive(ssh);
    }

    [AvaloniaFact]
    public async Task LogTabKeepsItsToolbarSelectionAndLinksAfterMovingAndNeverAcceptsInput()
    {
        using var desktop = new WindowTests.Desktop();
        desktop.App.Configure(desktop.App.Options with { Tabs = true, Ask = false });
        using var cluster = new Cluster(desktop);
        cluster.OpenPodTool("Terminal…");
        var shell = Assert.Single(cluster.Hosted);
        Assert.True(TerminalMenu.Item(shell.Window, "Ports").IsEnabled);
        Assert.True(TerminalMenu.Item(shell.Window, "Files").IsEnabled);
        TerminalMenu.Invoke(shell.Window, "Kube.Logs");
        await Until(() => cluster.Sent("logs").Any());
        var logs = cluster.Hosted.Single(s => s != shell);
        var stream = Assert.Single(cluster.Sent("logs"));
        Assert.Equal("api", stream.Args.Str("pod"));
        Assert.Same(shell.Window, logs.Window);
        AssertActive(logs);
        Assert.True(logs.View.IsReadOnly);
        Assert.Same(logs.Window, TopLevel.GetTopLevel(logs.Cluster!.Content));
        var filter = logs.Window.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Filter lines");
        cluster.Send(stream.Request, "https://example.invalid/\nsecond line\n");
        await Until(() => logs.View.Snapshot?.VisibleText().Contains("second line") == true);
        TerminalMenu.Invoke(logs.Window, "SelectAll");
        TerminalMenu.Invoke(logs.Window, "Copy");
        Assert.Contains("second line", await logs.Window.Clipboard!.TryGetTextAsync());
        var selection = logs.View.SelectedText;
        var menu = TerminalMenu.Open(logs.Window);
        Assert.Contains(menu.Items.OfType<MenuItem>(), i => AutomationProperties.GetAutomationId(i) == "Kube.Logs.Latest");
        Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), i =>
            i.IsEnabled && AutomationProperties.GetAutomationId(i) is "Paste" or "RunSnippet");
        menu.Close();
        Pump();
        logs.Window.KeyTextInput("ignored");
        Press(logs.Window, Key.V, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.Equal(selection, logs.View.SelectedText);
        Assert.Empty(cluster.Sent("write"));

        TerminalMenu.Invoke(logs.Window, "Detach");
        Assert.NotSame(shell.Window, logs.Window);
        Assert.Same(logs.Window, TopLevel.GetTopLevel(filter));
        AssertActive(logs);
        var point = logs.View.TranslatePoint(new Point(7, 7), logs.Window)!.Value;
        logs.Window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        logs.Window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        Pump();
        Click(Find<Button>(Assert.Single(logs.Window.OwnedWindows), "Cancel"));
        Assert.Empty(shell.Window.OwnedWindows);
        Assert.Empty(cluster.Sent("cancel"));
        logs.Window.Close();
        Pump();
        await Until(() => cluster.Sent("cancel").Any());
        Assert.Equal(stream.Request, Assert.Single(cluster.Sent("cancel")).Request);
        Assert.Same(shell, Assert.Single(cluster.Hosted));
    }

    [AvaloniaFact]
    public async Task ClosingTheWorkspaceKeepsSessionsAliveUntilTheLastTabIsClosed()
    {
        using var desktop = new WindowTests.Desktop();
        using var cluster = new Cluster(desktop);
        Click(Find<Button>(cluster.Window, "Workspace.Kubectl"));
        var console = Assert.Single(cluster.Hosted);
        cluster.OpenPodTool("Logs…");
        var logs = cluster.Hosted.Single(s => s != console);
        var stream = Assert.Single(cluster.Sent("logs"));
        cluster.Window.Close();
        Pump();
        Assert.False(cluster.Window.IsVisible);
        Assert.Empty(cluster.Sent("close"));
        Assert.Empty(cluster.Sent("cancel"));
        cluster.Send(stream.Request, "still streaming\n");
        await Until(() => logs.View.Snapshot?.VisibleText().Contains("still streaming") == true);
        TerminalMenu.Invoke(console.Window, "Kube.Workspace");
        Assert.True(cluster.Window.IsVisible);
        Assert.Single(cluster.Sent("logs"));
        cluster.Window.Close();
        Pump();
        TerminalMenu.Invoke(logs.Window, "CloseTab");
        Click(Find<Button>(Assert.Single(logs.Window.OwnedWindows), "Cancel"));
        Assert.Same(logs, Assert.Single(logs.Window.LiveSessions));
        Assert.Empty(cluster.Sent("cancel"));
        TerminalMenu.Invoke(logs.Window, "CloseTab");
        Click(Find<Button>(Assert.Single(logs.Window.OwnedWindows), "Disconnect"));
        await Until(() => cluster.Sent("cancel").Any());
        Assert.Equal(stream.Request, Assert.Single(cluster.Sent("cancel")).Request);
        Assert.Empty(cluster.Sent("close"));
        Assert.Same(console, Assert.Single(cluster.Hosted));
        console.Window.Resume();
        Pump();
        console.Window.KeyTextInput("exit");
        Press(console.Window, Key.Enter);
        await Until(() => cluster.Sent("close").Any());
        Assert.Single(cluster.Sent("close"));
        Assert.Empty(desktop.App.Windows);
    }

    [AvaloniaFact]
    public async Task RestoreInterleavesIndependentStreamsWithWorkerTabsAndTracksSubsequentMoves()
    {
        using var desktop = new WindowTests.Desktop();
        var group = Guid.NewGuid();
        var saved = new KubePlacement(group, 2, 0, 0, 780, 510, true);
        var last = new LiveClusterStream(Guid.NewGuid(), "exec", "demo", "api", "pod-id", "web", true, 0, saved);
        var first = last with { Id = Guid.NewGuid(), Placement = saved with { Index = 0, Active = false } };
        using var cluster = new Cluster(desktop, resumed: [last, first]);
        var worker = desktop.Attach(Guid.NewGuid(), new Placement(group, Index: 1));
        Assert.Single(desktop.App.Windows);
        var tabs = worker.Window.LiveSessions.ToArray();
        Assert.Equal(3, tabs.Length);
        Assert.Same(worker, tabs[1]);
        Assert.Same(first.Placement, tabs[0].Cluster!.Placement);
        Assert.Same(last.Placement, tabs[2].Cluster!.Placement);
        AssertActive(tabs[2]);
        Assert.Equal(780, worker.Window.Width);
        await Until(() => cluster.Sent("layout").Any(m => m.Request == last.Id && m.Placement == saved));
        TerminalMenu.Invoke(worker.Window, "Detach");
        var moved = tabs[2].Window;
        Assert.NotSame(worker.Window, moved);
        await Until(() => cluster.Sent("layout").Any(m => m.Request == last.Id &&
            m.Placement is { Index: 0, Active: true } p && p.Group == moved.Group));
        Assert.Empty(cluster.Sent("cancel"));
        Assert.Empty(cluster.Sent("exec"));
    }

    [AvaloniaFact]
    public async Task RecoveredContainerUsesTheRequestedSshWindowAndKeepsOutputAfterRemoteExit()
    {
        using var desktop = new WindowTests.Desktop();
        var ssh = desktop.Add("SSH", address: new("SSH", "ssh://example.invalid"));
        var resumed = new LiveClusterStream(Guid.NewGuid(), "exec", "demo", "api", "pod-id", "web", true, 0);
        using var cluster = new Cluster(desktop, ssh.Window.Group, [resumed]);
        var attached = Assert.Single(cluster.Hosted);
        Assert.Same(ssh.Window, attached.Window);
        Assert.Empty(cluster.Sent("exec"));
        cluster.Send(resumed.Id, "recovered");
        await Until(() => attached.View.Snapshot?.VisibleText().Contains("recovered") == true);
        TerminalMenu.Invoke(attached.Window, "SessionInfo");
        var info = Assert.Single(attached.Window.OwnedWindows);
        Assert.Contains("test-context", Find<TextBox>(info, "SessionInfoDetails").Text);
        Click(Find<Button>(info, "CloseSessionInfo"));
        cluster.Finish(resumed.Id);
        await Until(() => !attached.Alive);
        Assert.Contains("recovered", attached.View.Snapshot!.VisibleText());
        Assert.True(attached.View.IsReadOnly);
        var menu = TerminalMenu.Open(attached.Window);
        Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), i =>
            i.IsEnabled && AutomationProperties.GetAutomationId(i) is "Paste" or "RunSnippet");
        menu.Close();
        Pump();
        TerminalMenu.Invoke(attached.Window, "CloseTab");
        Assert.Empty(ssh.Window.OwnedWindows);
        AssertActive(ssh);
        Assert.Empty(cluster.Sent("cancel"));
        // The explicit destination applies once. The next tool follows the separate-window preference.
        Click(Find<Button>(cluster.Window, "Workspace.Kubectl"));
        Assert.NotSame(ssh.Window, Assert.Single(cluster.Hosted).Window);
    }
}
