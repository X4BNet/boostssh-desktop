using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Launching;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class LaunchUiTests
{
    private static T Find<T>(Window window, string id) where T : Control => window.GetVisualDescendants()
        .OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static void Click(Window window, string id)
    { Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump(); }

    [AvaloniaTheory]
    [InlineData(true, "another BoostSSH profile")]
    [InlineData(false, "address book changed")]
    public async Task StaleSearchActivationWarnsBeforeAcknowledgingAndNeverOpens(bool staleProfile, string warning)
    {
        using var d = new WindowTests.Desktop();
        var saved = new SyncedConnection(Guid.NewGuid().ToString(), "Development", "dev.invalid", Username: "alice");
        d.Account.Edit(s => s.Upsert(saved));
        var request = new LaunchRequest(Guid.NewGuid(), ConnectionId: saved.Id,
            ProfileId: staleProfile ? "old-profile" : Paths.ProfileId,
            VaultId: staleProfile ? d.Account.State.VaultId : "old-vault");
        var pending = d.App.Activate(new(Op.Launch, Data: request.Encode(), Request: request.RequestId));
        Pump();
        var dialog = Assert.Single(d.Main.OwnedWindows);
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(warning) == true);
        Assert.False(pending.IsCompleted);
        Click(dialog, "OK");
        await pending;
        Assert.Equal(request.RequestId, (await d.Read(Op.Activated)).Request);
        Assert.Empty(d.App.PendingSessions);
        Assert.Null(d.Store.Get<Dictionary<string, int>>("localOpenCounts"));
    }

    [AvaloniaFact]
    public async Task MatchingActivationAppliesDestinationOverridesAndCorrelatesTheOpenAndReply()
    {
        using var d = new WindowTests.Desktop();
        var request = new LaunchRequest(Guid.NewGuid(), Destination: "alice@dev.invalid:2222",
            Username: "bob", Port: 2200, Name: "Build", ProfileId: Paths.ProfileId, VaultId: d.Account.State.VaultId);
        await d.App.Activate(new(Op.Launch, Data: request.Encode(), Request: request.RequestId));
        var open = await d.Read(Op.Open);
        Assert.Equal(request.RequestId, open.Request);
        Assert.Equal("Build", open.Text);
        Assert.Equal("dev.invalid", open.Start!.Host);
        Assert.Equal("bob", open.Start.User);
        Assert.Equal(2200, open.Start.Port);
        Assert.Equal(request.RequestId, (await d.Read(Op.Activated)).Request);
        d.Attach(open.Id, open.Place);
        Assert.Empty(d.Account.State.Connections);
    }

    [AvaloniaFact]
    public async Task LauncherOnlyActivationWaitsForTelnetConfirmationAndDoesNotOpenAnotherSession()
    {
        using var d = new WindowTests.Desktop();
        var telnet = new LaunchRequest(Guid.NewGuid(), Destination: "dev.invalid", Protocol: "telnet");
        var first = d.App.Activate(new(Op.Launch, Data: telnet.Encode(), Request: telnet.RequestId));
        Pump();
        var dialog = Assert.Single(d.Main.OwnedWindows);
        Assert.Equal("Unencrypted Telnet", dialog.Title);
        var show = new LaunchRequest(Guid.NewGuid());
        var second = d.App.Activate(new(Op.Launch, Data: show.Encode(), Request: show.RequestId));
        Assert.False(second.IsCompleted);
        Assert.Empty(d.App.PendingSessions);
        Click(dialog, "Cancel");
        await Task.WhenAll(first, second);
        Assert.Equal(telnet.RequestId, (await d.Read(Op.Activated)).Request);
        Assert.Equal(show.RequestId, (await d.Read(Op.Activated)).Request);
        Assert.True(d.Main.IsVisible);
        Assert.Empty(d.App.PendingSessions);
    }

    [AvaloniaFact]
    public async Task LocalActivationRoutesTheShellNameWithoutPromptingForSshCredentials()
    {
        using var d = new WindowTests.Desktop();
        var request = new LaunchRequest(Guid.NewGuid(), Destination: "bash", Protocol: "local");
        await d.App.Activate(new(Op.Launch, Data: request.Encode(), Request: request.RequestId));
        var open = await d.Read(Op.Open);
        Assert.Equal("local", open.Start!.Protocol);
        Assert.Equal("bash", open.Start.Host);
        Assert.Empty(open.Start.User);
        Assert.Equal(request.RequestId, (await d.Read(Op.Activated)).Request);
        d.Attach(open.Id, open.Place);
    }

    [AvaloniaFact]
    public async Task AgentActivationWithoutATrayRestoresTheLauncherAndAcknowledgesTheRequest()
    {
        using var d = new WindowTests.Desktop();
        d.Main.WindowState = WindowState.Minimized;
        var request = new LaunchRequest(Guid.NewGuid(), Agent: true);
        var pending = d.App.Activate(new(Op.Launch, Data: request.Encode(), Request: request.RequestId));
        Pump();
        if (!OperatingSystem.IsWindows())
        {
            var dialog = Assert.Single(d.Main.OwnedWindows);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("requires Windows") == true);
            Click(dialog, "OK");
        }
        await pending;
        Assert.Equal(request.RequestId, (await d.Read(Op.Activated)).Request);
        Assert.Equal(WindowState.Normal, d.Main.WindowState);
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Empty(d.App.PendingSessions);
    }

    [AvaloniaFact]
    public async Task SavedActivationPreservesUsernameAndSnippetPromptsAndUsage()
    {
        using var d = new WindowTests.Desktop();
        var snippet = new SyncedSnippet(Guid.NewGuid().ToString(), "Greeting", "echo reviewed");
        var saved = new SyncedConnection(Guid.NewGuid().ToString(), "Development", "dev.invalid", SnippetId: snippet.Id);
        d.Account.Edit(s => { s.Upsert(snippet); s.Upsert(saved); });
        var launch = d.Main.Launch(new(Guid.NewGuid(), ConnectionId: saved.Id, NewWindow: true));
        Pump();
        var prompt = Assert.Single(d.Main.OwnedWindows);
        Assert.Equal("SSH login", prompt.Title);
        Find<TextBox>(prompt, "Response").Text = "alice";
        Click(prompt, "Continue");
        prompt = Assert.Single(d.Main.OwnedWindows);
        Assert.Equal("Startup snippet", prompt.Title);
        Click(prompt, "Run");
        await launch;
        var packet = await d.Read(Op.Open);
        Assert.Equal("dev.invalid", packet.Start!.Host);
        Assert.Equal("alice", packet.Start.User);
        Assert.Equal(snippet.Content, packet.Start.Startup);
        d.Attach(packet.Id, packet.Place);
        Assert.Equal(1, d.Store.Get<Dictionary<string, int>>("localOpenCounts")![saved.Id]);
    }

    [AvaloniaFact]
    public async Task AdHocActivationDoesNotSaveAndUsesExistingTabPlacement()
    {
        using var d = new WindowTests.Desktop();
        var existing = d.Add();
        await d.Main.Launch(new(Guid.NewGuid(), Destination: "alice@[::1]:2222", Tab: true));
        var packet = await d.Read(Op.Open);
        Assert.Equal("::1", packet.Start!.Host);
        Assert.Equal(2222, packet.Start.Port);
        Assert.Equal(existing.Window.Group, packet.Place!.Group);
        d.Attach(packet.Id, packet.Place);
        Assert.Empty(d.Account.State.Connections);
    }

    [AvaloniaFact]
    public async Task ExternalActivationDoesNotBypassPortReview()
    {
        using var d = new WindowTests.Desktop();
        var saved = new SyncedConnection(Guid.NewGuid().ToString(), "Development", "dev.invalid", Username: "alice");
        d.Account.Edit(s => { s.Upsert(saved); s.Upsert(new SyncedForward(Guid.NewGuid().ToString(),
            "Database", saved.Id, "localhost", 8080, 80)); });
        var launch = d.Main.Launch(new(Guid.NewGuid(), ConnectionId: saved.Id));
        Pump();
        var prompt = Assert.Single(d.Main.OwnedWindows);
        Assert.Contains("forward", prompt.Title!, StringComparison.OrdinalIgnoreCase);
        // Cancelling the same dialog used by the Connect button cancels activation.
        prompt.Close();
        Pump();
        await launch;
        Assert.Null(d.Store.Get<Dictionary<string, int>>("localOpenCounts"));
    }

    [AvaloniaFact]
    public async Task StaleIdsFailAndSearchSettingIsLocal()
    {
        using var d = new WindowTests.Desktop();
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.Main.Launch(new(Guid.NewGuid(), ConnectionId: "deleted")));
        Click(d.Main, "Settings");
        var settings = Assert.Single(d.Main.OwnedWindows);
        if (!OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain(settings.GetVisualDescendants().OfType<CheckBox>(),
                control => AutomationProperties.GetAutomationId(control) == "SearchConnections");
            settings.Close();
            Assert.False(d.App.Options.SearchConnections);
            return;
        }
        Find<CheckBox>(settings, "SearchConnections").IsChecked = true;
        Click(settings, "SaveSettings");
        Assert.True(d.App.Options.SearchConnections);
        Assert.True(d.Store.Get<Preferences>("options")!.SearchConnections);
        Assert.DoesNotContain("SearchConnections", System.Text.Encoding.UTF8.GetString(d.Account.State.Export()));
    }

    public static bool Windows => OperatingSystem.IsWindows();

    [AvaloniaTheory(SkipUnless = nameof(Windows), Skip = "PowerToys setup requires Windows.")]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void SettingsOffersPowerToysSetupAndOnlySavesSearchAfterSave(bool included, bool dark)
    {
        var result = included ? PowerToysInstallResult.Included : PowerToysInstallResult.InstallerOpened;
        using var d = new WindowTests.Desktop();
        d.App.Configure(d.App.Options with { Dark = dark });
        int installs = 0;
        d.Main.InstallPowerToys = (_, _) => { installs++; return Task.FromResult(result); };
        Click(d.Main, "Settings");
        var settings = Assert.Single(d.Main.OwnedWindows);
        settings.Width = 360;
        Pump();
        var button = Find<Button>(settings, "InstallPowerToys");
        Assert.True(Find<TabItem>(settings, "SettingsGeneral").IsSelected);
        Assert.True(button.IsEffectivelyVisible);
        Assert.InRange(button.Bounds.Right, 1, Assert.IsAssignableFrom<Control>(button.Parent).Bounds.Width);
        Click(settings, "InstallPowerToys");
        Assert.Equal(1, installs);
        Assert.True(button.IsEnabled);
        Assert.True(Find<CheckBox>(settings, "SearchConnections").IsChecked);
        Assert.False(d.App.Options.SearchConnections);
        var text = Find<TextBlock>(settings, "PowerToysInstallStatus").Text;
        Assert.Contains(result == PowerToysInstallResult.Included ? "Included" : "Finish installation", text);
        Click(settings, "SaveSettings");
        Assert.True(d.App.Options.SearchConnections);
    }

    [AvaloniaTheory(SkipUnless = nameof(Windows), Skip = "PowerToys setup requires Windows.")]
    [InlineData(false)]
    [InlineData(true)]
    public void PowerToysCancellationAndErrorsPreserveSearchPreference(bool fail)
    {
        using var d = new WindowTests.Desktop();
        d.Main.InstallPowerToys = (_, _) => fail
            ? Task.FromException<PowerToysInstallResult>(new InvalidDataException("Choose the companion package."))
            : Task.FromResult(PowerToysInstallResult.Cancelled);
        Click(d.Main, "Settings");
        var settings = Assert.Single(d.Main.OwnedWindows);
        Click(settings, "InstallPowerToys");
        Assert.True(Find<Button>(settings, "InstallPowerToys").IsEnabled);
        Assert.False(Find<CheckBox>(settings, "SearchConnections").IsChecked);
        var status = Find<TextBlock>(settings, "PowerToysInstallStatus");
        if (fail)
        {
            Assert.True(status.IsVisible);
            Assert.Contains("Choose the companion package", status.Text);
            Assert.Contains("danger", status.Classes);
        }
        else Assert.False(status.IsVisible);
        Click(settings, "Cancel");
        Assert.False(d.App.Options.SearchConnections);
    }

    [AvaloniaFact(SkipUnless = nameof(Windows), Skip = "PowerToys setup requires Windows.")]
    public void ClosingSettingsCancelsPendingPowerToysSetupAndPreventsDuplicateRequests()
    {
        using var d = new WindowTests.Desktop();
        var pending = new TaskCompletionSource<PowerToysInstallResult>();
        CancellationToken token = default;
        int requests = 0;
        d.Main.InstallPowerToys = (_, cancellation) =>
        { token = cancellation; requests++; return pending.Task; };
        Click(d.Main, "Settings");
        var settings = Assert.Single(d.Main.OwnedWindows);
        Click(settings, "InstallPowerToys");
        Assert.False(Find<Button>(settings, "InstallPowerToys").IsEnabled);
        Click(settings, "InstallPowerToys");
        Assert.Equal(1, requests);
        settings.Close();
        Assert.True(token.IsCancellationRequested);
        pending.SetResult(PowerToysInstallResult.Included);
        Pump();
        Assert.False(d.App.Options.SearchConnections);
    }
}
