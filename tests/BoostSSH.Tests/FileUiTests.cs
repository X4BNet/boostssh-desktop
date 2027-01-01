using System.Diagnostics;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Terminal;
using BoostSSH.Transport;

namespace BoostSSH.Tests;

/// <summary>Drive the file and forwarding dialogs against synthetic replies via the normal session pipe.</summary>
public sealed class FileUiTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly WindowTests.Desktop desktop = new();
        internal readonly Session Session;
        internal Window Dialog => Assert.Single(Session.Window.OwnedWindows);
        internal string LocalPath => Path.Combine(desktop.Folder, "test file.txt");
        internal readonly Queue<string?> SelectedPaths = [];
        internal string? SuggestedName;

        internal Fixture() => Session = desktop.Add("fixture");

        internal void Browse()
        {
            FileActions.Browse(Session, hint =>
            {
                SuggestedName = hint;
                return Task.FromResult(SelectedPaths.Dequeue());
            });
            Pump();
        }

        internal string? Status(string name) => Find<TextBlock>(Dialog, name).Text;
        internal ListBox Entries => Find<ListBox>(Dialog, "RemoteFiles");
        internal TextBox PathField => Find<TextBox>(Dialog, "RemotePath");
        internal void Click(string action) => FileUiTests.Click(Dialog, action);

        internal async Task<Packet> Request(Op kind)
        {
            var query = await desktop.Read(kind);
            Assert.Equal(Session.Id, query.Id);
            Assert.NotEqual(Guid.Empty, query.Request);
            return query;
        }

        internal void Reply(Packet request, object? data = null, string? text = null, bool failed = false)
        {
            byte[]? bytes = data == null ? null : JsonSerializer.SerializeToUtf8Bytes(data);
            Session.Complete(new(Op.Result, Session.Id, text, bytes, A: failed ? -1 : 0, Request: request.Request));
        }

        internal async Task Listing(string expected, params SshFileEntry[] entries)
        {
            var query = await Request(Op.Files);
            Assert.Equal(expected, query.Text);
            Assert.False(PathField.IsEffectivelyEnabled);
            Reply(query, entries);
            await Until(() => PathField.IsEffectivelyEnabled);
            Assert.Equal(expected, PathField.Text);
        }

        internal async Task Ports(params int[] ports)
        {
            var listing = await Request(Op.ListForwards);
            Reply(listing, ports);
            var items = Find<ListBox>(Dialog, "ForwardList");
            await Until(() => items.IsEffectivelyEnabled);
            Assert.Equal(ports, items.Items.Cast<int>());
        }

        public void Dispose()
        {
            foreach (var dialog in Session.Window.OwnedWindows.ToArray()) dialog.Close();
            desktop.Dispose();
        }
    }

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == id);

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, string id)
    {
        Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static async Task Until(Func<bool> ready)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), "Timed out while waiting for a session response.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
            Pump();
        }
    }

    [Fact]
    public void RemotePathJoinRejectsTraversalAndNewPaths()
    {
        foreach (string invalid in new[] { "", ".", "..", "nested/file", "name\0" })
            Assert.Throws<InvalidDataException>(() => FileActions.Join("/work", invalid));
        Assert.Equal("/example", FileActions.Join("/", "example"));
        Assert.Equal("/work/new file", FileActions.Join("/work///", "new file"));
        Assert.Equal("./α", FileActions.Join(".", "α"));
    }

    [AvaloniaFact]
    public async Task FilesOpenAtShellDirectoryAndSortFoldersBeforeFiles()
    {
        using var f = new Fixture();
        using var terminal = new TerminalEngine();
        terminal.Feed("\e]7;file://fixture/work/my%20files/\a"u8);
        f.Session.View.Snapshot = terminal.Snapshot();
        TerminalMenu.Invoke(f.Session.Window, "Files");
        await f.Listing("/work/my files/",
            new("abc.txt", false, 17, null), new(".", true, null, null), new("..", true, null, null),
            new("folder", true, null, null), new("link", false, null, null));
        Assert.True(f.Dialog.CanResize && f.Dialog.CanMaximize);
        Assert.Equal("3 items", f.Status("RemoteStatus"));
        Pump();
        var rows = f.Entries.Items.Cast<ListBoxItem>().ToArray();
        Assert.Equal(new[] { "folder/", "abc.txt, 17 B", "link" }, rows.Select(AutomationProperties.GetName));
        Assert.Contains(rows[1].GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "abc.txt");
        Assert.Contains(rows[1].GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "17 B");
        f.Click("Download");
        Assert.Equal("Select a file or folder.", f.Status("RemoteStatus"));
        f.Entries.SelectedIndex = 0;
        f.Click("Download");
        await f.Listing("/work/my files/folder");
        Assert.Empty(f.Entries.Items);
        f.Click("Up");
        await f.Listing("/work/my files/folder/..");
        f.PathField.Text = "/";
        f.Click("Browse");
        await f.Listing("/");
        f.PathField.Text = null;
        f.Click("Browse");
        await f.Listing(".");
        f.Click("Close");
        Assert.Empty(f.Session.Window.OwnedWindows);
    }

    [AvaloniaFact]
    public async Task ClearedDirectoryUsesTheRemoteWorkingDirectory()
    {
        using var f = new Fixture();
        f.Browse();
        await f.Listing(".");
        f.PathField.Text = "";
        f.Click("Browse");
        await f.Listing(".", new SshFileEntry("child", true, null, null));
        f.Entries.SelectedIndex = 0;
        f.Click("Download");
        await f.Listing("./child");
    }

    [AvaloniaFact]
    public async Task EnterOpensTheTypedDirectoryOrSelectedFolderAndEscapeCanClose()
    {
        using var f = new Fixture();
        f.Browse();
        await f.Listing(".");
        Assert.Equal("Directory", Assert.IsType<TextBlock>(AutomationProperties.GetLabeledBy(f.PathField)).Text);
        Assert.True(Find<Button>(f.Dialog, "Close").IsCancel);
        f.PathField.Text = "/work";
        f.PathField.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await f.Listing("/work", new SshFileEntry("folder", true, null, null));
        f.Entries.SelectedIndex = 0;
        f.Entries.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await f.Listing("/work/folder");
    }

    [AvaloniaFact]
    public async Task UnavailableHeadlessPickersDoNotStartATransfer()
    {
        using var f = new Fixture();
        TerminalMenu.Invoke(f.Session.Window, "Files");
        await f.Listing(".", new SshFileEntry("data.bin", false, 1234, null));
        Assert.False(f.Dialog.StorageProvider.CanOpen);
        Assert.False(f.Dialog.StorageProvider.CanSave);
        f.Entries.SelectedIndex = 0;
        f.Click("Download");
        await Until(() => f.PathField.IsEffectivelyEnabled);
        Assert.NotEqual("Working…", f.Status("RemoteStatus"));
        f.Click("Upload");
        await Until(() => f.PathField.IsEffectivelyEnabled);
        Assert.NotEqual("Working…", f.Status("RemoteStatus"));
        Assert.Empty(f.Dialog.OwnedWindows);
    }

    [AvaloniaFact]
    public async Task DownloadCancellationFailureAndSuccessUseTheLastLoadedDirectory()
    {
        using var f = new Fixture();
        f.Browse();
        await f.Listing(".", new SshFileEntry("data.bin", false, 23, null));
        f.PathField.Text = "/not-loaded";
        f.Entries.SelectedIndex = 0;
        f.SelectedPaths.Enqueue(null);
        f.Click("Download");
        Assert.Equal("data.bin", f.SuggestedName);
        Assert.Equal("", f.Status("RemoteStatus"));
        f.SelectedPaths.Enqueue(f.LocalPath);
        f.Click("Download");
        var request = await f.Request(Op.Download);
        var transfer = JsonSerializer.Deserialize<FileTransfer>(request.Data!);
        Assert.Equal(new FileTransfer(f.LocalPath, "./data.bin"), transfer);
        f.Reply(request, text: "Destination exists", failed: true);
        await Until(() => f.Status("RemoteStatus") == "Destination exists");
        Assert.True(f.PathField.IsEffectivelyEnabled);
        f.SelectedPaths.Enqueue(f.LocalPath);
        f.Click("Download");
        f.Reply(await f.Request(Op.Download), text: "Completed");
        await Until(() => f.Status("RemoteStatus") == "Completed");
        Assert.False(File.Exists(f.LocalPath));
    }

    [AvaloniaFact]
    public async Task UploadRequiresConfirmationAndRefreshesOnlyAfterSuccess()
    {
        using var f = new Fixture();
        f.Browse();
        await f.Listing(".");
        f.SelectedPaths.Enqueue(null);
        f.Click("Upload");
        Assert.Null(f.SuggestedName);
        Assert.Equal("", f.Status("RemoteStatus"));
        f.SelectedPaths.Enqueue(f.LocalPath);
        f.Click("Upload");
        Click(Assert.Single(f.Dialog.OwnedWindows), "Cancel");
        await Until(() => f.PathField.IsEffectivelyEnabled);
        Assert.Equal("", f.Status("RemoteStatus"));
        f.SelectedPaths.Enqueue(f.LocalPath);
        f.Click("Upload");
        var confirm = Assert.Single(f.Dialog.OwnedWindows);
        Assert.Equal("Confirm upload", confirm.Title);
        Click(confirm, "Upload");
        var upload = await f.Request(Op.Upload);
        Assert.Equal(new FileTransfer(f.LocalPath, "./test file.txt"),
            JsonSerializer.Deserialize<FileTransfer>(upload.Data!));
        f.Reply(upload, text: "Uploaded");
        await f.Listing(".", new SshFileEntry("test file.txt", false, 42, null));
        Assert.Single(f.Entries.Items);
    }

    [AvaloniaFact]
    public async Task ForwardDialogValidatesPortAndSendsStartAndStopRequests()
    {
        using var f = new Fixture();
        TerminalMenu.Invoke(f.Session.Window, "Ports");
        await f.Ports();
        var local = Find<TextBox>(f.Dialog, "LocalPort");
        var target = Find<TextBox>(f.Dialog, "Destination");
        Assert.False(Find<Button>(f.Dialog, "StopForward").IsEnabled);
        Assert.Equal("Local port", Assert.IsType<TextBlock>(AutomationProperties.GetLabeledBy(local)).Text);
        Assert.Equal("Destination", Assert.IsType<TextBlock>(AutomationProperties.GetLabeledBy(target)).Text);
        f.Click("StopForward");
        foreach (var invalid in new[] { "x", "-1", "65536" })
        {
            local.Text = invalid;
            f.Click("StartForward");
            Assert.Equal("Invalid local port.", f.Status("ForwardStatus"));
            Assert.Contains("danger", Find<TextBlock>(f.Dialog, "ForwardStatus").Classes);
        }
        local.Text = "0";
        target.Text = null;
        f.Click("StartForward");
        Assert.Contains("host", f.Status("ForwardStatus"));
        target.Text = "alice@database:5432";
        f.Click("StartForward");
        Assert.Equal("Enter only a host and port.", f.Status("ForwardStatus"));
        Assert.True(target.IsEffectivelyEnabled);
        target.Text = "[::1]:8443";
        f.Click("StartForward");
        var start = await f.Request(Op.Forward);
        Assert.Equal("::1", start.Text);
        Assert.Equal(0, start.A);
        Assert.Equal(8443, start.B);
        f.Reply(start, text: "Listening on 127.0.0.1:2345");
        await f.Ports(2345);
        Assert.Contains("2345", f.Status("ForwardStatus"));
        var list = Find<ListBox>(f.Dialog, "ForwardList");
        list.SelectedIndex = 0;
        Assert.True(Find<Button>(f.Dialog, "StopForward").IsEnabled);
        Assert.DoesNotContain("danger", Find<TextBlock>(f.Dialog, "ForwardStatus").Classes);
        f.Click("StopForward");
        var stop = await f.Request(Op.StopForward);
        Assert.Equal(2345, stop.A);
        f.Reply(stop, text: "Stopped");
        await f.Ports();
        Assert.Equal("Stopped", f.Status("ForwardStatus"));
        local.Text = "65535";
        f.Click("StartForward");
        start = await f.Request(Op.Forward);
        Assert.Equal(65535, start.A);
        f.Reply(start, text: "Port unavailable", failed: true);
        await Until(() => f.Status("ForwardStatus") == "Port unavailable");
        Assert.True(local.IsEffectivelyEnabled);
        f.Click("Close");
        Assert.Empty(f.Session.Window.OwnedWindows);
    }
}
