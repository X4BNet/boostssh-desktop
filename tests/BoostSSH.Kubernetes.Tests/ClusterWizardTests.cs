using System.Text;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

[Collection(typeof(ClusterProtectionCollection))]
public sealed class ClusterWizardTests
{
    private const string Multiple = """
        clusters: [{name: a, cluster: {server: 'https://api.example.invalid'}}]
        users:
        - {name: ok, user: {token: fixture}}
        - {name: disabled, user: {exec: {command: ignored}}}
        contexts:
        - {name: first, context: {cluster: a, user: ok}}
        - {name: second, context: {cluster: a, user: ok}}
        - {name: third, context: {cluster: a, user: disabled}}
        current-context: first
        """;

    private static T Item<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == "Kube." + id);
    private static void Click(Window window, string id)
    {
        Dispatcher.UIThread.RunJobs();
        var button = Item<Button>(window, id);
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
    private static async Task Wait(Func<bool> condition)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        while (!condition())
        {
            await Task.Delay(20, stop.Token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ImportOnlyChosenContextsReplaceByIdAndPreserveExistingCredentialsOnCancellation()
    {
        using var tmp = new TestFolder();
        var store = new KubeProfiles(tmp.Root);
        var disk = new LocalProfiles(tmp.Root);
        var window = new KubernetesWindow(store);
        try
        {
            window.Show();
            Click(window, "Setup");
            var wizard = Assert.Single(window.OwnedWindows);
            var paste = Item<TextBox>(wizard, "Paste");
            paste.Text = "unrelated: data";
            Click(wizard, "Preview");
            Assert.False(Item<Button>(wizard, "Create").IsEnabled);
            paste.Text = Multiple;
            Click(wizard, "Preview");
            Assert.True(Item<Button>(wizard, "Create").IsEnabled);
            var choices = wizard.GetVisualDescendants().OfType<CheckBox>().Where(c => c.Content is string).ToList();
            Assert.Equal(2, choices.Count);
            Assert.Contains(wizard.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("disabled") == true);
            choices.First().IsChecked = false;
            Click(wizard, "Create");
            Assert.Empty(store.List());
            foreach (var check in choices) check.IsChecked = true;
            Item<TextBox>(wizard, "Passphrase").Text = "one";
            Click(wizard, "Create");
            Assert.Empty(store.List());
            Item<TextBox>(wizard, "Passphrase").Text = "";
            Click(wizard, "Create");
            await Wait(() => !wizard.IsVisible);
            Assert.Equal(2, store.List().Length);
            var previous = store.List().Single(p => p.Context == "first");
            Click(window, "Setup");
            wizard = Assert.Single(window.OwnedWindows);
            Item<TextBox>(wizard, "Paste").Text = Multiple.Replace("fixture", "rotated");
            Click(wizard, "Preview");
            Item<ComboBox>(wizard, "Replace.0").SelectedIndex = 1;
            Click(wizard, "Create");
            await Wait(() => !wizard.IsVisible);
            var after = disk.Load();
            Assert.Equal(2, after.Length);
            Assert.Equal("rotated", after.Single(p => p.Id == previous.Id).Selected.Token);
            Assert.Equal("fixture", after.Single(p => p.Id != previous.Id).Selected.Token);
            Click(window, "Setup");
            wizard = Assert.Single(window.OwnedWindows);
            Item<TextBox>(wizard, "Paste").Text = Multiple;
            Click(wizard, "Preview");
            Item<ComboBox>(wizard, "Replace.0").SelectedIndex = 1;
            Click(wizard, "CancelSetup");
            Assert.Equal("rotated", disk.Load().Single(p => p.Id == previous.Id).Selected.Token);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task FolderReviewReadsOnlyOneChosenConfigAndCancellingNeverCreatesAProfile()
    {
        using var tmp = new TestFolder();
        var store = new KubeProfiles(tmp.Root);
        var opened = new List<string>();
        string[]? names = null;
        async IAsyncEnumerable<KubeWorkspaceWindow.LocalFile> Enumerate(string[] entries)
        {
            await Task.Yield();
            foreach (var name in entries)
            {
                Task<Stream> Read()
                {
                    opened.Add(name);
                    return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(Multiple)));
                }
                yield return new(name, null, Read, () => throw new InvalidOperationException());
            }
        }
        var window = new KubernetesWindow(store)
        {
            PickImportFolder = _ => Task.FromResult(names == null ? null : Enumerate(names))
        };
        try
        {
            window.Show();
            Click(window, "Setup");
            var wizard = Assert.Single(window.OwnedWindows);
            Click(wizard, "Folder");
            Assert.Empty(wizard.OwnedWindows);
            names = ["launch.exe", "README.md"];
            Click(wizard, "Folder");
            await Wait(() => wizard.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("no kubeconfig") == true));
            names = ["dev.yaml", "config", "prod.json", "no.txt"];
            Click(wizard, "Folder");
            await Wait(() => wizard.OwnedWindows.Count > 0);
            Assert.Single(wizard.OwnedWindows).Close();
            Assert.Empty(opened);
            Click(wizard, "Folder");
            await Wait(() => wizard.OwnedWindows.Count > 0);
            var choice = Assert.Single(wizard.OwnedWindows);
            var list = choice.GetVisualDescendants().OfType<ListBox>().Single();
            Assert.Equal(new[] { "config", "dev.yaml", "prod.json" }, list.Items.Cast<string>());
            list.SelectedIndex = 1;
            Click(choice, "OpenFromFolder");
            await Wait(() => Item<Button>(wizard, "Create").IsEnabled);
            Assert.Equal("dev.yaml", Assert.Single(opened));
            Click(wizard, "CancelSetup");
            Assert.Empty(store.List());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task FileChooserSupportsConfigAndBearerTokenAndRejectsBinaryData()
    {
        using var tmp = new TestFolder();
        var store = new KubeProfiles(tmp.Root);
        var picker = new PodToolPanelTests.Files();
        var window = new KubernetesWindow(store) { PickImportFile = picker.Select };
        try
        {
            window.Show();
            Click(window, "Setup");
            var wizard = Assert.Single(window.OwnedWindows);
            Click(wizard, "Browse");
            Assert.False(Item<Button>(wizard, "Create").IsEnabled);
            picker.Open = Path.Combine(tmp.Root, "config");
            File.WriteAllBytes(picker.Open, [0xfe, 0xff]);
            Click(wizard, "Browse");
            await Wait(() => wizard.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("UTF-8") == true));
            File.WriteAllText(picker.Open, Multiple);
            Click(wizard, "Browse");
            await Wait(() => Item<Button>(wizard, "Create").IsEnabled);
            Assert.Empty(store.List());
            Click(wizard, "Manual");
            picker.Open = null;
            Click(wizard, "BrowseToken");
            Assert.True(string.IsNullOrEmpty(Item<TextBox>(wizard, "Token").Text));
            picker.Open = Path.Combine(tmp.Root, "token");
            File.WriteAllText(picker.Open, " token-from-file\n");
            Click(wizard, "BrowseToken");
            await Wait(() => Item<TextBox>(wizard, "Token").Text == "token-from-file");
            Item<TextBox>(wizard, "ManualName").Text = "manual";
            Item<TextBox>(wizard, "ManualServer").Text = "https://api.example.invalid";
            Click(wizard, "Create");
            await Wait(() => !wizard.IsVisible);
            Assert.Equal("token-from-file", Assert.Single(new LocalProfiles(tmp.Root).Load()).Selected.Token);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ManualOidcIsExplicitAndNoBrowserIsStartedByImportingOrEditing()
    {
        using var tmp = new TestFolder();
        var store = new KubeProfiles(tmp.Root);
        var window = new KubernetesWindow(store);
        try
        {
            window.Show();
            Click(window, "Setup");
            var wizard = Assert.Single(window.OwnedWindows);
            Click(wizard, "Manual");
            Click(wizard, "Create");
            Assert.Empty(store.List());
            Item<TextBox>(wizard, "ManualName").Text = "test";
            Item<TextBox>(wizard, "ManualServer").Text = "https://api.example.invalid";
            Item<TextBox>(wizard, "ManualNamespace").Text = "lab";
            Item<TextBox>(wizard, "TlsName").Text = "api.alt.example.invalid";
            Item<ComboBox>(wizard, "Authentication").SelectedIndex = 1;
            Click(wizard, "Create");
            Assert.Empty(store.List());
            Item<CheckBox>(wizard, "Insecure").IsChecked = true;
            Item<ComboBox>(wizard, "Authentication").SelectedIndex = 2;
            Assert.False(Item<CheckBox>(wizard, "Insecure").IsChecked);
            Assert.False(Item<CheckBox>(wizard, "Insecure").IsVisible);
            Item<TextBox>(wizard, "Issuer").Text = "https://issuer.example.invalid";
            Item<TextBox>(wizard, "ClientId").Text = "client";
            Click(wizard, "Create");
            await Wait(() => !wizard.IsVisible);
            var created = Assert.Single(store.List());
            Assert.Equal("api.alt.example.invalid", created.Selected.TlsName);
            Assert.Equal("lab", created.Namespace);
            Assert.Contains("OpenID", created.Selected.AuthStatus);
            Assert.DoesNotContain("issuer.example.invalid", JsonSerializer.Serialize(created));
            Assert.Null(Assert.Single(new LocalProfiles(tmp.Root).Load()).Selected.Token);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ApplyingOrRemovingProtectionRequiresExplicitInteraction()
    {
        using var tmp = new TestFolder();
        var store = new KubeProfiles(tmp.Root);
        var config = Multiple.Replace("exec: {command: ignored}", "token: ok");
        var view = store.Import(Encoding.UTF8.GetBytes(config));
        store.Save(new(view.Id, view.Name, view.Context, view.Namespace, view.Pin));
        var window = new KubernetesWindow(store);
        try
        {
            window.Show();
            Click(window, "Protection");
            var dialog = Assert.Single(window.OwnedWindows);
            Item<TextBox>(dialog, "ProtectPassphrase").Text = "fixture";
            Click(dialog, "ProtectApply");
            Assert.False(Assert.Single(store.List()).Protected);
            Item<TextBox>(dialog, "ProtectRepeat").Text = "fixture";
            Click(dialog, "ProtectApply");
            await Wait(() => Item<TextBlock>(window, "Status").Text?.Contains("passphrase saved") == true);
            Assert.True(Assert.Single(store.List()).Protected);
            window.Close();
            Assert.True(Assert.Single(store.List()).Locked);
            window = new KubernetesWindow(store);
            window.Show();
            Click(window, "Protection");
            dialog = Assert.Single(window.OwnedWindows);
            Click(dialog, "CancelUnlock");
            Assert.True(Assert.Single(store.List()).Locked);
            Click(window, "Protection");
            dialog = Assert.Single(window.OwnedWindows);
            Item<TextBox>(dialog, "UnlockPassphrase").Text = "wrong";
            Click(dialog, "Unlock");
            await Wait(() => dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("Unable to unlock") == true));
            Assert.True(Assert.Single(store.List()).Locked);
            Item<TextBox>(dialog, "UnlockPassphrase").Text = "fixture";
            Click(dialog, "Unlock");
            await Wait(() => !dialog.IsVisible && window.OwnedWindows.Count == 1);
            dialog = Assert.Single(window.OwnedWindows);
            Click(dialog, "ProtectRemove");
            Click(Assert.Single(window.OwnedWindows), "CancelRemoveProtection");
            Assert.True(Assert.Single(store.List()).Protected);
            Click(window, "Protection");
            Click(Assert.Single(window.OwnedWindows), "ProtectRemove");
            Click(Assert.Single(window.OwnedWindows), "ConfirmRemoveProtection");
            await Wait(() => Item<TextBlock>(window, "Status").Text?.Contains("passphrase removed") == true);
            Assert.False(Assert.Single(store.List()).Protected);
        }
        finally { window.Close(); }
    }
}
