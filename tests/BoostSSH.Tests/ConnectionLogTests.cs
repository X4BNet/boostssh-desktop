using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Transport;

namespace BoostSSH.Tests;

public sealed class ConnectionLogTests
{
    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Render(Window window, string file)
    {
        Pump();
        if (Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") != "1") return;
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(AppContext.BaseDirectory, file + ".png"), PngBitmapEncoderOptions.Default);
    }

    private static void Click(Window window, string id) =>
        Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task ProgressUsesOnlySafePhasesAndHandsOffToTheTerminal()
    {
        using var d = new WindowTests.Desktop();
        var session = d.Attach(Guid.NewGuid());
        var window = session.Window;
        var panel = Find<ThemeVariantScope>(window, "ConnectionProgress");
        Assert.False(panel.IsVisible);
        void Report(SshConnectionPhase phase, int hop = 0) =>
            d.App.Dispatch(new(Op.Notice, session.Id, "private fixture", A: (int)phase, B: hop));
        Report((SshConnectionPhase)800);
        Report(SshConnectionPhase.Connecting, 9);
        Assert.False(panel.IsVisible);
        Report(SshConnectionPhase.Connecting, 1);
        Report(SshConnectionPhase.VerifyingHost, 1);
        Report(SshConnectionPhase.Authenticating, 1);
        Report(SshConnectionPhase.Authenticated, 1);
        Report(SshConnectionPhase.Connecting);
        Report(SshConnectionPhase.VerifyingHost);
        Report(SshConnectionPhase.VerifyingHost); // worker reattachment
        Report(SshConnectionPhase.Authenticating);
        Render(window, "connection-log");
        Assert.True(panel.IsEffectivelyVisible);
        Assert.False(session.View.IsEffectivelyEnabled);
        Assert.False(TerminalMenu.Item(window, "Paste").IsEnabled);
        string lines = Find<TextBlock>(window, "ConnectionLog").Text!;
        Assert.Equal(8, lines.Split(Environment.NewLine).Length);
        Assert.Matches(@"^\d\d:\d\d:\d\d  Starting connection\.", lines);
        Assert.Contains("Jump host 1 · Verifying server host key", lines);
        Assert.EndsWith("Authenticating…", lines);
        Assert.DoesNotContain("private fixture", lines);
        Click(window, "CopyConnectionLog");
        Assert.Equal(lines, await window.Clipboard!.TryGetTextAsync());
        Report(SshConnectionPhase.Authenticated);
        Assert.Contains("Opening terminal", session.ConnectionLog);
        d.App.Dispatch(new(Op.Ready, session.Id));
        Assert.Null(session.ConnectionLog);
        Assert.False(panel.IsVisible);
        Assert.True(session.View.IsEffectivelyEnabled);
        Assert.True(TerminalMenu.Item(window, "Paste").IsEnabled);
        Report(SshConnectionPhase.VerifyingHost);
        d.App.Dispatch(new(Op.Notice, session.Id, "Recording"));
        Assert.Equal("Recording", session.Message);
        Assert.Null(panel.Child);
        d.App.Dispatch(new(Op.Ended, session.Id));
        Assert.Equal("Disconnected", session.Message);
        Assert.False(panel.IsVisible);
    }

    [AvaloniaFact]
    public void FailureRemainsReadableOnlyOnItsOwnTab()
    {
        using var d = new WindowTests.Desktop();
        var session = d.Attach(Guid.NewGuid());
        var window = session.Window;
        var other = d.Add("Ready shell", window);
        other.ConnectionReady();
        d.App.Dispatch(new(Op.Notice, session.Id, A: (int)SshConnectionPhase.Authenticating));
        d.App.Dispatch(new(Op.Notice, session.Id, A: (int)SshConnectionPhase.PasswordRejected));
        d.App.Dispatch(new(Op.Fail, session.Id, "sensitive server response"));
        Assert.False(Find<ThemeVariantScope>(window, "ConnectionProgress").IsVisible);
        Click(window, "Tab-" + session.Id);
        d.App.Dispatch(new(Op.Ended, session.Id));
        window.Width = 500;
        Render(window, "connection-failed");
        var text = Find<TextBlock>(window, "ConnectionLog").Text!;
        Assert.Contains("Password authentication was rejected", text);
        Assert.DoesNotContain("sensitive server response", text);
        Assert.DoesNotContain("sensitive server response", session.Message);
        Assert.Equal("Close", Find<Button>(window, "CancelConnection").Content);
        Click(window, "CancelConnection");
        Assert.False(Find<ThemeVariantScope>(window, "ConnectionProgress").IsVisible);
        Assert.True(other.View.IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public void StartupFailuresExplainTheLastStageWithoutIncludingExceptionDetails()
    {
        using var d = new WindowTests.Desktop();
        (SshConnectionPhase? Stage, ConnectionFailure Failure, string Explanation)[] examples =
        [
            (null, ConnectionFailure.Other, "Could not start the connection"),
            (SshConnectionPhase.Connecting, ConnectionFailure.Timeout, "Connection timed out"),
            (SshConnectionPhase.Connecting, ConnectionFailure.Network, "host name and network"),
            (SshConnectionPhase.Authenticating, ConnectionFailure.MissingFile, "required local file"),
            (SshConnectionPhase.Connecting, ConnectionFailure.Other, "host and port"),
            (SshConnectionPhase.VerifyingHost, ConnectionFailure.Other, "verify the server host key"),
            (SshConnectionPhase.Authenticating, ConnectionFailure.Other, "selected identity"),
            (SshConnectionPhase.Authenticated, ConnectionFailure.Other, "open the terminal"),
            (SshConnectionPhase.AuthenticationUnavailable, ConnectionFailure.Other, "supported authentication method")
        ];
        foreach (var (stage, error, explanation) in examples)
        {
            var session = d.Attach(Guid.NewGuid());
            if (stage.HasValue) d.App.Dispatch(new(Op.Notice, session.Id, A: (int)stage.Value));
            d.App.Dispatch(new(Op.Fail, session.Id, "private fixture detail", A: (int)error));
            d.App.Dispatch(new(Op.Ended, session.Id));
            Assert.Contains(explanation, session.Message);
            Assert.DoesNotContain("private fixture detail", session.Message);
            Pump(); // The first failure creates the log and its scroll presenter on demand.
            var log = Find<TextBlock>(session.Window, "ConnectionLog").Text!;
            Assert.Contains(explanation, log);
            Assert.DoesNotContain("private fixture detail", log);
            Assert.Single(log.Split(Environment.NewLine), line => line.Contains(explanation));
            Click(session.Window, "CancelConnection");
            Pump();
            Assert.False(session.Window.IsVisible);
        }
    }

    [AvaloniaFact]
    public void MoshAndSshShowDifferentFinalStagesAndKeepAddressOutOfTheLog()
    {
        using var d = new WindowTests.Desktop();
        var mosh = d.Add(" ", address: new("MOSH", "mosh.example.test"));
        Assert.Equal("mosh.example.test", mosh.Name);
        mosh.Notice(new(Op.Notice, A: (int)SshConnectionPhase.Authenticated));
        Assert.Contains("Starting Mosh", mosh.ConnectionLog);
        Assert.DoesNotContain(mosh.Name, mosh.ConnectionLog);
        var ssh = d.Add("Test", mosh.Window, address: new("SSH", "ssh.example.test"));
        ssh.Notice(new(Op.Notice, A: (int)SshConnectionPhase.Authenticated));
        Assert.Contains("Opening terminal", ssh.ConnectionLog);
        Assert.DoesNotContain("Starting Mosh", ssh.ConnectionLog);
        ssh.ConnectionReady();
        ssh.Notice(new(Op.Notice, Text: "Recording"));
        ssh.Notice(new(Op.Notice));
        Assert.Empty(ssh.Message);
        Assert.Null(ssh.ConnectionLog);
    }

    [AvaloniaFact]
    public void LostWorkerDuringLoginRetainsHistoryWhenLauncherIsClosed()
    {
        using var d = new WindowTests.Desktop();
        var session = d.Attach(Guid.NewGuid());
        d.App.Dispatch(new(Op.Notice, session.Id, A: (int)SshConnectionPhase.VerifyingHost));
        d.Main.Close();
        Assert.Null(d.App.Launcher);
        d.App.Dispatch(new(Op.Ended, session.Id));
        Assert.Equal("Disconnected", session.Message);
        string history = session.ConnectionLog!;
        Assert.Contains("Verifying server host key", history);
        Assert.EndsWith("Connection closed.", history);
        session.Notice(new(Op.Notice, A: (int)SshConnectionPhase.Authenticating));
        d.App.Dispatch(new(Op.Fail, session.Id, "late error"));
        Assert.Equal(history, session.ConnectionLog);
        Assert.Null(d.App.Launcher);
        d.App.ShowLauncher();
    }

    [AvaloniaFact]
    public async Task UnsavedRouteUsesPromptedJumpAndRejectsTooManyHopsBeforeLaunching()
    {
        using var d = new WindowTests.Desktop();
        d.App.Configure(d.App.Options with { Tabs = true });
        var hops = Enumerable.Range(1, 9).Select(n => new SyncedConnection($"hop-{n}", $"Hop {n}",
            $"jump{n}.example.test", Username: "fixture", ViaId: n == 1 ? null : $"hop-{n - 1}")).ToArray();
        var target = new SyncedConnection("temporary", "Target", "target.example.test", Username: "fixture", ViaId: "hop-9");
        d.Available = hops;
        Assert.Throws<InvalidOperationException>(() => d.App.Open(target, null, available: hops));
        d.App.Open(target with { ViaId = "hop-8" }, null, available: hops);
        var request = await d.Read(Op.Open);
        Assert.Null(request.Address);
        Assert.NotNull(request.Place);
        var route = Assert.IsType<StartSpec[]>(request.Start?.JumpHosts);
        Assert.Equal(hops.Take(8).Select(h => h.Host), route.Select(h => h.Host));
        Assert.All(route, h => Assert.False(h.LoginAgent));
    }

    [AvaloniaFact]
    public async Task CancellationUsesExistingWorkerCloseAndLogIsBounded()
    {
        using var d = new WindowTests.Desktop();
        d.App.Configure(d.App.Options with { Ask = false });
        var session = d.Attach(Guid.NewGuid());
        for (int i = 0; i < 52; ++i)
            session.Notice(new(Op.Notice, A: (int)SshConnectionPhase.Connecting, B: i % 2));
        Assert.Equal(40, session.ConnectionLog!.Split(Environment.NewLine).Length);
        Click(session.Window, "CancelConnection");
        Assert.Equal(session.Id, (await d.Read(Op.Close)).Id);
        session.SendInput("closing"u8.ToArray());
        d.App.Dispatch(new(Op.Ended, session.Id));
        Assert.DoesNotContain(session.Window.Group, d.App.Windows.Keys);
        session.SendInput("closed"u8.ToArray());
        var other = d.Add(" ");
        Assert.Equal("Terminal", other.Name);
        other.ConnectionReady();
        other.SendInput("connected"u8.ToArray());
        Assert.Equal(other.Id, (await d.Read(Op.Input)).Id);
    }
}
