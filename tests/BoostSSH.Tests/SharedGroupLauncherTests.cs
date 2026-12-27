using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class SharedGroupLauncherTests
{
    private sealed class Clusters(KubeProfileView[] profiles, KubeGroupView[] groups) : IKubeProfiles
    {
        internal KubeEdit? Saved;
        public KubeGroupView[] Groups() => groups;
        public KubeProfileView[] List() => profiles;
        public KubeProfileView Import(byte[] data) => throw new InvalidOperationException("No import expected.");
        public KubeProfileView[] Save(KubeEdit edit)
        {
            Saved = edit;
            profiles = profiles.Select(p => p.Id == edit.Id ? p with { GroupIds = edit.GroupIds } : p).ToArray();
            return profiles;
        }
        public KubeProfileView[] Remove(Guid id) => profiles = profiles.Where(p => p.Id != id).ToArray();
        public void Close() { }
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token) =>
            throw new InvalidOperationException("Opening a saved row must not run a cluster query.");
    }

    private static T Find<T>(Window window, string id) where T : Control => window.GetVisualDescendants()
        .OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == id);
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

    [AvaloniaFact]
    public void CollapsingAClusterGroupMovesSelectionAndDeletingTheClusterPreservesItsSshNeighbour()
    {
        using var desktop = new WindowTests.Desktop();
        var group = new SyncedGroup(Guid.NewGuid().ToString(), "Staging");
        var ssh = new SyncedConnection(Guid.NewGuid().ToString(), "Gateway", "gw.example.invalid");
        desktop.Account.Edit(state => { state.Upsert(group); state.Upsert(ssh); });
        var profile = new KubeProfileView(Guid.NewGuid(), "Staging cluster",
            [new("context", "default", "https://cluster.example.invalid")], "context", "default", Release.Auto)
            { GroupIds = [group.Id] };
        var clusters = new Clusters([profile], []);
        var launcher = new Launcher(desktop.App, clusters);
        launcher.Show();
        Pump();
        try
        {
            var rows = Find<ListBox>(launcher, "Connections");
            string key = $"Profile-kube:{profile.Id}:{group.Id}";
            rows.SelectedItem = Find<ListBoxItem>(launcher, key);
            Click(launcher, "Group-" + group.Id);
            Assert.Equal(group.Id, Assert.IsType<ListBoxItem>(rows.SelectedItem).Tag);
            Assert.False(Find<Button>(launcher, "More").IsEnabled);
            Click(launcher, "Group-" + group.Id);
            rows.SelectedItem = Find<ListBoxItem>(launcher, key);
            Click(launcher, "Group-ungrouped");
            Assert.Same(Find<ListBoxItem>(launcher, key), rows.SelectedItem);
            Click(launcher, "Group-ungrouped");

            LauncherMenuTests.Choose(launcher, "More", "Delete");
            Click(Assert.Single(launcher.OwnedWindows), "Cancel");
            Assert.Equal(profile, Assert.Single(clusters.List()));
            LauncherMenuTests.Choose(launcher, "More", "Delete");
            Click(Assert.Single(launcher.OwnedWindows), "Delete");
            Assert.Empty(clusters.List());
            Assert.Equal(ssh.Id, Assert.Single(desktop.Account.State.Connections).Id);
            Assert.Equal("Profile-" + ssh.Id, AutomationProperties.GetAutomationId(
                Assert.Single(rows.Items.OfType<ListBoxItem>())));
        }
        finally
        {
            foreach (var child in launcher.OwnedWindows.ToArray()) child.Close();
            launcher.Close();
            Pump();
        }
    }

    [AvaloniaFact]
    public void ContractGroupsCombineSearchCountsFoldingAndLocalClusterEditing()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ConnectionGroups.json")));
        using var desktop = new WindowTests.Desktop();
        var data = fixture.RootElement;
        var groups = data.GetProperty("groups").EnumerateArray().Select(row =>
            new KubeGroupView(row.GetProperty("id").GetString()!, row.GetProperty("name").GetString()!)).ToArray();
        desktop.Account.Edit(state =>
        {
            foreach (var group in groups) state.Upsert(new SyncedGroup(group.Id, group.Name));
            state.Upsert(new SyncedConnection(Guid.NewGuid().ToString(), "SSH fixture", "ssh.example.invalid", GroupId: groups[0].Id));
        });
        var profiles = data.GetProperty("connections").EnumerateArray().Where(row => row.GetProperty("kind").GetString() == "kubernetes")
            .Select((row, index) => new KubeProfileView(Guid.Parse(row.GetProperty("id").GetString()!), "Cluster " + index,
                [new("context", "default", "https://cluster.example.invalid")], "context", "default", Release.Auto)
                { GroupIds = row.GetProperty("groupIds").EnumerateArray().Select(id => id.GetString()!).ToArray() }).ToArray();
        var store = new Clusters(profiles, groups);
        var launcher = new Launcher(desktop.App, store) { Width = 560, Height = 740 };
        launcher.Show(); Pump();
        try
        {
            foreach (var count in data.GetProperty("expectedCounts").EnumerateObject())
                Assert.Contains("(" + count.Value.GetInt32() + ")", AutomationProperties.GetName(Find<Button>(launcher, "Group-" + count.Name)));
            var list = Find<ListBox>(launcher, "Connections");
            int Rows() => list.Items.OfType<ListBoxItem>().Count(row => row.Tag is not string);
            Assert.Equal(4, Rows());
            Click(launcher, "Group-" + groups[0].Id);
            Assert.Equal(2, Rows());
            Find<TextBox>(launcher, "Search").Text = "production"; Pump();
            Assert.Equal(2, Rows());
            Find<TextBox>(launcher, "Search").Text = ""; Pump();
            Assert.Equal(2, Rows());
            Click(launcher, "Group-" + groups[0].Id);
            string key = "kube:" + profiles[0].Id + ":" + groups[0].Id;
            Click(launcher, "Connect-" + key);
            var editor = Assert.IsType<KubernetesWindow>(Assert.Single(launcher.OwnedWindows));
            Assert.Equal(profiles[0].Name, Find<TextBox>(editor, "Kube.Name").Text);
            Find<Expander>(editor, "Kube.Groups").IsExpanded = true; Pump();
            Find<CheckBox>(editor, "Kube.Group-" + groups[0].Id).IsChecked = false;
            Click(editor, "Kube.Save");
            Assert.Equal([groups[1].Id], store.Saved!.GroupIds);
            editor.Close(); Pump();
            Assert.Contains("(1)", AutomationProperties.GetName(Find<Button>(launcher, "Group-" + groups[0].Id)));
        }
        finally { foreach (var child in launcher.OwnedWindows.ToArray()) child.Close(); launcher.Close(); Pump(); }
    }
}
