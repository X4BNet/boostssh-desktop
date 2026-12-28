using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.TerminalView;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

/// <summary>Exercise real owned windows over a controllable in-memory workspace channel.</summary>
public sealed partial class PodToolPanelTests
{
    private sealed class Host : IKubeProfiles, IDisposable
    {
        internal readonly List<WorkspaceMessage> Traffic = [];
        private readonly Dictionary<Guid, Channel<WorkspaceFrame>> streams = [];
        internal readonly KubeWorkspaceWindow Window;
        internal JsonObject Pod { get; } = JsonNode.Parse("""
            {"metadata":{"uid":"p-a","name":"server","namespace":"demo"},
             "spec":{"containers":[{"name":"web","ports":[{"containerPort":8080}]},{"name":"jobs"}]},
             "status":{"containerStatuses":[{"name":"web","containerID":"old","restartCount":0}]}}
            """)!.AsObject();
        internal JsonObject Target => new() { ["resource"] = "pods", ["name"] = "server", ["namespace"] = "demo", ["uid"] = "p-a" };
        internal Func<WorkspaceMessage, WorkspaceFrame?>? Reply;
        internal Func<WorkspaceMessage, CancellationToken, Task<WorkspaceFrame>?>? DelayReply;
        internal Func<Func<string, CancellationToken, Task<string>>, IWorkspaceTerminal>? Bash;
        public bool SupportsBash => Bash != null;
        public IWorkspaceTerminal OpenBash(Func<string, CancellationToken, Task<string>> query) =>
            Bash?.Invoke(query) ?? throw new NotSupportedException();
        internal JsonObject Saved = new();

        internal Host(Files? storage = null, LiveClusterStream[]? resumed = null, JsonObject? preferences = null,
            Func<KubeTerminal, IKubeTerminalHost>? terminalHost = null)
        {
            if (preferences != null) Saved = preferences;
            foreach (var stream in resumed ?? []) streams.Add(stream.Id, Channel.CreateUnbounded<WorkspaceFrame>());
            Window = new KubeWorkspaceWindow(new(this, Guid.NewGuid()),
                new(Guid.NewGuid(), "sample", "local", "demo", "Auto"), "https://example.invalid", "Direct", resumed)
            {
                PickWorkspaceFile = storage == null ? KubeWorkspaceWindow.PickLocalFile : storage.Select,
                TerminalHost = terminalHost
            };
            Window.Show();
            Pump();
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
            Traffic.Add(message);
            if (DelayReply?.Invoke(message, token) is { } delayed) return delayed;
            if (Reply?.Invoke(message) is { } reply) return Task.FromResult(reply);
            switch (message.Operation)
            {
                case "exec": case "logs": case "forward": case "upload": case "download":
                    streams.Add(message.Request, Channel.CreateUnbounded<WorkspaceFrame>());
                    return Task.FromResult(new WorkspaceFrame("open", Port: 12345));
                case "next": return streams[message.Request].Reader.ReadAsync(token).AsTask();
                case "preferences":
                    if (message.Args["save"] is JsonObject settings) Saved = settings.Copy();
                    return Task.FromResult(new WorkspaceFrame("result", Saved.Copy()));
                case "get": return Task.FromResult(new WorkspaceFrame("result", Pod.Copy()));
                case "workloadPods": return Task.FromResult(new WorkspaceFrame("result",
                    new JsonObject { ["items"] = new JsonArray(Pod.Copy()), ["partial"] = true }));
                default: return Task.FromResult(new WorkspaceFrame("result", new JsonObject()));
            }
        }
        internal void Send(Guid id, WorkspaceFrame result) => Assert.True(streams[id].Writer.TryWrite(result));
        internal IEnumerable<WorkspaceMessage> Sent(string verb) => Traffic.Where(t => t.Operation == verb);
        internal void Launch(string label, JsonObject? target = null, JsonObject? data = null)
        {
            var panel = Assert.IsType<WrapPanel>(Window.PodTools(target ?? Target, data ?? Pod.Copy()));
            Press(panel.Children.OfType<Button>().Single(b => b.Content?.ToString() == label));
        }

        internal Window Open(string label, JsonObject? target = null, JsonObject? data = null)
        {
            Launch(label, target, data);
            return Assert.Single(Window.OwnedWindows);
        }

        public void Dispose()
        {
            Window.Close();
            Pump();
        }
    }

    private static void Pump() => Dispatcher.UIThread.RunJobs();
    private static async Task Until(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
            Pump();
        }
    }
    private static IEnumerable<T> Find<T>(Window dialog) where T : Control => dialog.GetVisualDescendants().OfType<T>();
    private static void Press(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }
    private static void Click(Window window, string label) =>
        Press(Find<Button>(window).Single(b => b.Content?.ToString() == label));
    private static void Answer(Window owner, bool confirm)
    {
        var warning = Assert.Single(owner.OwnedWindows);
        Click(warning, confirm ? "Confirm" : "Cancel");
    }
    private static TextBox Edit(Window window, string hint) => Find<TextBox>(window).Single(t => t.PlaceholderText == hint);
    private static bool HasText(Window dialog, string value) => Find<TextBlock>(dialog).Any(t => t.Text?.Contains(value) == true);

    [AvaloniaFact]
    public async Task ConsoleRoutesOnlyConfirmedInteractiveCommandsIntoTheContainerTerminal()
    {
        using var host = new Host();
        Click(host.Window, "kubectl…");
        var console = Assert.Single(host.Window.OwnedWindows);
        var terminal = Find<TerminalControl>(console).Single();
        void Enter(string line)
        {
            terminal.Focus();
            console.KeyTextInput(line);
            console.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Pump();
        }
        Enter("help");
        Assert.Contains("exec -it", terminal.Snapshot!.VisibleText());
        Enter("clear");
        Assert.DoesNotContain("exec -it", terminal.Snapshot!.VisibleText());
        Enter("exec -it server -c missing -- sh");
        Assert.Contains("current pod", terminal.Snapshot!.VisibleText());
        Enter("attach server");
        Answer(console, false);
        await Until(() => !console.OwnedWindows.Any());
        await Task.Yield();
        Assert.Empty(host.Sent("exec"));
        Enter("kubectl exec -it server -c jobs -- /bin/sh -l");
        Answer(console, true);
        await Until(() => host.Sent("exec").Any());
        var request = Assert.Single(host.Sent("exec"));
        Assert.Empty(host.Sent("kubectl"));
        Assert.Equal("jobs", request.Args.Str("container"));
        Assert.Equal("p-a", request.Args.Str("uid"));
        Assert.Equal(new[] { "/bin/sh", "-l" }, request.Args["command"].Items().Select(item => item.ToString()));
        Assert.True(request.Args["tty"]!.GetValue<bool>());
        host.Send(request.Request, new("result"));
        await Until(() => host.Window.OwnedWindows.Any(w => HasText(w, "Session ended")));
    }

    [AvaloniaFact]
    public async Task LogsDoNotFollowAPreviousContainerOrExposeInternalTransportErrors()
    {
        using var host = new Host();
        host.Reply = message => message.Operation == "logs"
            ? new("error", Error: "private upstream diagnostic")
            : null;
        var window = host.Open("Logs…");
        var output = Assert.Single(Find<TerminalControl>(window));
        Assert.True(output.IsReadOnly);
        Assert.Contains("Log stream failed", output.Snapshot!.VisibleText());
        Assert.DoesNotContain("private upstream diagnostic", output.Snapshot.VisibleText());
        var boxes = Find<CheckBox>(window).ToArray();
        var previous = boxes.Single(c => c.Content?.ToString() == "Previous");
        var follow = boxes.Single(c => c.Content?.ToString() == "Follow");
        previous.IsChecked = true;
        Assert.False(follow.IsEnabled);
        previous.IsChecked = false;
        Assert.True(follow.IsEnabled);
        follow.IsChecked = false;
        Find<NumericUpDown>(window).Single().Value = 1.5m;
        Click(window, "Show logs");
        Assert.True(HasText(window, "whole number"));
        Assert.Single(host.Sent("logs"));
        Find<NumericUpDown>(window).Single().Value = 8;
        host.Reply = null;
        Click(window, "Show logs");
        var next = host.Sent("logs").Last();
        Assert.False(next.Args["follow"]!.GetValue<bool>());
        host.Send(next.Request, new("data", Data: "partial line"u8.ToArray()));
        host.Send(next.Request, new("result"));
        await Until(() => output.Snapshot.VisibleText() == "partial line");
        Assert.Empty(host.Sent("cancel"));
    }

    [AvaloniaFact]
    public async Task TerminalForwardsTextAndResizeThenDetachesOnClose()
    {
        using var host = new Host();
        var window = host.Open("Terminal…");
        var terminal = Find<TerminalControl>(window).Single();
        var request = Assert.Single(host.Sent("exec"));
        Assert.Equal("sh", request.Args["command"]![0]!.GetValue<string>());
        Assert.True(request.Args["tty"]!.GetValue<bool>());
        Assert.False(request.Args["attach"]!.GetValue<bool>());
        host.Send(request.Request, new("data", Data: "connected \u001b[32mok\u001b[0m"u8.ToArray()));
        await Until(() => terminal.Snapshot?.VisibleText().Contains("connected ok") == true);
        terminal.Focus();
        window.KeyTextInput("hello");
        await Until(() => host.Sent("write").Any());
        Assert.Equal("hello", Encoding.UTF8.GetString(Assert.Single(host.Sent("write")).Data!));
        await Until(() => host.Sent("resize").Any());
        Assert.All(host.Sent("resize"), r =>
        {
            Assert.InRange(r.Columns, 2, 400);
            Assert.InRange(r.Rows, 2, 200);
            Assert.Equal(request.Request, r.Request);
        });
        window.Close();
        await Until(() => host.Sent("cancel").Any(r => r.Request == request.Request));
    }

    [AvaloniaFact]
    public async Task AttachRequiresApprovalAndExecNeverRunsAgainstAReplacedContainer()
    {
        using var host = new Host();
        host.Launch("Attach…");
        Answer(host.Window, false);
        Assert.Empty(host.Sent("exec"));
        host.Launch("Attach…");
        Answer(host.Window, true);
        await Until(() => host.Sent("exec").Any());
        var request = Assert.Single(host.Sent("exec"));
        Assert.True(request.Args["attach"]!.GetValue<bool>());
        Assert.False(request.Args.ContainsKey("command"));
        var attached = Assert.Single(host.Window.OwnedWindows);
        host.Send(request.Request, new("result"));
        await Until(() => HasText(attached, "Session ended"));
        attached.Close();

        host.Reply = m => m.Operation == "get"
            ? new WorkspaceFrame("result", JsonNode.Parse(host.Pod.ToJsonString().Replace("old", "new"))) : null;
        var failed = host.Open("Terminal…");
        Assert.True(HasText(failed, "pod or container changed"));
        Assert.Single(host.Sent("exec"));
        failed.Close();
        host.Reply = m => m.Operation == "exec" ? new("error", Error: "Session rejected") : null;
        var denied = host.Open("Terminal…");
        Assert.True(HasText(denied, "Session rejected"));
    }

    [AvaloniaFact]
    public async Task CommandsDistinguishUnknownOutcomesAndInteractiveArguments()
    {
        using var host = new Host();
        host.Reply = m => m.Operation == "command" ? new("result", new JsonObject
            { ["state"] = "unknown", ["truncated"] = true, ["durationMillis"] = 20 }) : null;
        var window = host.Open("Run command…");
        Click(window, "Run command");
        Assert.True(HasText(window, "Choose an executable"));
        Edit(window, "Executable").Text = "/bin/sh";
        Edit(window, "Arguments, one per line").Text = "-l\nfile name";
        Click(window, "Run command");
        Assert.True(HasText(window, "Check the result before retrying"));
        Assert.Contains(Find<TextBox>(window), t => t.Text?.Contains("[Output truncated]") == true);
        Click(window, "Run in terminal…");
        await Until(() => host.Sent("exec").Any());
        var request = Assert.Single(host.Sent("exec"));
        Assert.Equal(new[] { "/bin/sh", "-l", "file name" }, request.Args["command"].Items().Select(node => node.ToString()));
        host.Send(request.Request, new("error", Error: "Container finished"));
        await Until(() => host.Window.OwnedWindows.Any(w => HasText(w, "Container finished")));
    }

    [AvaloniaFact]
    public async Task LogPickerSwitchesFromLiveToPreviousAndFiltersMixedStreams()
    {
        using var host = new Host();
        var workload = host.Target;
        workload["resource"] = "deployments";
        var window = host.Open("Workload logs…", workload);
        var first = Assert.Single(host.Sent("logs"));
        Assert.True(HasText(window, "Partial results"));
        Assert.True(first.Args["follow"]!.GetValue<bool>());
        var output = Assert.Single(Find<TerminalControl>(window));
        var pause = Find<CheckBox>(window).Single(x => x.Content?.ToString() == "Pause display");
        pause.IsChecked = true;
        host.Send(first.Request, new("data", Data: "hello\n"u8.ToArray()));
        await Until(() => host.Sent("next").Count() > 1);
        Click(window, "Latest");
        Assert.False(pause.IsChecked);
        Assert.Contains("hello", output.Snapshot!.VisibleText());
        Click(window, "Stop");
        await Until(() => host.Sent("cancel").Any(r => r.Request == first.Request));
        var picker = Find<ListBox>(window).Single();
        await Until(() => picker.IsEnabled);
        picker.SelectedItems!.Clear();
        Click(window, "Show logs");
        Assert.True(HasText(window, "Choose between"));
        picker.SelectedItems.Add(picker.Items[0]);
        picker.SelectedItems.Add(picker.Items[1]);
        Find<CheckBox>(window).Single(x => x.Content?.ToString() == "Previous").IsChecked = true;
        Find<CheckBox>(window).Single(x => x.Content?.ToString() == "Wrap").IsChecked = true;
        Find<NumericUpDown>(window).Single().Value = 25;
        Click(window, "Show logs");
        var requests = host.Sent("logs").Skip(1).ToArray();
        Assert.Equal(2, requests.Length);
        Assert.All(requests, r =>
        {
            Assert.True(r.Args["previous"]!.GetValue<bool>());
            Assert.False(r.Args["follow"]!.GetValue<bool>());
            Assert.Equal("25", r.Args.Str("tail"));
        });
        host.Send(requests[0].Request, new("data", Data: "INFO: first\nERROR: second\n"u8.ToArray()));
        host.Send(requests[0].Request, new("result"));
        host.Send(requests[1].Request, new("error", Error: "Forbidden"));
        await Until(() => picker.IsEnabled);
        Assert.Contains("Log stream failed", output.Snapshot.VisibleText());
        Assert.Contains("[server / web] INFO: first", output.Snapshot.VisibleText());
        Edit(window, "Filter lines").Text = "error";
        await Until(() => !output.Snapshot.VisibleText().Contains("INFO:"));
        Assert.Contains("ERROR: second", output.Snapshot.VisibleText());
    }

    [AvaloniaFact]
    public async Task ServiceForwardTracksTheActualPortAndRemembersOnlyPortPreferences()
    {
        using var host = new Host();
        var target = host.Target;
        target["resource"] = "services";
        var service = JsonNode.Parse("""{"spec":{"ports":[{"protocol":"UDP","port":53},{"protocol":"TCP","port":443}]}}""")!.AsObject();
        var dialog = host.Open("Port forward…", target, service);
        var remote = Find<NumericUpDown>(dialog).Single(c => c.Minimum == 1);
        var local = Find<NumericUpDown>(dialog).Single(c => c.Minimum == 0);
        Assert.Equal(443m, remote.Value);
        local.Value = 1.5m;
        Click(dialog, "Save and start");
        Assert.True(HasText(dialog, "Enter a remote"));
        local.Value = 0;
        remote.Value = 8443;
        Click(dialog, "Save and start");
        var request = Assert.Single(host.Sent("forward"));
        Assert.Equal("server", request.Args.Str("service"));
        Assert.False(request.Args.ContainsKey("pod"));
        Assert.Equal("p-a", request.Args.Str("uid"));
        Assert.Equal("127.0.0.1:12345", Edit(dialog, "Listening address").Text);
        Assert.False(local.IsEnabled);
        Click(dialog, "Stop");
        await Until(() => local.IsEnabled);
        Assert.True(HasText(dialog, "Forward stopped"));
        Assert.Equal(request.Request, Assert.Single(host.Sent("cancel")).Request);
        Assert.Equal("8443", host.Saved["forwards"]!["demo/services/server"].Str("remote"));
        dialog.Close();
        dialog = host.Open("Port forward…", target, service);
        Assert.Equal(8443m, Find<NumericUpDown>(dialog).Single(c => c.Minimum == 1).Value);
        Click(dialog, "Forget saved ports");
        Assert.Empty(host.Saved["forwards"]!.AsObject());
        host.Reply = r => r.Operation == "forward" ? new("open", Port: 0) : null;
        Click(dialog, "Save and start");
        Assert.True(HasText(dialog, "Unable to open forward"));
    }

    [AvaloniaFact]
    public async Task FilesRequireReviewAndRejectConcurrentEdits()
    {
        using var host = new Host();
        string contents = "alpha";
        host.Reply = message => message.Operation != "files" ? null : message.Args.Str("action") switch
        {
            "list" => new("result", new JsonArray(
                new JsonObject { ["type"] = "f", ["path"] = "//readme" },
                new JsonObject { ["type"] = "d", ["path"] = "//app" })),
            "read" => new("result", new JsonObject { ["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(contents)) }),
            _ => new("result")
        };
        var window = host.Open("Files…");
        var picker = Find<ListBox>(window).Single();
        var editor = Edit(window, "Open a UTF-8 file to edit");
        var name = Edit(window, "New name");
        var location = Edit(window, "Absolute folder path");
        var actions = host.Sent("files");
        bool Sent(string action) => actions.Any(r => r.Args.Str("action") == action);
        Click(window, "Save changes");
        Assert.True(HasText(window, "Open a file first"));
        Click(window, "Open");
        Assert.True(HasText(window, "Select an entry"));
        location.Text = "bad";
        Click(window, "Go");
        Assert.True(HasText(window, "absolute folder path"));
        Click(window, "Refresh");
        picker.SelectedIndex = 0;
        Click(window, "Open");
        Assert.Equal("/app", location.Text);
        Click(window, "Up");
        Assert.Equal("/", location.Text);
        picker.SelectedIndex = 1;
        Click(window, "Open");
        Assert.Equal("alpha", editor.Text);
        editor.Text = "edited";
        Click(window, "Save changes");
        Answer(window, false);
        await Until(() => picker.IsEnabled);
        Assert.False(Sent("write"));
        contents = "modified remotely";
        Click(window, "Save changes");
        Answer(window, true);
        await Until(() => picker.IsEnabled);
        Assert.True(HasText(window, "file has changed"));
        Assert.False(Sent("write"));
        contents = "alpha";
        Click(window, "Save changes");
        Answer(window, true);
        await Until(() => picker.IsEnabled);
        var write = Assert.Single(actions, request => request.Args.Str("action") == "write");
        Assert.Equal("/readme", write.Args.Str("path"));
        Assert.Equal("edited", Encoding.UTF8.GetString(Convert.FromBase64String(write.Args.Str("data"))));
        name.Text = "notes";
        Click(window, "Rename");
        Answer(window, true);
        await Until(() => picker.IsEnabled);
        Assert.Equal("/notes", actions.Single(request => request.Args.Str("action") == "rename").Args.Str("destination"));
        name.Text = "new";
        Click(window, "New folder");
        Answer(window, true);
        await Until(() => picker.IsEnabled);
        Assert.True(Sent("mkdir"));
        foreach (var entry in new[] { (0, "rmdir"), (1, "delete") })
        {
            picker.SelectedIndex = entry.Item1;
            Click(window, "Delete…");
            Answer(window, true);
            await Until(() => picker.IsEnabled);
            Assert.True(Sent(entry.Item2));
        }
        contents = "binary\0file";
        picker.SelectedIndex = 1;
        Click(window, "Open");
        Assert.True(HasText(window, "binary files"));
    }
}
