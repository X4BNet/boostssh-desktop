using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using System.Text.Json.Nodes;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class PodToolPanelTests
{
    internal sealed class Files
    {
        internal string? Open, Save, SuggestedName;
        internal Func<Stream>? OpenWriter { get; init; }
        internal Task<KubeWorkspaceWindow.LocalFile?> Select(Window owner, string title, string? suggested)
        {
            SuggestedName = suggested;
            var path = suggested == null ? Open : Save;
            return Task.FromResult<KubeWorkspaceWindow.LocalFile?>(path == null ? null : new(Path.GetFileName(path),
                Path.IsPathFullyQualified(path) ? path : null,
                () => Task.FromResult<Stream>(File.OpenRead(path)),
                () => Task.FromResult(OpenWriter?.Invoke() ?? File.OpenWrite(path))));
        }
    }

    private static WorkspaceFrame? DirectoryContents(WorkspaceMessage msg)
    {
        if (msg.Operation != "files") return null;
        return msg.Args.Str("action") switch
        {
            "list" => new("result", new JsonArray(
                new JsonObject { ["type"] = "d", ["path"] = "/var/app" },
                new JsonObject { ["type"] = "f", ["path"] = "/var/app/notes.txt" })),
            "read" => new("result", new JsonObject { ["data"] = Convert.ToBase64String("Hello!"u8) }),
            _ => new("result")
        };
    }

    [AvaloniaFact]
    public async Task PickerCancellationReviewAndStreamingUseOnlyTheChosenLocalFile()
    {
        using var folder = new TestFolder();
        var files = new Files();
        using var host = new Host(files) { Reply = DirectoryContents };
        var window = host.Open("Files…");
        var list = Find<ListBox>(window).Single();
        Click(window, "Upload…");
        Assert.Empty(host.Sent("upload"));
        string local = Path.Combine(folder.Root, "hello.txt");
        byte[] body = Enumerable.Range(0, ClusterProtocol.ChunkSize + 7).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(local, body);
        files.Open = local;
        Click(window, "Upload…");
        Answer(window, false);
        await Until(() => list.IsEnabled);
        Assert.Empty(host.Sent("upload"));
        list.SelectedIndex = 0;
        Click(window, "Open");
        Click(window, "Upload…");
        Answer(window, true);
        await Until(() => host.Sent("eof").Any());
        var upload = Assert.Single(host.Sent("upload"));
        Assert.Equal("/var/app/hello.txt", upload.Args.Str("path"));
        Assert.Equal("web", upload.Args.Str("container"));
        Assert.Equal(body, host.Sent("write").SelectMany(m => m.Data!).ToArray());
        host.Send(upload.Request, new("result"));
        await Until(() => HasText(window, "Upload complete"));

        list.SelectedIndex = 0;
        Click(window, "Download…");
        Assert.True(HasText(window, "Select a file"));
        list.SelectedIndex = 1;
        Click(window, "Download…");
        Assert.Empty(host.Sent("download"));
        Assert.Equal("notes.txt", files.SuggestedName);
        files.Save = "remote-only";
        Click(window, "Download…");
        Assert.True(HasText(window, "local destination"));
        files.Save = local;
        Click(window, "Download…");
        var download = Assert.Single(host.Sent("download"));
        Assert.Equal("/var/app/notes.txt", download.Args.Str("path"));
        host.Send(download.Request, new("data", Data: "partial"u8.ToArray()));
        Click(window, "Cancel");
        await Until(() => list.IsEnabled);
        Assert.Equal(body, File.ReadAllBytes(local));
        Assert.Empty(Directory.GetFiles(folder.Root, "*.part"));
        Assert.Contains(host.Sent("cancel"), m => m.Request == download.Request);
        Click(window, "Download…");
        var again = host.Sent("download").Last();
        host.Send(again.Request, new("data", Data: "done"u8.ToArray()));
        host.Send(again.Request, new("result"));
        await Until(() => HasText(window, "Download complete"));
        Assert.Equal("done", File.ReadAllText(local));
        Assert.Empty(Directory.GetFiles(folder.Root, "*.part"));
    }

    [AvaloniaFact]
    public async Task FailedUploadDoesNotClaimCompletionOrLeaveControlsDisabled()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Root, "empty");
        File.WriteAllText(path, "");
        using var host = new Host(new Files { Open = path }) { Reply = DirectoryContents };
        var window = host.Open("Files…");
        var list = Find<ListBox>(window).Single();
        Click(window, "Upload…");
        Answer(window, true);
        await Until(() => host.Sent("eof").Any());
        Assert.False(list.IsEnabled);
        Assert.Empty(host.Sent("write"));
        host.Send(Assert.Single(host.Sent("upload")).Request, new("error", Error: "Commit failed"));
        await Until(() => list.IsEnabled);
        Assert.True(HasText(window, "Commit failed"));
        Assert.False(HasText(window, "Upload complete"));
        Assert.Single(host.Sent("files"));
        host.Reply = msg => msg.Operation == "upload" ? new("error", Error: "Write refused") : DirectoryContents(msg);
        Click(window, "Upload…");
        Answer(window, true);
        await Until(() => list.IsEnabled);
        Assert.True(HasText(window, "Write refused"));
        Assert.Single(host.Sent("eof"));
    }

    [AvaloniaFact]
    public async Task EmptyPathAndNameAreRefusedAndClearingTextSavesAnEmptyFileOnlyAfterReview()
    {
        using var host = new Host { Reply = DirectoryContents };
        var window = host.Open("Files…");
        var list = Find<ListBox>(window).Single();
        Edit(window, "Absolute folder path").Text = null;
        Click(window, "Go");
        Assert.True(HasText(window, "absolute folder path"));
        Edit(window, "New name").Text = null;
        list.SelectedIndex = 1;
        foreach (string action in new[] { "Rename", "New folder" })
        {
            Click(window, action);
            Assert.True(HasText(window, "file or folder name"));
        }
        Assert.Throws<InvalidDataException>(() => KubeWorkspaceWindow.ContainerPath("/", ".."));
        Assert.Empty(window.OwnedWindows);
        Click(window, "Open");
        Edit(window, "Open a UTF-8 file to edit").Text = null;
        Click(window, "Save changes");
        Assert.DoesNotContain(host.Sent("files"), r => r.Args.Str("action") == "write");
        Answer(window, true);
        await Until(() => list.IsEnabled);
        var write = Assert.Single(host.Sent("files"), r => r.Args.Str("action") == "write");
        Assert.Equal("", write.Args["data"]!.GetValue<string>());
    }

    [AvaloniaFact]
    public async Task RenamingAnAncestorKeepsUnsavedEditsBoundToTheMovedFile()
    {
        using var host = new Host { Reply = DirectoryContents };
        var window = host.Open("Files…");
        var list = Find<ListBox>(window).Single();
        var editor = Edit(window, "Open a UTF-8 file to edit");
        list.SelectedIndex = 0;
        Click(window, "Open");
        list.SelectedIndex = 1;
        Click(window, "Open");
        editor.Text = "draft";
        Click(window, "Up");
        list.SelectedIndex = 0;
        Edit(window, "New name").Text = "moved";
        Click(window, "Rename");
        Answer(window, true);
        await Until(() => list.IsEnabled);
        Assert.Equal("draft", editor.Text);
        Click(window, "Save changes");
        Answer(window, true);
        await Until(() => list.IsEnabled);
        var write = Assert.Single(host.Sent("files"), m => m.Args.Str("action") == "write");
        Assert.Equal("/var/moved/notes.txt", write.Args.Str("path"));
    }

    [AvaloniaFact]
    public async Task AReadReplyMissingDataCannotAuthorizeOverwritingAnEmptyFile()
    {
        using var host = new Host { Reply = msg => msg.Args.Str("action") == "read"
            ? new("result", new JsonObject { ["data"] = "" }) : DirectoryContents(msg) };
        var window = host.Open("Files…");
        var list = Find<ListBox>(window).Single();
        list.SelectedIndex = 1;
        Click(window, "Open");
        var editor = Edit(window, "Open a UTF-8 file to edit");
        Assert.True(editor.IsEnabled);
        editor.Text = "draft";
        host.Reply = msg => msg.Args.Str("action") == "read" ? new("result", new JsonObject()) : DirectoryContents(msg);
        Click(window, "Save changes");
        Answer(window, true);
        await Until(() => list.IsEnabled);
        Assert.DoesNotContain(host.Sent("files"), m => m.Args.Str("action") == "write");
        Assert.Equal("draft", editor.Text);
    }

    [AvaloniaFact]
    public async Task EditorDiscardsOnlyAfterApprovalAndRemovesDeletedContent()
    {
        using var host = new Host { Reply = DirectoryContents };
        var window = host.Open("Files…");
        var list = Find<ListBox>(window).Single();
        var editor = Edit(window, "Open a UTF-8 file to edit");
        var name = Edit(window, "New name");
        list.SelectedIndex = 0;
        Click(window, "Open");
        Click(window, "Up");
        Assert.Equal("/var", Edit(window, "Absolute folder path").Text);
        list.SelectedIndex = 1;
        Click(window, "Open");
        editor.Text = "local changes";
        Click(window, "Open");
        Answer(window, false);
        await Until(() => list.IsEnabled);
        Assert.Equal("local changes", editor.Text);
        Click(window, "Open");
        Answer(window, true);
        await Until(() => list.IsEnabled);
        Assert.Equal("Hello!", editor.Text);
        name.Text = "keep";
        foreach (string action in new[] { "New folder", "Rename", "Delete…" })
        {
            Click(window, action);
            Answer(window, false);
            await Until(() => list.IsEnabled);
        }
        Assert.All(host.Sent("files"), m => Assert.Contains(m.Args.Str("action"), new[] { "list", "read" }));
        Click(window, "Delete…");
        Answer(window, true);
        await Until(() => list.IsEnabled);
        Assert.Empty(editor.Text!);
        Assert.False(editor.IsEnabled);
        Assert.True(HasText(window, "No file open"));
        host.Reply = m => m.Operation == "files" && m.Args.Str("action") == "read"
            ? new("result", new JsonObject { ["data"] = "/w==" }) : DirectoryContents(m);
        list.SelectedIndex = 1;
        Click(window, "Open");
        Assert.True(HasText(window, "not UTF-8"));
    }

    [AvaloniaFact]
    public async Task LogExportWritesOnlyVisibleLinesAndTruncatesAnExistingFile()
    {
        using var folder = new TestFolder();
        var files = new Files();
        using var host = new Host(files);
        var window = host.Open("Logs…");
        var request = Assert.Single(host.Sent("logs"));
        host.Send(request.Request, new("data", Data: "hidden\nvisible 🙂\nextra\n"u8.ToArray()));
        host.Send(request.Request, new("result"));
        await Until(() => Find<ListBox>(window).Single().IsEnabled);
        Edit(window, "Filter lines").Text = "Visible";
        var terminal = Assert.Single(Find<TerminalView.TerminalControl>(window));
        await Until(() => terminal.Snapshot!.VisibleText() == "visible 🙂");
        Click(window, "Export visible lines…");
        Assert.Equal("container.log", files.SuggestedName);
        var local = Path.Combine(folder.Root, "out.log");
        File.WriteAllText(local, new string('x', 200));
        files.Save = local;
        Click(window, "Export visible lines…");
        await Until(() => HasText(window, "Log saved"));
        Assert.Equal("visible 🙂", File.ReadAllText(local));
    }
}
