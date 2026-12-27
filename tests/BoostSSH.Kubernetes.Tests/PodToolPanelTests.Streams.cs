using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using BoostSSH.TerminalView;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class PodToolPanelTests
{
    [AvaloniaFact]
    public async Task MissingSelectionOrEmptyCommandDoesNotLaunchAndArgumentsAreOptional()
    {
        using var host = new Host();
        var panel = Assert.IsType<WrapPanel>(host.Window.PodTools(host.Target, host.Pod.Copy()));
        panel.Children.OfType<ComboBox>().Single().SelectedIndex = -1;
        Press(panel.Children.OfType<Button>().Single(b => b.Content?.ToString() == "Terminal…"));
        Assert.Empty(host.Sent("exec"));
        Assert.Empty(host.Window.OwnedWindows);
        var window = host.Open("Run command…");
        Edit(window, "Executable").Text = null;
        Edit(window, "Arguments, one per line").Text = null;
        Click(window, "Run in terminal…");
        Assert.True(HasText(window, "Choose an executable"));
        Assert.Empty(host.Sent("exec"));
        Edit(window, "Executable").Text = "/bin/sh";
        Click(window, "Run in terminal…");
        await Until(() => host.Sent("exec").Any());
        var request = Assert.Single(host.Sent("exec"));
        Assert.Equal("/bin/sh", Assert.Single(request.Args["command"].Items()).ToString());
        host.Send(request.Request, new("result"));
        await Until(() => host.Window.OwnedWindows.Any(w => HasText(w, "Session ended")));
    }

    [AvaloniaFact]
    public void IncompletePortPresetUsesTheContainerPortAndAnAutomaticLocalPort()
    {
        using var host = new Host(preferences: new JsonObject
        {
            ["forwards"] = new JsonObject { ["demo/pods/server"] = new JsonObject() }
        });
        var dialog = host.Open("Port forward…");
        Assert.Equal(8080m, Find<NumericUpDown>(dialog).Single(c => c.Minimum == 1).Value);
        Assert.Equal(0m, Find<NumericUpDown>(dialog).Single(c => c.Minimum == 0).Value);
    }

    [AvaloniaFact]
    public async Task RecoveredShellAndForwardReuseBrokerHandlesWithoutOpeningDuplicates()
    {
        var shell = new LiveClusterStream(Guid.NewGuid(), "exec", "demo", "server", "p-a", "web", true, 0);
        var forward = new LiveClusterStream(Guid.NewGuid(), "forward", "demo", "server", "p-a", "", false, 19000);
        using var host = new Host(resumed: [shell, forward]);
        await Until(() => host.Window.OwnedWindows.Count == 2);
        var attached = host.Window.OwnedWindows.Single(w => w.Title?.StartsWith("Attach") == true);
        var listener = host.Window.OwnedWindows.Single(w => w != attached);
        Assert.True(HasText(listener, "127.0.0.1:19000"));
        var terminal = Find<TerminalControl>(attached).Single();
        host.Send(shell.Id, new("data"));
        host.Send(shell.Id, new("data", Data: "still here"u8.ToArray()));
        await Until(() => terminal.Snapshot?.VisibleText().Contains("still here") == true);
        attached.Activate();
        terminal.Focus();
        attached.KeyTextInput("resume");
        await Until(() => host.Sent("write").Any());
        var write = Assert.Single(host.Sent("write"));
        Assert.Equal(shell.Id, write.Request);
        Assert.Equal("resume", Encoding.UTF8.GetString(write.Data!));
        host.Send(forward.Id, new("data"));
        host.Send(forward.Id, new("result"));
        await Until(() => HasText(listener, "Forward ended"));
        attached.Close();
        await Until(() => host.Sent("cancel").Any(r => r.Request == shell.Id));
        Assert.Empty(host.Sent("exec"));
        Assert.Empty(host.Sent("forward"));
    }

    [AvaloniaFact]
    public async Task PodForwardAcceptsOnlyValidPortsAndShowsTheEndOfTheForward()
    {
        using var host = new Host();
        var window = host.Open("Port forward…");
        var remote = Find<NumericUpDown>(window).Single(n => n.Minimum == 1);
        var local = Find<NumericUpDown>(window).Single(n => n.Minimum == 0);
        Assert.Equal(8080m, remote.Value);
        foreach (var pair in new (decimal? Remote, decimal? Local)[] { (null, 0), (80, null), (80.5m, 0) })
        {
            remote.Value = pair.Remote;
            local.Value = pair.Local;
            Click(window, "Save and start");
            Assert.True(HasText(window, "Enter a remote"));
        }
        Assert.Empty(host.Sent("forward"));
        remote.Value = 80;
        local.Value = 32000;
        Click(window, "Save and start");
        var active = Assert.Single(host.Sent("forward"));
        Assert.Equal("server", active.Args.Str("pod"));
        Assert.False(active.Args.ContainsKey("service"));
        Assert.Equal("80", active.Args.Str("remotePort"));
        Assert.Equal("32000", active.Args.Str("localPort"));
        host.Send(active.Request, new("data"));
        host.Send(active.Request, new("result"));
        await Until(() => HasText(window, "Forward ended"));
        Assert.True(remote.IsEnabled);
        Assert.Empty(Edit(window, "Listening address").Text!);
        window.Close();
        var noPort = host.Open("Port forward…", data: new());
        host.Reply = r => r.Operation == "forward" ? new("result") : null;
        Click(noPort, "Save and start");
        Assert.True(HasText(noPort, "Unable to open forward"));
    }

    [AvaloniaFact]
    public void ShowOnlyTheActionsSupportedByEachTargetAndReportCommandOutcome()
    {
        using var host = new Host();
        foreach (var resource in new[] { "deployments", "statefulsets", "daemonsets", "replicasets", "jobs", "cronjobs", "replicationcontrollers" })
        {
            var target = host.Target;
            target["resource"] = resource;
            var panel = Assert.IsType<WrapPanel>(host.Window.PodTools(target, new()));
            Assert.Equal("Workload logs…", Assert.Single(panel.Children.OfType<Button>()).Content);
        }
        var missing = Assert.IsType<WrapPanel>(host.Window.PodTools(host.Target, new()));
        Assert.Equal("Port forward…", Assert.Single(missing.Children.OfType<Button>()).Content);
        Assert.False(host.Window.PodTools(new() { ["resource"] = "namespaces" }, new()).IsVisible);
        var targetService = host.Target;
        targetService["resource"] = "services";
        var noPorts = host.Open("Port forward…", targetService, new());
        Assert.Null(Find<NumericUpDown>(noPorts).Single(n => n.Minimum == 1).Value);
        noPorts.Close();
        var noServicePort = host.Open("Port forward…", targetService,
            JsonNode.Parse("""{"spec":{"ports":[{"protocol":"TCP"}]}}""")!.AsObject());
        Assert.Null(Find<NumericUpDown>(noServicePort).Single(n => n.Minimum == 1).Value);
        noServicePort.Close();
        var noPodPort = host.Open("Port forward…", data:
            JsonNode.Parse("""{"spec":{"containers":[{"ports":[{"protocol":"TCP"}]}]}}""")!.AsObject());
        Assert.Null(Find<NumericUpDown>(noPodPort).Single(n => n.Minimum == 1).Value);
        noPodPort.Close();
        host.Reply = m => m.Operation == "workloadPods" ? new("result", new JsonArray()) : null;
        var emptyWorkload = host.Target;
        emptyWorkload["resource"] = "jobs";
        host.Launch("Workload logs…", emptyWorkload);
        Assert.Empty(host.Window.OwnedWindows);
        Assert.Empty(host.Sent("logs"));
        var command = host.Open("Run command…");
        host.Reply = m => m.Operation == "command" ? new("result", new JsonObject
        {
            ["state"] = "completed", ["exitCode"] = 7, ["durationMillis"] = 1,
            ["stdout"] = "normal", ["stderr"] = "failed"
        }) : null;
        Edit(command, "Executable").Text = "status";
        Click(command, "Run command");
        Assert.True(HasText(command, "Exit code 7"));
        var output = Find<TextBox>(command).Single(t => t.IsReadOnly);
        Assert.Contains("failed", output.Text);
        Assert.DoesNotContain("truncated", output.Text);
        host.Reply = m => m.Operation == "command" ? throw new IOException("internal diagnostic") : null;
        Click(command, "Run command");
        Assert.True(HasText(command, "operation ended unexpectedly"));
        Assert.False(HasText(command, "internal diagnostic"));
    }
}
