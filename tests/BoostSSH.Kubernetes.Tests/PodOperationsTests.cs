using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless;
using Avalonia.Input;

namespace BoostSSH.Kubernetes.Tests;

public sealed class PodOperationsTests
{
    private sealed class Fixture(Func<WorkspaceMessage, WorkspaceFrame> process) : IKubeProfiles
    {
        internal readonly List<WorkspaceMessage> Requests = new();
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
            Requests.Add(message);
            return Task.FromResult(process(message));
        }
    }

    private const string PodJson = """
        {"metadata":{"uid":"uid1","name":"test","namespace":"demo"},
         "spec":{"containers":[{"name":"web"}],"initContainers":[{"name":"init"}],"ephemeralContainers":[{"name":"debug"}]},
         "status":{"containerStatuses":[{"containerID":"instance","restartCount":0,"name":"web"}]}}
        """;
    private static PodContainer Pod() => PodContainer.From(JsonNode.Parse(PodJson)!).First();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BinaryRoundTripReassemblesChunksAndDoesNotOverwriteAnUnreviewedDestination()
    {
        using var folder = new TestFolder();
        string destination = Path.Combine(folder.Root, "binary sample.bin");
        byte[] original = new byte[ClusterProtocol.ChunkSize * 3 + 213];
        new Random(27).NextBytes(original);
        var uploaded = new List<byte[]>();
        var frames = new Queue<WorkspaceFrame>();
        var fixture = new Fixture(request =>
        {
            switch (request.Operation)
            {
                case "upload": return new("open");
                case "write": uploaded.Add(request.Data!); return new("ok");
                case "eof": frames.Enqueue(new("result")); return new("ok");
                case "download":
                    foreach (var chunk in uploaded) frames.Enqueue(new("data", Data: chunk));
                    frames.Enqueue(new("result"));
                    return new("open");
                case "next": return frames.Dequeue();
                default: return new("ok");
            }
        });
        var client = new WorkspaceClient(fixture, Guid.NewGuid());
        using var source = new MemoryStream(original);
        await using (var upload = client.Start("upload", Pod().Args()))
            await ContainerTransfer.Send(upload, source, _ => { }, Ct);
        var progress = new List<long>();
        await using (var download = client.Start("download", Pod().Args()))
            await ContainerTransfer.Receive(download, destination, false, progress.Add, Ct);
        Assert.Equal(original, await File.ReadAllBytesAsync(destination, Ct));
        Assert.Equal(4, progress.Count);
        Assert.Equal(original.Length, progress[^1]);
        await File.WriteAllTextAsync(destination, "changed locally", Ct);
        await using (var download = client.Start("download", Pod().Args()))
            await Assert.ThrowsAsync<IOException>(() =>
                ContainerTransfer.Receive(download, destination, false, _ => { }, Ct));
        Assert.Equal("changed locally", await File.ReadAllTextAsync(destination, Ct));
        Assert.Single(Directory.EnumerateFiles(folder.Root));
    }

    [Theory]
    [InlineData("closed", 0)]
    [InlineData("write", 0)]
    [InlineData("eof", 1)]
    [InlineData("next", 1)]
    public async Task UploadRequiresSuccessfulOpenWriteAndFinalCommit(string failure, int expectedEof)
    {
        var fixture = new Fixture(request =>
        {
            if (failure == "closed" && request.Operation == "upload") return new("result");
            if (failure == "next" && request.Operation == failure) return new("data");
            if (request.Operation == failure) return new("error", Error: "Transfer interrupted");
            return new(request.Operation == "upload" ? "open" : "ok");
        });
        var client = new WorkspaceClient(fixture, Guid.NewGuid());
        using var source = new MemoryStream("test"u8.ToArray());
        await using (var upload = client.Start("upload", Pod().Args()))
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ContainerTransfer.Send(upload, source, _ => { }, Ct));
        Assert.Equal(expectedEof, fixture.Requests.Count(r => r.Operation == "eof"));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void ConsoleCompletesAndRecallsReadOnlyCommandsWithoutSendingShellInput()
    {
        var fixture = new Fixture(request => request.Operation == "kubectl"
            ? new("result", JsonValue.Create("fixture-ready"))
            : new("result", new JsonObject()));
        var window = new KubeWorkspaceWindow(new(fixture, Guid.NewGuid()), new(Guid.NewGuid(), "cluster", "ctx", "demo", "Auto"),
            "https://unit.invalid", "Direct");
        window.Show();
        try
        {
            var open = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "kubectl…");
            open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var dialog = Assert.Single(window.OwnedWindows);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var control = dialog.GetVisualDescendants().OfType<BoostSSH.TerminalView.TerminalControl>().Single();
            control.Focus();
            void Press(Key key) => dialog.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
            dialog.KeyTextInput("get po");
            Press(Key.Tab);
            Press(Key.Enter);
            Assert.Contains("fixture-ready", control.Snapshot!.VisibleText());
            var req = Assert.Single(fixture.Requests, request => request.Operation == "kubectl");
            Assert.Equal("get pods", req.Args.Str("line"));
            Assert.Equal("demo", req.Args.Str("namespace"));
            Press(Key.Up);
            Press(Key.Enter);
            dialog.KeyTextInput("config view");
            Press(Key.Enter);
            dialog.KeyTextInput("get pods\rget nodes");
            Assert.Equal(2, fixture.Requests.Count(message => message.Operation == "kubectl"));
            Assert.Contains("Unsupported", control.Snapshot!.VisibleText());
            dialog.Close();
        }
        finally { window.Close(); }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void ContainerToolsUseTheCurrentPodAndSurfaceCommandAndFileResults()
    {
        var replies = new Queue<WorkspaceFrame>();
        var fixture = new Fixture(request =>
        {
            if (request.Operation is "logs" or "exec" or "forward")
            {
                if (request.Operation != "forward") replies.Enqueue(new("data", Data: "sample output\n"u8.ToArray()));
                replies.Enqueue(new("result"));
                return new("open", Port: 31337);
            }
            if (request.Operation == "next") return replies.Dequeue();
            return new("result", request.Operation switch
            {
                "get" => JsonNode.Parse(PodJson)!,
                "command" => new JsonObject { ["stdout"] = "done", ["stderr"] = "warning", ["exitCode"] = 2, ["state"] = "completed" },
                "files" when request.Args.Str("action") == "list" => new JsonArray(new JsonObject { ["path"] = "//sample", ["type"] = "f" }),
                "files" => new JsonObject { ["data"] = Convert.ToBase64String("file text"u8) },
                _ => new JsonObject()
            });
        });
        var window = new KubeWorkspaceWindow(new(fixture, Guid.NewGuid()), new(Guid.NewGuid(), "cluster", "ctx", "demo", "Auto"),
            "https://unit.invalid", "Direct");
        window.Show();
        static void Click(IEnumerable<Button> controls, string label)
        {
            var button = controls.Single(c => c.Content?.ToString() == label);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }

        try
        {
            var bar = Assert.IsType<WrapPanel>(window.PodTools(Pod().Target(), JsonNode.Parse(PodJson)!.AsObject()));
            Window Open(string label)
            {
                Click(bar.Children.OfType<Button>(), label);
                return Assert.Single(window.OwnedWindows);
            }
            var dialog = Open("Run command…");
            var controls = dialog.GetVisualDescendants().OfType<TextBox>().ToArray();
            controls.Single(c => c.PlaceholderText == "Executable").Text = "test";
            Click(dialog.GetVisualDescendants().OfType<Button>(), "Run command");
            var output = controls.Single(c => c.IsReadOnly).Text;
            Assert.Contains("done", output);
            Assert.Contains("warning", output);
            Assert.Contains(fixture.Requests, r => r.Operation == "command" && r.Args.Str("container") == "web");
            dialog.Close();
            dialog = Open("Files…");
            var files = dialog.GetVisualDescendants().OfType<ListBox>().Single();
            files.SelectedIndex = 0;
            Click(dialog.GetVisualDescendants().OfType<Button>(), "Open");
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBox>(), control => control.Text == "file text");
            Assert.Contains(fixture.Requests, r => r.Operation == "files" && r.Args.Str("path") == "/sample");
            dialog.Close();
            dialog = Open("Logs…");
            var logs = Assert.Single(dialog.GetVisualDescendants().OfType<TerminalView.TerminalControl>());
            Assert.True(logs.IsReadOnly);
            Assert.Contains("sample output", logs.Snapshot!.VisibleText());
            dialog.Close();
            dialog = Open("Port forward…");
            dialog.GetVisualDescendants().OfType<NumericUpDown>().Single(c => c.Minimum == 1).Value = 8080;
            Click(dialog.GetVisualDescendants().OfType<Button>(), "Save and start");
            Assert.Contains(fixture.Requests, r => r.Operation == "forward" && r.Args.Str("pod") == "test" && r.Args.Str("remotePort") == "8080");
            dialog.Close();
            Assert.False(window.PodTools(new() { ["resource"] = "nodes" }, new()).IsVisible);
            Assert.True(window.PodTools(new() { ["resource"] = "services" }, new()).IsVisible);
        }
        finally { window.Close(); }
    }


    [Fact]
    public async Task PodIdentityAndContainerRestartAreRecheckedBeforeChanges()
    {
        var data = JsonNode.Parse(PodJson)!;
        var pod = Pod();
        Assert.Equal(new[] { "web", "init", "debug" }, PodContainer.From(data).Select(c => c.Name));
        Assert.Empty(PodContainer.From(new JsonObject()));
        Assert.Equal("test / web", pod.ToString());
        var fixture = new Fixture(request =>
        {
            Assert.Equal("get", request.Operation);
            Assert.Equal("test", request.Args.Str("name"));
            Assert.Equal("pods", request.Args.Str("resource"));
            return new("result", data);
        });
        var client = new WorkspaceClient(fixture, Guid.NewGuid());
        await pod.Check(client, Ct);
        data["status"]!["containerStatuses"]![0]!["restartCount"] = 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => pod.Check(client, Ct));
        data["status"]!["containerStatuses"]![0]!["restartCount"] = 0;
        data["metadata"]!["uid"] = "uid2";
        await Assert.ThrowsAsync<InvalidDataException>(() => pod.Check(client, Ct));
    }

    [Fact]
    public void NonInteractiveArgumentsAreLiteralAndAttachDoesNotLaunchACommand()
    {
        var pod = Pod();
        var attach = pod.Execution("", "", true, true);
        Assert.True(attach["tty"]!.GetValue<bool>());
        Assert.True(attach["attach"]!.GetValue<bool>());
        Assert.False(attach.ContainsKey("command"));
        Assert.Equal("uid1", attach.Str("uid"));
        Assert.Equal("web", attach.Str("container"));
        var run = pod.Execution("program", "a b\r\nliteral *", false, false);
        Assert.Equal(new[] { "program", "a b", "literal *" }, run["command"].Items().Select(node => node.ToString()));
        Assert.Single(pod.Execution("sh", "", false, true)["command"].Items());
        Assert.Throws<InvalidDataException>(() => pod.Execution("", "arg", false, false));
        Assert.False(pod.Logs(1, true, true, true)["follow"]!.GetValue<bool>());
        Assert.True(pod.Logs(10000, true, false, false)["follow"]!.GetValue<bool>());
        Assert.False(pod.Logs(100, false, false, false)["follow"]!.GetValue<bool>());
        foreach (int count in new[] { 0, 10001 }) Assert.Throws<InvalidDataException>(() => pod.Logs(count, true, false, false));
    }

    [Fact]
    public void LogDecodersSurviveInterleavedStreamsSplitUtf8AndSplitAnsi()
    {
        var history = new LogHistory();
        var a = new LogSource(history, "a ");
        var b = new LogSource(history, "b ");
        var data = Encoding.UTF8.GetBytes("🙂\e[32mgreen\e[0m\r\nlast");
        a.Feed(data.AsSpan(0, 2));
        b.Feed("hello\n"u8);
        a.Feed(data.AsSpan(2, 4));
        a.Feed(data.AsSpan(6), true);
        b.Feed([], true);
        Assert.Equal(string.Join(Environment.NewLine, "b hello", "a 🙂green", "a last"), history.Text(""));
        Assert.Equal("a 🙂green", history.Text("GREEN"));
        Assert.Equal(3, history.Revision);
        Assert.Equal(0, history.Dropped);
    }

    [Fact]
    public void LogBuffersBoundVeryLongLinesAndEvictOldestEntries()
    {
        var history = new LogHistory(10, 2);
        history.Append("abc");
        history.Append("def");
        history.Append("ghi");
        Assert.Equal(1, history.Dropped);
        history.Append("this-is-longer-than-ten");
        Assert.Equal("r-than-ten", history.Text(""));
        Assert.Equal(3, history.Dropped);
        new LogSource(history, "x").Feed(Encoding.UTF8.GetBytes(new string('a', 50000)), true);
        Assert.Equal("aaaaaaaaaa", history.Text(""));
    }

    [Fact]
    public async Task UploadChunksAndOnlyCommitsOnExplicitEof()
    {
        var data = new byte[ClusterProtocol.ChunkSize + 42];
        Random.Shared.NextBytes(data);
        using var local = new MemoryStream(data);
        var fixture = new Fixture(request => new(request.Operation switch { "upload" => "open", "next" => "result", _ => "ok" }));
        var client = new WorkspaceClient(fixture, Guid.NewGuid());
        long transferred = 0;
        await using (var stream = client.Start("upload", Pod().Args()))
            await ContainerTransfer.Send(stream, local, size => transferred = size, Ct);
        Assert.Equal(data.Length, transferred);
        Assert.Equal(new[] { "upload", "write", "write", "eof", "next" }, fixture.Requests.Select(x => x.Operation));
        Assert.Equal(data, fixture.Requests.SelectMany(message => message.Data ?? []).ToArray());
    }

    [Fact]
    public async Task CancelledUploadDoesNotSendEof()
    {
        using var local = new MemoryStream(new byte[8192]);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var fixture = new Fixture(request => new(request.Operation == "upload" ? "open" : "ok"));
        var client = new WorkspaceClient(fixture, Guid.NewGuid());
        await using (var stream = client.Start("upload", Pod().Args()))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ContainerTransfer.Send(stream, local, _ => stop.Cancel(), stop.Token));
        Assert.Equal(new[] { "upload", "write", "cancel" }, fixture.Requests.Select(m => m.Operation));
    }

    [Theory]
    [InlineData("result", null, false)]
    [InlineData("error", "Changed", false)]
    [InlineData("error", null, false)]
    [InlineData("unexpected", null, false)]
    [InlineData("unexpected", null, true)]
    public async Task DownloadsReplaceTheDestinationOnlyAfterRemoteSuccess(string end, string? error, bool hasData)
    {
        using var folder = new TestFolder();
        string path = Path.Combine(folder.Root, "download.bin");
        await File.WriteAllTextAsync(path, "original", Ct);
        var frames = new Queue<WorkspaceFrame>([new("open"), new("data", Data: "new"u8.ToArray()),
            new(end, Data: hasData ? [42] : null, Error: error), new("result")]);
        var fixture = new Fixture(request => request.Operation == "cancel" ? new("ok") : frames.Dequeue());
        var client = new WorkspaceClient(fixture, Guid.NewGuid());
        await using var stream = client.Start("download", Pod().Args());
        var receive = ContainerTransfer.Receive(stream, path, true, received => Assert.Equal(3L, received), Ct);
        if (end == "result") await receive;
        else await Assert.ThrowsAsync<InvalidDataException>(() => receive);
        Assert.Equal(end == "result" ? "new" : "original", await File.ReadAllTextAsync(path, Ct));
        Assert.Single(Directory.EnumerateFiles(folder.Root));
    }

    [Fact]
    public void RemoteFileActionsRequireAnAbsoluteDirectoryAndOneLeaf()
    {
        Assert.Equal("/app/test file", KubeWorkspaceWindow.ContainerPath("/app/", "test file"));
        Assert.Equal("/test", KubeWorkspaceWindow.ContainerPath("/", "test"));
        Assert.Throws<InvalidDataException>(() => KubeWorkspaceWindow.ContainerPath("relative", "test"));
        foreach (var name in new[] { "", ".", "..", "dir/file", "\nfile" })
            Assert.Throws<InvalidDataException>(() => KubeWorkspaceWindow.ContainerPath("/app", name));
    }
}
