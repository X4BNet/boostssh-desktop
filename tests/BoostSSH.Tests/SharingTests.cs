using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Sync.Tests;

namespace BoostSSH.Tests;

public sealed class SharingTests
{
    private static T Find<T>(Window owner, string id) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    [AvaloniaFact]
    public async Task ReadOnlyCollectionDisablesPublishingUntilEditorAccessIsRestored()
    {
        var drive = new TestDrive();
        using var transport = new HttpClient(drive);
        using var desktop = new WindowTests.Desktop();
        var account = desktop.Account;
        account.ClientFactory = (_, checkpoint) => new DriveSyncClient(transport, checkpoint);
        account.Edit(s => s.Upsert(new SyncedConnection(Guid.NewGuid().ToString(), "Host", "team.test")));
        await account.Run(true, _ => Task.FromResult<(DriveVault? Vault, string Code)?>(
            (null, DriveSyncClient.NewRecoveryCode())));
        await account.SaveCollection((client, state, ct) =>
            client.CreateCollectionAsync(state, "root", "Team", DriveSyncClient.NewRecoveryCode(), ct));
        var collection = Assert.Single(account.State.Collections);
        var folder = drive.Folders[collection.FolderId];
        LauncherMenuTests.Choose(desktop.Main, "Manage", "Teams");
        var window = Assert.Single(desktop.Main.OwnedWindows);
        var source = Find<ComboBox>(window, "PublishSource");
        var credentials = Find<CheckBox>(window, "IncludeCredentials");
        var publish = Find<Button>(window, "Publish");
        var access = Find<TextBlock>(window, "PublishAccess");
        var refresh = Find<Button>(window, "Load");

        async Task Reload()
        {
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 1000 && !refresh.IsEffectivelyEnabled; i++)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
            Assert.True(refresh.IsEffectivelyEnabled);
        }

        source.SelectedIndex = 0;
        Assert.True(publish.IsEnabled);
        drive.Folders[collection.FolderId] = folder with { Capabilities = new(false, false) };
        await Reload();
        Assert.False(publish.IsEnabled);
        Assert.False(source.IsEnabled);
        Assert.False(credentials.IsEnabled);
        Assert.True(access.IsVisible);
        Assert.Contains("editor access", access.Text);
        publish.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Empty(window.OwnedWindows);

        drive.Folders[collection.FolderId] = folder;
        await Reload();
        Assert.True(publish.IsEnabled);
        Assert.True(source.IsEnabled);
        Assert.True(credentials.IsEnabled);
        Assert.False(access.IsVisible);
        window.Close();
    }
}
