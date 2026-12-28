using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using System.Text.Json.Nodes;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class PodToolPanelTests
{
    private static Window Sessions(Host host)
    {
        Click(host.Window, "Sessions…");
        return host.Window.OwnedWindows.Single(w => w.Title?.StartsWith("Sessions ·") == true);
    }

    private static ListBox Active(Window window) =>
        Find<ListBox>(window).Single(list => AutomationProperties.GetName(list) == "Active sessions");

    private static ListBox Activity(Window window) =>
        Find<ListBox>(window).Single(list => AutomationProperties.GetName(list) == "Activity history");

    private static void ChooseHistory(Window window, string filter)
    {
        Find<ComboBox>(window).Single().SelectedItem = filter;
        Pump();
    }

    [AvaloniaFact]
    public async Task RestoredSessionsCanBeFocusedAndStoppedWithoutCreatingOrReplayingStreams()
    {
        var exec = new LiveClusterStream(Guid.NewGuid(), "exec", "demo", "server", "p-a", "web", false, 0);
        var forward = new LiveClusterStream(Guid.NewGuid(), "forward", "demo", "server", "p-a", "", false, 12000);
        using var host = new Host(resumed: [exec, forward]);
        var window = Sessions(host);
        Assert.Same(window, Sessions(host));
        var active = Active(window);
        Assert.Equal(2, active.ItemCount);
        Assert.Contains("Terminal", active.SelectedItem!.ToString());
        Assert.Contains("127.0.0.1:12000", active.Items[1]!.ToString());
        Click(window, "Show window");
        Click(window, "Stop…");
        Answer(window, false);
        Assert.Empty(host.Sent("cancel"));
        Click(window, "Stop…");
        Answer(window, true);
        await Until(() => active.ItemCount == 1);
        Assert.Equal(exec.Id, Assert.Single(host.Sent("cancel")).Request);
        window.Close();
        Assert.Single(host.Sent("cancel"));
        window = Sessions(host);
        Assert.Single(Active(window).Items);
        Click(window, "Stop…");
        Answer(window, true);
        await Until(() => Active(window).ItemCount == 0);
        Assert.Equal(forward.Id, host.Sent("cancel").Last().Request);
        Assert.True(HasText(window, "No active sessions"));
        Assert.Empty(host.Sent("exec"));
        Assert.Empty(host.Sent("forward"));
        Assert.Empty(host.Saved);
    }

    [AvaloniaFact]
    public async Task StaleStopConfirmationNeverStopsTheReplacementLogStream()
    {
        using var host = new Host();
        var logs = host.Open("Logs…");
        var request = Assert.Single(host.Sent("logs"));
        var window = Sessions(host);
        Assert.Contains("Logs", Active(window).SelectedItem!.ToString());
        Click(window, "Stop…");
        host.Send(request.Request, new("data", Data: "secret log output\n"u8.ToArray()));
        host.Send(request.Request, new("result"));
        await Until(() => Active(window).ItemCount == 0);
        Click(logs, "Show logs");
        var replacement = host.Sent("logs").Last();
        Assert.NotEqual(request.Request, replacement.Request);
        Answer(window, true);
        await Until(() => !window.OwnedWindows.Any());
        Assert.Empty(host.Sent("cancel"));
        Assert.Single(Active(window).Items);
        Click(window, "Stop…");
        Answer(window, true);
        await Until(() => Active(window).ItemCount == 0);
        Assert.Equal(replacement.Request, Assert.Single(host.Sent("cancel")).Request);
        Assert.DoesNotContain("secret", host.Saved.ToJsonString());
    }

    [AvaloniaFact]
    public async Task CommandsRecordOnlyTheOutcomeAndCancellationRequiresRemoteReview()
    {
        using var host = new Host();
        var command = host.Open("Run command…");
        Edit(command, "Executable").Text = "secret-program";
        Edit(command, "Arguments, one per line").Text = "secret-argument";
        var window = Sessions(host);
        var active = Active(window);
        var pending = new TaskCompletionSource<WorkspaceFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.DelayReply = (msg, ct) => msg.Operation == "command" ? pending.Task.WaitAsync(ct) : null;
        Click(command, "Run command");
        Assert.Contains("Run command", active.SelectedItem!.ToString());
        Assert.Contains("Interrupted or still running", host.Saved.ToJsonString());
        Assert.DoesNotContain("secret", host.Saved.ToJsonString());
        ChooseHistory(window, "Needs review");
        Assert.Empty(Activity(window).Items);
        Click(window, "Stop…");
        Answer(window, true);
        await Until(() => active.ItemCount == 0);
        Assert.Single(Activity(window).Items);
        Assert.True(HasText(window, "check the remote state"));
        Assert.Equal(Assert.Single(host.Sent("command")).Request, Assert.Single(host.Sent("cancel")).Request);
        host.DelayReply = null;
        host.Reply = msg => msg.Operation == "command" ? new("result", new JsonObject
        {
            ["state"] = "completed", ["exitCode"] = 3, ["stdout"] = "secret-output", ["stderr"] = "secret-error"
        }) : null;
        Click(command, "Run command");
        Assert.DoesNotContain("secret", host.Saved.ToJsonString());
        Assert.Contains("Exit code 3", host.Saved.ToJsonString());
        ChooseHistory(window, "All activity");
        Assert.Equal(2, Activity(window).ItemCount);
        Click(window, "Refresh");
        Assert.Equal(2, host.Sent("command").Count());
        Assert.Empty(active.Items);
    }

    [AvaloniaFact]
    public async Task TransferHistoryTracksBytesAndAnInterruptedUploadNeverReplays()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Root, "example.txt");
        File.WriteAllText(path, "private");
        JsonObject checkpoint;
        using (var host = new Host(new Files { Open = path }) { Reply = DirectoryContents })
        {
            var files = host.Open("Files…");
            var window = Sessions(host);
            Click(files, "Upload…");
            Answer(files, true);
            await Until(() => host.Sent("eof").Any());
            Assert.Contains("Upload", Active(window).SelectedItem!.ToString());
            Assert.True(HasText(window, "7 bytes transferred"));
            Assert.Single(Activity(window).Items);
            checkpoint = host.Saved.Copy();
            Assert.DoesNotContain(folder.Root, checkpoint.ToJsonString());
            Assert.DoesNotContain("private", checkpoint.ToJsonString());
            Assert.Contains("example.txt", checkpoint.ToJsonString());
            host.Send(Assert.Single(host.Sent("upload")).Request, new("result"));
            await Until(() => HasText(files, "Upload complete"));
            Assert.Empty(Active(window).Items);
            Assert.True(HasText(window, "Complete · 7 bytes transferred"));
            Assert.Single(Activity(window).Items);
        }

        using var recovered = new Host(preferences: checkpoint);
        var review = Sessions(recovered);
        Assert.Empty(Active(review).Items);
        ChooseHistory(review, "Needs review");
        Assert.True(HasText(review, "Interrupted"));
        Click(review, "Open pod…");
        await Until(() => recovered.Sent("get").Any());
        var read = Assert.Single(recovered.Sent("get"));
        Assert.Equal("p-a", read.Args.Str("uid"));
        Assert.Equal("demo", read.Args.Str("namespace"));
        Assert.Empty(recovered.Sent("upload"));
        Assert.Empty(recovered.Sent("files"));
        Assert.Empty(recovered.Sent("write"));
    }

    [AvaloniaFact]
    public async Task InterruptedDownloadCanBeCancelledWithoutDiscardingTheLocalDestination()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Root, "existing.txt");
        File.WriteAllText(path, "original");
        using var host = new Host(new Files { Save = path }) { Reply = DirectoryContents };
        var files = host.Open("Files…");
        var window = Sessions(host);
        Find<ListBox>(files).Single().SelectedIndex = 1;
        Click(files, "Download…");
        var request = Assert.Single(host.Sent("download"));
        host.Send(request.Request, new("data", Data: "sensitive"u8.ToArray()));
        await Until(() => HasText(window, "9 bytes transferred"));
        Click(window, "Stop…");
        Answer(window, true);
        await Until(() => Active(window).ItemCount == 0);
        Assert.True(HasText(window, "local file was not replaced"));
        Assert.True(HasText(window, "9 bytes transferred"));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.DoesNotContain("existing.txt", host.Saved.ToJsonString());
        Assert.DoesNotContain("sensitive", host.Saved.ToJsonString());
        Assert.Empty(Directory.GetFiles(folder.Root, "*.part"));
        host.Reply = m => m.Operation == "get"
            ? new("result", JsonNode.Parse(host.Pod.ToJsonString().Replace("p-a", "p-b"))) : null;
        Click(window, "Open pod…");
        await Until(() => window.OwnedWindows.Any());
        Assert.Contains(Find<TextBox>(Assert.Single(window.OwnedWindows)), t => t.Text?.Contains("replaced") == true);
        Assert.Single(host.Sent("download"));
        Assert.Empty(host.Sent("upload"));
    }

    [AvaloniaFact]
    public void OlderSplitHistoryShowsOnlyUnresolvedSubmissionsForReview()
    {
        static JsonObject Entry(string target, string state) => new()
        {
            ["action"] = "Helm install", ["target"] = target, ["outcome"] = state
        };
        using var host = new Host(preferences: new JsonObject
        {
            ["history"] = new JsonArray(
                Entry("verified", "Completed"), Entry("verified", "Submitted · verify the outcome if interrupted"),
                Entry("pending", "Pending review of outcome"), Entry("uncertain", "Unconfirmed · review"),
                Entry("uncertain", "Started"))
        });
        var window = Sessions(host);
        Assert.Empty(Activity(window).Items);
        ChooseHistory(window, "Needs review");
        Assert.Equal(2, Activity(window).ItemCount);
        Assert.Contains("pending", Activity(window).SelectedItem!.ToString());
        Assert.True(HasText(window, "check the target"));
        Assert.False(Find<Button>(window).Single(b => b.Content?.ToString() == "Open pod…").IsEnabled);
        ChooseHistory(window, "All activity");
        Assert.Equal(3, Activity(window).ItemCount);
        Assert.Empty(host.Sent("helm"));
    }

    [AvaloniaFact]
    public async Task StoppingARegularForwardLeavesItsSavedSettingsInPlace()
    {
        using var host = new Host();
        var forward = host.Open("Port forward…");
        Click(forward, "Save and start");
        var window = Sessions(host);
        Assert.Contains("127.0.0.1:12345", Active(window).SelectedItem!.ToString());
        Click(window, "Stop…");
        Answer(window, true);
        await Until(() => Active(window).ItemCount == 0);
        Assert.True(HasText(forward, "Forward stopped"));
        Assert.Equal("8080", host.Saved["forwards"]!["demo/pods/server"].Str("remote"));
    }

    [AvaloniaFact]
    public void FinalHistoryWriteFailureKeepsTheIntentWithoutRepeatingTheCommand()
    {
        using var host = new Host();
        var command = host.Open("Run command…");
        var saves = 0;
        host.Reply = m => m.Operation switch
        {
            "preferences" when ++saves == 2 => new("error", Error: "Storage unavailable"),
            "command" => new("result", new JsonObject { ["state"] = "completed", ["exitCode"] = 0 }),
            _ => null
        };
        Edit(command, "Executable").Text = "private-command";
        Click(command, "Run command");
        Assert.True(HasText(command, "Exit code 0"));
        Assert.Contains("Interrupted or still running", host.Saved.ToJsonString());
        Assert.DoesNotContain("private-command", host.Saved.ToJsonString());
        Assert.Single(host.Sent("command"));
        Assert.True(HasText(host.Window, "Could not update activity history"));
    }

    [AvaloniaFact]
    public void FailingToSaveTheIntentPreventsTheCommand()
    {
        using var host = new Host();
        var command = host.Open("Run command…");
        Edit(command, "Executable").Text = "do-something";
        host.Reply = m => m.Operation == "preferences" ? new("error", Error: "Reload preferences") : null;
        Click(command, "Run command");
        Assert.True(HasText(command, "Reload preferences"));
        Assert.Empty(host.Sent("command"));
        var window = Sessions(host);
        ChooseHistory(window, "All activity");
        Assert.Empty(Active(window).Items);
        Assert.Empty(Activity(window).Items);
    }
}
