using System.IO.Compression;
using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Kubernetes;
using BoostSSH.Launching;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class LauncherSecurityRegressionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Id() => Guid.NewGuid().ToString();
    private static T Find<T>(Window owner, string id) where T : Control => owner.GetVisualDescendants()
        .OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == id);
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
    private static void Click(Window owner, string id)
    {
        Find<Button>(owner, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private sealed class Clusters(bool failRemoval = false) : IKubeProfiles
    {
        internal KubeProfileView[] Profiles =
        [
            new(Guid.NewGuid(), "Reviewed cluster", [new("reviewed", "default", "https://reviewed.invalid")],
                "reviewed", "default", Release.Auto),
            new(Guid.NewGuid(), "Other cluster", [new("other", "default", "https://other.invalid")],
                "other", "default", Release.Auto)
        ];
        internal readonly List<Guid> Removed = [];
        public KubeProfileView[] List() => Profiles;
        public KubeProfileView Import(byte[] data) => throw new InvalidOperationException("No import expected.");
        public KubeProfileView[] Save(KubeEdit edit) => throw new InvalidOperationException("No save expected.");
        public KubeProfileView[] Remove(Guid id)
        {
            Removed.Add(id);
            if (failRemoval) throw new InvalidOperationException("Synthetic local removal failed.");
            return Profiles = Profiles.Where(profile => profile.Id != id).ToArray();
        }
        public void Close() { }
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token) =>
            throw new InvalidOperationException("A launcher menu must not run a cluster query.");
    }

    [AvaloniaTheory]
    [InlineData("cancel")]
    [InlineData("delete")]
    [InlineData("error")]
    public void ClusterDeletionUsesTheReviewedRowAndNeverChangesTheSshVault(string outcome)
    {
        using var desktop = new WindowTests.Desktop();
        desktop.Account.Edit(state => state.Upsert(new SyncedConnection(Id(), "SSH survivor", "ssh.invalid")));
        byte[] before = desktop.Account.State.Export();
        var clusters = new Clusters(outcome == "error");
        var reviewed = clusters.Profiles[0];
        var other = clusters.Profiles[1];
        var launcher = new Launcher(desktop.App, clusters);
        try
        {
            launcher.Show();
            Pump();
            var list = Find<ListBox>(launcher, "Connections");
            ListBoxItem Row(Guid id) => list.Items.OfType<ListBoxItem>().Single(row =>
                AutomationProperties.GetAutomationId(row) == "Profile-kube:" + id + ":ungrouped");
            list.SelectedItem = Row(reviewed.Id);
            LauncherMenuTests.Choose(launcher, "More", "Delete");
            var prompt = Assert.Single(launcher.OwnedWindows);
            Assert.Contains(prompt.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.Text?.Contains(reviewed.Name, StringComparison.Ordinal) == true);
            Assert.True(Find<Button>(prompt, "Cancel").IsFocused);

            // A changed selection while confirmation is pending must not retarget it.
            list.SelectedItem = Row(other.Id);
            Click(prompt, outcome == "cancel" ? "Cancel" : "Delete");
            if (outcome == "error")
            {
                var warning = Assert.Single(launcher.OwnedWindows);
                Assert.Contains(warning.GetVisualDescendants().OfType<TextBlock>(), text =>
                    text.Text == "Synthetic local removal failed.");
                Click(warning, "OK");
            }
            Assert.Equal(before, desktop.Account.State.Export());
            Assert.Contains(clusters.Profiles, profile => profile.Id == other.Id);
            if (outcome == "cancel") Assert.Empty(clusters.Removed);
            else Assert.Equal(new[] { reviewed.Id }, clusters.Removed);
            Assert.Equal(outcome != "delete", clusters.Profiles.Any(profile => profile.Id == reviewed.Id));
            Assert.Empty(launcher.OwnedWindows);
        }
        finally
        {
            foreach (var child in launcher.OwnedWindows.ToArray()) child.Close();
            launcher.Close();
            Pump();
        }
    }

    [AvaloniaFact]
    public void RefreshAndFoldingInvalidateDestructiveMenusWithoutSelectingAnotherCluster()
    {
        using var desktop = new WindowTests.Desktop();
        var selectedGroup = new SyncedGroup(Id(), "Reviewed group");
        var otherGroup = new SyncedGroup(Id(), "Other group");
        desktop.Account.Edit(state => { state.Upsert(selectedGroup); state.Upsert(otherGroup); });
        var clusters = new Clusters();
        clusters.Profiles[0] = clusters.Profiles[0] with { GroupIds = [selectedGroup.Id] };
        clusters.Profiles[1] = clusters.Profiles[1] with { GroupIds = [otherGroup.Id] };
        var launcher = new Launcher(desktop.App, clusters);
        try
        {
            launcher.Show();
            Pump();
            var list = Find<ListBox>(launcher, "Connections");
            string selectedId = "Profile-kube:" + clusters.Profiles[0].Id + ":" + selectedGroup.Id;
            ListBoxItem SelectedRow() => list.Items.OfType<ListBoxItem>().Single(row =>
                AutomationProperties.GetAutomationId(row) == selectedId);
            list.SelectedItem = SelectedRow();
            Click(launcher, "More");
            var menu = Find<Button>(launcher, "More").ContextMenu!;
            Assert.True(menu.IsOpen);
            desktop.Account.Edit(state => state.Upsert(otherGroup with { Name = "Renamed group" }));
            Pump();
            Assert.False(menu.IsOpen);
            Assert.Null(Find<Button>(launcher, "More").ContextMenu);
            Assert.Equal(selectedId, AutomationProperties.GetAutomationId(Assert.IsType<ListBoxItem>(list.SelectedItem)));
            Click(launcher, "Group-" + otherGroup.Id);
            Assert.Equal(selectedId, AutomationProperties.GetAutomationId(Assert.IsType<ListBoxItem>(list.SelectedItem)));
            Click(launcher, "Group-" + selectedGroup.Id);
            Assert.Equal(selectedGroup.Id, Assert.IsType<ListBoxItem>(list.SelectedItem).Tag);
            Assert.False(Find<Button>(launcher, "More").IsEnabled);
            Assert.Empty(clusters.Removed);
        }
        finally { launcher.Close(); Pump(); }
    }

    [AvaloniaTheory]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("approved")]
    public async Task ExternalStartupRequiresTheCurrentExplicitlyReviewedSnippet(string outcome)
    {
        using var desktop = new WindowTests.Desktop();
        var snippet = new SyncedSnippet(Id(), "Reviewed startup", "echo SYNTHETIC-REVIEWED");
        var saved = new SyncedConnection(Id(), "Saved host", "host.invalid", Username: "alice");
        desktop.Account.Edit(state =>
        {
            state.Upsert(saved);
            if (outcome != "missing") state.Upsert(snippet);
        });
        var request = new LaunchRequest(Guid.NewGuid(), ConnectionId: saved.Id, SnippetId: snippet.Id);
        var launch = desktop.Main.Launch(request);
        Pump();
        var prompt = Assert.Single(desktop.Main.OwnedWindows);
        if (outcome == "missing")
        {
            Assert.Contains(prompt.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.Text == "The selected startup snippet was removed.");
            Click(prompt, "OK");
        }
        else
        {
            Assert.Equal("Startup snippet", prompt.Title);
            Assert.Contains(prompt.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.Text?.Contains(snippet.Content, StringComparison.Ordinal) == true);
            if (outcome == "changed")
                desktop.Account.Edit(state => state.Upsert(snippet with { Content = "echo SYNTHETIC-CHANGED" }));
            Click(prompt, "Run");
            if (outcome == "changed")
            {
                var warning = Assert.Single(desktop.Main.OwnedWindows);
                Assert.Contains(warning.GetVisualDescendants().OfType<TextBlock>(), text =>
                    text.Text?.Contains("changed", StringComparison.OrdinalIgnoreCase) == true);
                Click(warning, "OK");
            }
        }
        await launch.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Empty(desktop.Main.OwnedWindows);
        if (outcome == "approved")
        {
            var open = await desktop.Read(Op.Open);
            Assert.Equal(snippet.Content, open.Start!.Startup);
            Assert.Equal(1, desktop.Store.Get<Dictionary<string, int>>("localOpenCounts")![saved.Id]);
        }
        else Assert.Null(desktop.Store.Get<Dictionary<string, int>>("localOpenCounts"));
    }

    [AvaloniaFact]
    public async Task AssistantApprovalDoesNotConsumeTheUsersPendingTabTargetOrRecordUsage()
    {
        using var desktop = new WindowTests.Desktop();
        var existing = desktop.Add();
        desktop.Main.TargetGroup = existing.Window.Group;
        var saved = new SyncedConnection(Id(), "Saved host", "host.invalid", Username: "alice");
        desktop.Account.Edit(state => state.Upsert(saved));
        saved = Assert.Single(desktop.Account.State.Connections);
        var launch = desktop.Main.Connect(saved, assistant: "Synthetic assistant");
        Pump();
        var prompt = Assert.Single(desktop.Main.OwnedWindows);
        Assert.Equal("Open saved connection?", prompt.Title);
        Click(prompt, "Connect");
        Assert.NotNull(await launch.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.True(Find<Button>(desktop.Main, "CancelNewTab").IsVisible);
        Assert.Null(desktop.Store.Get<Dictionary<string, int>>("localOpenCounts"));
        var open = await desktop.Read(Op.Open);
        Assert.Equal(saved.Host, open.Start!.Host);
        Assert.Null(open.Start.Startup);
    }

    [Theory]
    [InlineData("class")]
    [InlineData("size")]
    public async Task PowerToysPackageRejectionNeverStartsAnInstaller(string invalid)
    {
        using var profile = new ProfileFixture();
        string file = Path.Combine(profile.Folder, "selected.msix");
        if (invalid == "size")
        {
            // No package contents are read or allocated to check the outer file bound.
            using var oversized = File.Create(file);
            oversized.SetLength(512L * 1024 * 1024 + 1);
        }
        else
        {
            var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "CommandPaletteManifest.xml"));
            var server = document.Descendants().Single(element => element.Name.LocalName == "ExeServer");
            server.Elements().Single(element => element.Name.LocalName == "Class")
                .SetAttributeValue("Id", Guid.NewGuid().ToString());
            using var archive = ZipFile.Open(file, ZipArchiveMode.Create);
            using var manifest = new StreamWriter(archive.CreateEntry("AppxManifest.xml").Open());
            manifest.Write(document.ToString());
        }
        int opens = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => PowerToysInstallation.Install(false, profile.Folder, "x64",
            () => Task.FromResult<string?>(file), _ => opens++, Ct));
        Assert.Equal(0, opens);
    }

    [AvaloniaFact]
    public void AFailedPowerToysRequestCannotPublishStatusOrSearchAfterSettingsCloses()
    {
        using var desktop = new WindowTests.Desktop();
        if (!OperatingSystem.IsWindows()) return;
        var completion = new TaskCompletionSource<PowerToysInstallResult>();
        desktop.Main.InstallPowerToys = (_, _) => completion.Task;
        Click(desktop.Main, "Settings");
        var settings = Assert.Single(desktop.Main.OwnedWindows);
        Click(settings, "InstallPowerToys");
        Assert.False(Find<Button>(settings, "InstallPowerToys").IsEnabled);
        settings.Close();
        completion.SetException(new InvalidDataException("Synthetic late setup failure."));
        Pump();
        Assert.Empty(desktop.Main.OwnedWindows);
        Assert.False(desktop.App.Options.SearchConnections);
        Click(desktop.Main, "Settings");
        settings = Assert.Single(desktop.Main.OwnedWindows);
        Assert.False(Find<TextBlock>(settings, "PowerToysInstallStatus").IsVisible);
        Assert.True(Find<Button>(settings, "InstallPowerToys").IsEnabled);
        Click(settings, "Cancel");
    }
}
