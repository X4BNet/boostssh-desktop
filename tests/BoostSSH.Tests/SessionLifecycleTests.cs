using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class SessionLifecycleTests
{
    private static readonly SyncedConnection Target = new("target", "Server", "example.invalid", Username: "test");
    private static readonly SyncedIdentity Identity = new("test", "Test", "test", "synthetic");

    private static Button Click(Window window, string name)
    {
        var button = window.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetAutomationId(b) == name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return button;
    }

    [AvaloniaFact]
    public async Task RapidConnectionsStillOpenSeparateWindowsByDefault()
    {
        using var d = new WindowTests.Desktop();
        d.App.Open(Target, null, null, null);
        d.App.Open(Target, null, null, null);
        var first = await d.Read(Op.Open);
        var second = await d.Read(Op.Open);
        Assert.NotEqual(first.Place!.Group, second.Place!.Group);
        d.Attach(first.Id, first.Place);
        d.Attach(second.Id, second.Place);
        Assert.Equal(2, d.App.Windows.Count);
    }

    [AvaloniaFact]
    public async Task TabModeReusesTheFirstWindowBeforeItsWorkerAttaches()
    {
        using var d = new WindowTests.Desktop();
        d.App.Configure(d.App.Options with { Tabs = true });
        d.App.Open(Target, null, null, null);
        d.App.Open(Target, null, null, null);
        var first = await d.Read(Op.Open);
        var second = await d.Read(Op.Open);
        var a = d.Attach(first.Id, first.Place);
        var b = d.Attach(second.Id, second.Place);
        Assert.Same(a.Window, b.Window);
    }

    [AvaloniaFact]
    public async Task RejectedLaunchReportsFailureAndReleasesPendingTabAndLogin()
    {
        using var d = new WindowTests.Desktop();
        d.App.Configure(d.App.Options with { Tabs = true });
        d.App.Open(Target, null, Identity, null);
        var first = await d.Read(Op.Open);
        d.Main.Close();
        d.App.Dispatch(new(Op.Fail, first.Id, "Too many pending connections."));
        Assert.NotNull(d.App.Launcher);
        Assert.Single(d.Main.OwnedWindows).Close();
        d.App.Open(Target, null, null, null);
        var retry = await d.Read(Op.Open);
        Assert.NotEqual(first.Place!.Group, retry.Place!.Group);

        // A late attachment must no longer have an automatic password reply.
        var late = d.Attach(first.Id, first.Place);
        d.App.Dispatch(new(Op.Password, first.Id));
        Assert.Single(late.Window.OwnedWindows).Close();
        Assert.Null((await d.Read(Op.Answer)).Text);
    }

    [AvaloniaFact]
    public void ExitAlsoConfirmsConnectionsStillWaitingForAWorker()
    {
        using var d = new WindowTests.Desktop();
        d.App.Open(Target, null, null, null);
        Click(d.Main, "Exit");
        Assert.Single(d.Main.OwnedWindows).Close();
    }

    [AvaloniaFact]
    public void AClosingTabCannotBeSelectedFromAStaleMenu()
    {
        using var d = new WindowTests.Desktop();
        d.App.Configure(d.App.Options with { Ask = false });
        var closing = d.Attach(Guid.NewGuid());
        var window = closing.Window;
        d.Add("Second", window);
        var current = d.Add("Current", window);
        Click(window, "CloseTab-" + closing.Id);
        Assert.True(closing.Closing);
        var menu = Click(window, "AllTabs").ContextMenu!;
        var item = menu.Items.OfType<MenuItem>().Single(i => (string?)i.Header == closing.Name);
        d.App.Dispatch(new(Op.Ended, closing.Id));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.False(menu.IsOpen);
        Assert.Equal(current.Name, window.Caption);
    }

    [AvaloniaFact]
    public void ABackgroundDisconnectDoesNotRaiseTheMinimizedWindow()
    {
        using var d = new WindowTests.Desktop();
        var background = d.Attach(Guid.NewGuid());
        var current = d.Add("Current", background.Window);
        current.Window.WindowState = WindowState.Minimized;
        d.App.Dispatch(new(Op.Ended, background.Id));
        Assert.Equal(WindowState.Minimized, current.Window.WindowState);
        Assert.Equal(current.Name, current.Window.Caption);
        Assert.Equal("Disconnected", background.Message);
    }

    [AvaloniaFact]
    public async Task SavedLoginLeavesCurrentTabAloneAndInteractiveLoginPreservesMaximization()
    {
        using var d = new WindowTests.Desktop();
        d.App.Open(Target, null, Identity, null);
        var open = await d.Read(Op.Open);
        var background = d.Attach(open.Id, open.Place);
        var current = d.Add("Current", background.Window);
        current.Window.WindowState = WindowState.Maximized;
        d.App.Dispatch(new(Op.Password, background.Id));
        Assert.Equal("synthetic", (await d.Read(Op.Answer)).Text);
        Assert.Equal(current.Name, current.Window.Caption);
        d.App.Dispatch(new(Op.Password, background.Id));
        Assert.Equal(background.Name, current.Window.Caption);
        Assert.Equal(WindowState.Maximized, current.Window.WindowState);
        Assert.Single(current.Window.OwnedWindows).Close();
    }
}
