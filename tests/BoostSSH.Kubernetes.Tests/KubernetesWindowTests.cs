using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(BoostSSH.Kubernetes.Tests.TestApp))]

namespace BoostSSH.Kubernetes.Tests;

public sealed class TestApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>().UseHeadless(new());
    public override void Initialize() => Styles.Add(new FluentTheme());
}

public sealed class KubernetesWindowTests
{
    private sealed class Fixture : IDisposable
    {
        internal readonly TestFolder Folder = new();
        internal readonly KubernetesWindow Window;
        internal string? Config = KubeConfigTests.Config;

        internal Fixture(RunQuery? run = null, bool seed = false, Func<Task<Stream?>>? pick = null)
        {
            if (seed) new LocalProfiles(Folder.Root).Save([KubeConfigTests.Profile()]);
            Window = new(new KubeProfiles(Folder.Root, run), pick ??
                (() => Task.FromResult<Stream?>(Config == null ? null : new MemoryStream(Encoding.UTF8.GetBytes(Config)))));
            Window.Show();
            Pump();
        }

        internal T Find<T>(string id) where T : Control => Window.GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetAutomationId(c) == "Kube." + id);

        internal static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }

        internal void Click(string id)
        {
            Find<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

        internal string Status => Find<TextBlock>("Status").Text!;
        internal string Output => Find<TextBox>("Output").Text!;

        public void Dispose()
        {
            Window.Close();
            Folder.Dispose();
        }
    }

    [AvaloniaFact]
    public void ImportSelectSaveUpdateRemoveAndChangeOperations()
    {
        using var f = new Fixture();
        Assert.Contains("Import", f.Status);
        var import = f.Find<Button>("Import");
        Assert.True(import.IsFocused);
        Assert.True(import.Bounds.Width >= 110);
        Assert.InRange(import.TranslatePoint(new Point(), f.Window)!.Value.Y, 120, f.Window.Bounds.Height - 50);
        Assert.Contains("accent", f.Find<Button>("Import").Classes);
        Assert.False(f.Find<Button>("Run").IsEffectivelyVisible);
        Assert.False(f.Find<Button>("Remove").IsEffectivelyVisible);
        Assert.False(f.Find<TextBox>("Output").IsEffectivelyVisible);
        f.Click("Import");
        Assert.DoesNotContain("accent", f.Find<Button>("Import").Classes);
        Assert.Contains("accent", f.Find<Button>("Run").Classes);
        Assert.False(f.Find<Button>("Remove").IsEnabled);
        Assert.True(f.Find<TextBox>("Output").IsReadOnly);
        Assert.Equal("Test", f.Find<TextBox>("Name").Text);
        Assert.Equal("dev", f.Find<TextBox>("Namespace").Text);
        f.Find<ComboBox>("Context").SelectedIndex = 1;
        Assert.Equal("default", f.Find<TextBox>("Namespace").Text);
        Assert.Equal("https://other.example.invalid", f.Find<TextBlock>("Server").Text);
        f.Find<TextBox>("Name").Text = " ";
        f.Click("Save");
        Assert.Contains("name", f.Status);
        f.Find<TextBox>("Name").Text = "New profile";
        f.Find<ComboBox>("Client").SelectedIndex = -1;
        f.Click("Save");
        Assert.Contains("available", f.Status);
        f.Find<ComboBox>("Client").SelectedItem = "1.36";
        f.Click("Save");
        var store = new LocalProfiles(f.Folder.Root);
        var profile = Assert.Single(store.Load());
        Assert.Equal("Other", profile.Context);
        Assert.Equal("1.36", profile.Pin);
        Assert.Equal("New profile", profile.Name);
        f.Find<TextBox>("Name").Text = "Changed";
        f.Click("Save");
        Assert.Equal("Changed", Assert.Single(store.Load()).Name);
        f.Find<ComboBox>("Operation").SelectedItem = Operation.PreviousLogs;
        Assert.True(f.Find<TextBox>("Resource").IsEnabled);
        Assert.True(f.Find<TextBox>("Container").IsEnabled);
        f.Find<ComboBox>("Operation").SelectedItem = Operation.HelmHistory;
        Assert.True(f.Find<TextBox>("Resource").IsEnabled);
        Assert.False(f.Find<TextBox>("Container").IsEnabled);
        f.Click("Remove");
        Assert.Single(store.Load());
        var dialog = Assert.Single(f.Window.OwnedWindows);
        Assert.False(dialog.CanResize);
        Assert.False(dialog.CanMaximize);
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), x => x.Text?.Contains("Changed") == true);
        Assert.True(dialog.GetVisualDescendants().OfType<Button>().Single(x =>
            AutomationProperties.GetAutomationId(x) == "Kube.CancelRemove").IsFocused);
        dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        Fixture.Pump();
        Assert.Empty(f.Window.OwnedWindows);
        Assert.Single(store.Load());
        f.Click("Remove");
        var confirm = Assert.Single(f.Window.OwnedWindows).GetVisualDescendants().OfType<Button>().Single(x =>
            AutomationProperties.GetAutomationId(x) == "Kube.ConfirmRemove");
        Assert.Contains("danger", confirm.Classes);
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Fixture.Pump();
        Assert.Empty(store.Load());
        Assert.False(f.Find<TextBox>("Output").IsEffectivelyVisible);
        Assert.Contains("accent", f.Find<Button>("Import").Classes);
    }

    [AvaloniaFact]
    public void CompactAndWideQueriesFitBothThemes()
    {
        using var f = new Fixture(seed: true);
        var window = f.Window;
        f.Find<ComboBox>("Operation").SelectedItem = Operation.PreviousLogs;
        var pod = f.Find<TextBox>("Resource");
        Assert.Equal("Pod name", AutomationProperties.GetName(pod));
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        foreach (bool narrow in new[] { true, false })
        {
            window.RequestedThemeVariant = theme;
            window.Width = narrow ? window.MinWidth : 900;
            window.Height = narrow ? window.MinHeight : 660;
            Fixture.Pump();
            foreach (string id in new[] { "Profiles", "Import", "Save", "Remove", "Operation", "Namespace",
                                         "Resource", "Container", "Run", "Output", "Status" })
            {
                var control = f.Find<Control>(id);
                double left = control.TranslatePoint(new Point(), window)!.Value.X;
                Assert.True(control.IsEffectivelyVisible && left >= 0 && left + control.Bounds.Width <= window.Bounds.Width,
                    $"{id} at {left} + {control.Bounds.Width} in {window.Bounds.Width}");
            }
            double Y(Control control) => control.TranslatePoint(new Point(), window)!.Value.Y;
            Assert.Equal(narrow, Y(pod) > Y(f.Find<ComboBox>("Operation")) + 30);
            Assert.True(f.Find<TextBox>("Output").Bounds.Height >= 70);
            Assert.True(Y(f.Find<TextBlock>("Status")) < window.Bounds.Height);
            Assert.Contains("danger", f.Find<Button>("Remove").Classes);
        }
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public void InvalidTargetsKeepFocusAndValidInputsReachTheIntendedTool()
    {
        Query? observed = null;
        using var f = new Fixture((_, _, query, _, _) =>
        {
            observed = query;
            return Task.FromResult("done");
        }, seed: true);
        var operation = f.Find<ComboBox>("Operation");
        var resource = f.Find<TextBox>("Resource");
        var container = f.Find<TextBox>("Container");
        var ns = f.Find<TextBox>("Namespace");
        ns.Text = "wrong name";
        f.Click("Run");
        Assert.Contains("namespace", f.Status);
        Assert.True(ns.IsFocused);
        ns.Text = "dev";
        operation.SelectedIndex = -1;
        f.Click("Run");
        Assert.True(operation.IsFocused);
        Assert.Contains("operation", f.Status);
        operation.SelectedItem = Operation.Logs;
        f.Click("Run");
        Assert.True(resource.IsFocused);
        Assert.Contains("pod name", f.Status);
        resource.Text = "frontend";
        container.Text = "wrong name";
        f.Click("Run");
        Assert.True(container.IsFocused);
        Assert.Contains("container name", f.Status);
        operation.SelectedItem = Operation.PreviousLogs;
        Assert.Equal("frontend", resource.Text);
        operation.SelectedItem = Operation.HelmHistory;
        Assert.Empty(resource.Text!);
        Assert.Equal("Release name", AutomationProperties.GetName(resource));
        Assert.False(container.IsEffectivelyVisible);
        f.Click("Run");
        Assert.Contains("release name", f.Status);
        Assert.Contains("danger", f.Find<TextBlock>("Status").Classes);
        Assert.Null(observed);
        resource.Text = "project";
        f.Click("Run");
        Assert.Equal(new Query(Operation.HelmHistory, "dev", "project"), observed);
        Assert.Contains("Helm history", f.Status);
        Assert.DoesNotContain("danger", f.Find<TextBlock>("Status").Classes);
    }

    [AvaloniaFact]
    public async Task DownloadPromptNamesTheToolDefaultsToCancelAndHonorsApproval()
    {
        int downloads = 0;
        using var f = new Fixture(async (_, _, _, progress, token) =>
        {
            if (!await progress.ConfirmDownload(new("kubectl", "1.38.0", "dl.k8s.io"), token))
                throw new OperationCanceledException(token);
            downloads++;
            return "done";
        }, seed: true);
        f.Click("Run");
        var prompt = Assert.Single(f.Window.OwnedWindows);
        Assert.False(prompt.CanResize);
        Assert.Contains(prompt.GetVisualDescendants().OfType<TextBlock>(),
            text => text.Text?.Contains("kubectl 1.38.0 from dl.k8s.io") == true);
        Assert.True(prompt.GetVisualDescendants().OfType<Button>().Single(x =>
            AutomationProperties.GetAutomationId(x) == "Kube.CancelDownload").IsFocused);
        prompt.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        Fixture.Pump();
        await Task.Yield();
        Assert.Equal(0, downloads);
        Assert.Contains("cancelled", f.Status);
        f.Click("Run");
        var confirm = Assert.Single(f.Window.OwnedWindows).GetVisualDescendants().OfType<Button>().Single(x =>
            AutomationProperties.GetAutomationId(x) == "Kube.ConfirmDownload");
        Assert.Equal("Download and run", confirm.Content);
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Fixture.Pump();
        await Task.Yield();
        Assert.Equal(1, downloads);
        Assert.Equal("done", f.Output);
    }

    [AvaloniaFact]
    public async Task CancellingRequestClosesPromptAndDeviceRestrictionsAreExplained()
    {
        using var stop = new CancellationTokenSource();
        using var f = new Fixture(async (_, _, _, progress, token) =>
        {
            if (stop.IsCancellationRequested) throw new ToolUnavailableException();
            if (!await progress.ConfirmDownload(new("Helm", "4.3.3", "get.helm.sh"), stop.Token))
                throw new OperationCanceledException(token);
            return "unexpected";
        }, seed: true);
        f.Click("Run");
        Assert.Single(f.Window.OwnedWindows);
        stop.Cancel();
        Fixture.Pump();
        await Task.Yield();
        Assert.Empty(f.Window.OwnedWindows);
        Assert.Empty(f.Output);
        f.Click("Run");
        Assert.Contains("device restrictions", f.Status);
    }

    [AvaloniaFact]
    public void ExistingProfilePinIsReusedWithoutDownloadingAtStartup()
    {
        Query? observed = null;
        using var f = new Fixture((_, _, query, progress, _) =>
        {
            progress.Report("testing");
            observed = query;
            return Task.FromResult("tail output");
        }, seed: true);
        Assert.Null(observed);
        Assert.Equal("Test profile", f.Find<TextBox>("Name").Text);
        f.Find<ComboBox>("Operation").SelectedItem = Operation.Logs;
        f.Find<TextBox>("Resource").Text = "test-pod";
        f.Find<TextBox>("Container").Text = "test-container";
        f.Click("Run");
        Assert.Equal(new Query(Operation.Logs, "dev", "test-pod", "test-container"), observed);
        Assert.Equal("tail output", f.Output);
        Assert.Contains("dev", f.Status);
        Assert.False(f.Find<Button>("Cancel").IsEnabled);
        f.Find<ComboBox>("Context").SelectedIndex = 1;
        Assert.Empty(f.Output);
    }

    [AvaloniaFact]
    public void ResultsBelongOnlyToTheQueryThatProducedThem()
    {
        using var f = new Fixture((_, _, _, _, _) => Task.FromResult("old pod output"), seed: true);
        var operation = f.Find<ComboBox>("Operation");
        operation.SelectedItem = Operation.Logs;
        var target = f.Find<TextBox>("Resource");
        target.Text = "frontend";
        void ChangeQuery(Action edit)
        {
            f.Click("Run");
            Assert.Equal("old pod output", f.Output);
            var status = f.Status;
            edit();
            Assert.Empty(f.Output);
            Assert.NotEqual(status, f.Status);
        }
        ChangeQuery(() => target.Text = "backend");
        ChangeQuery(() => f.Find<TextBox>("Container").Text = "api");
        ChangeQuery(() => f.Find<TextBox>("Namespace").Text = "qa");
        ChangeQuery(() => operation.SelectedItem = Operation.PreviousLogs);
        ChangeQuery(() => f.Find<ComboBox>("Context").SelectedIndex = 1);
    }

    [AvaloniaFact]
    public void InvalidImportsAndNetworkFailuresAreRedacted()
    {
        using var f = new Fixture((_, _, _, _, _) => throw new IOException("sensitive"));
        f.Config = null;
        f.Click("Import");
        Assert.Empty(new LocalProfiles(f.Folder.Root).Load());
        f.Config = "malformed: [";
        f.Click("Import");
        Assert.Contains("Unable", f.Status);
        f.Config = KubeConfigTests.Config.Replace("token: synthetic-token", "exec: {}");
        f.Click("Import");
        Assert.Contains("plugins", f.Status);
        f.Config = KubeConfigTests.Config;
        f.Click("Import");
        f.Click("Run");
        Assert.Contains("Unable", f.Status);
        Assert.DoesNotContain("sensitive", f.Status);
    }

    [AvaloniaFact]
    public async Task PendingImportCannotOverlapAQueryOrApplyAfterCancellation()
    {
        var pending = new TaskCompletionSource<Stream?>();
        int queries = 0, picks = 0;
        using var f = new Fixture((_, _, _, _, _) =>
        {
            queries++;
            return Task.FromResult("old output");
        }, seed: true, pick: () => { picks++; return pending.Task; });
        f.Click("Import");
        Assert.False(f.Find<Button>("Run").IsEffectivelyEnabled);
        Assert.False(f.Find<Button>("Import").IsEffectivelyEnabled);
        f.Click("Run");
        f.Click("Import");
        Assert.Equal(0, queries);
        Assert.Equal(1, picks);
        f.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        using var file = new MemoryStream(Encoding.UTF8.GetBytes(KubeConfigTests.Config));
        pending.SetResult(file);
        await Task.Yield();
        Assert.True(f.Window.IsVisible);
        Assert.False(file.CanRead);
        Assert.Equal("Test profile", f.Find<TextBox>("Name").Text);
        Assert.True(f.Find<Button>("Run").IsEffectivelyEnabled);
        Assert.Contains("cancelled", f.Status);
    }

    [AvaloniaFact]
    public async Task LateCompletionDoesNotPublishACancelledQuery()
    {
        var completion = new TaskCompletionSource<string>();
        using var f = new Fixture((_, _, _, _, _) => completion.Task, seed: true);
        f.Click("Run");
        f.Click("Cancel");
        completion.SetResult("late output");
        await Task.Yield();
        Assert.Empty(f.Output);
        Assert.Contains("cancelled", f.Status);
    }

    [AvaloniaFact]
    public async Task CancelAndClosePropagateToCurrentQuery()
    {
        using var f = new Fixture(async (_, _, _, progress, token) =>
        {
            progress.Report("waiting");
            await Task.Delay(Timeout.Infinite, token);
            return "";
        }, seed: true);
        f.Click("Run");
        Assert.Equal("waiting", f.Status);
        Assert.True(f.Find<Button>("Cancel").IsEnabled);
        Assert.False(f.Find<Button>("Run").IsEnabled);
        f.Click("Run");
        Assert.Equal("waiting", f.Status);
        Assert.False(f.Find<Button>("Import").IsEffectivelyEnabled);
        f.Click("Cancel");
        await Task.Yield();
        Assert.Contains("cancelled", f.Status);
        f.Click("Run");
        f.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        await Task.Yield();
        Assert.True(f.Window.IsVisible);
        Assert.Contains("cancelled", f.Status);
        f.Click("Run");
        f.Window.Close();
        await Task.Yield();
        Assert.False(f.Window.IsVisible);
    }

    [AvaloniaFact]
    public void OnlySavedProfilesOfferAPersonalIconEditor()
    {
        using var folder = new TestFolder();
        var profile = KubeConfigTests.Profile();
        new LocalProfiles(folder.Root).Save([profile]);
        Guid? selected = null;
        var window = new KubernetesWindow(new KubeProfiles(folder.Root), icon: id => new TextBlock { Text = id.ToString() },
            editIcon: (_, id, title, server) =>
            {
                selected = id;
                Assert.Equal(profile.Name, title);
                Assert.Equal(profile.Selected.Server, server);
                return Task.CompletedTask;
            });
        window.Width = window.MinWidth;
        window.Show();
        Fixture.Pump();
        var button = window.GetVisualDescendants().OfType<Button>()
            .Single(c => AutomationProperties.GetAutomationId(c) == "Kube.Icon");
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(profile.Id, selected);
        var combo = window.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => AutomationProperties.GetAutomationId(c) == "Kube.Profiles");
        Fixture.Pump();
        Assert.True(combo.Bounds.Width > 100);
        double right = combo.TranslatePoint(new Point(), window)!.Value.X + combo.Bounds.Width;
        foreach (string id in new[] { "Kube.Icon", "Kube.Import", "Kube.Remove" })
        {
            var item = window.GetVisualDescendants().OfType<Button>().Single(x => AutomationProperties.GetAutomationId(x) == id);
            double left = item.TranslatePoint(new Point(), window)!.Value.X;
            if (id == "Kube.Import")
                Assert.True(item.TranslatePoint(new Point(), window)!.Value.Y >
                            combo.TranslatePoint(new Point(), window)!.Value.Y + combo.Bounds.Height);
            else Assert.True(left > right);
            right = left + item.Bounds.Width;
            Assert.True(right <= window.Bounds.Width);
        }
        combo.SelectedIndex = -1;
        Assert.False(button.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public async Task ModalEntryPointClosesWithoutImportOrToolDownloads()
    {
        using var tmp = new TestFolder();
        var owner = new Window();
        owner.Show();
        var pending = KubernetesWindow.OpenAsync(owner, new KubeProfiles(tmp.Root));
        var dialog = Assert.Single(owner.OwnedWindows);
        Assert.IsType<KubernetesWindow>(dialog);
        dialog.Close();
        await pending;
        Assert.Empty(Directory.GetFiles(tmp.Root, "*", SearchOption.AllDirectories));
        owner.Close();
    }
}
