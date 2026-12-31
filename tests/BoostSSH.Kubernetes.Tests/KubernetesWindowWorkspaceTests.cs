using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class KubernetesWindowWorkspaceTests
{
    private sealed class Profiles : IKubeProfiles
    {
        internal readonly KubeProfileView First = Profile("Direct");
        internal KubeProfileView Second = Profile("Remote") with { SshConnectionId = "jump", GroupIds = ["a", "lost"] };
        internal bool Empty, FailSave, Closed;
        internal KubeEdit? Saved;
        internal Func<CancellationToken, Task<Guid>> Connect = _ => Task.FromResult(Guid.NewGuid());
        internal Func<CancellationToken, Task> CheckClient = _ => Task.CompletedTask;
        internal int ClientChecks;
        internal readonly List<KubeEdit> Attempts = [];
        internal readonly List<WorkspaceMessage> Calls = [];
        internal QueryProgress? Progress;
        public bool SupportsRoutedQueries { get; init; }
        internal KubeEdit? QueryProfile;
        internal int Prompts;

        public KubeProfileView Unlock(Guid id, byte[] password)
        {
            Assert.Equal(Second.Id, id);
            Assert.NotEmpty(password);
            Prompts++;
            return Second = Second with { Locked = Prompts == 1, NeedsKeyPassphrase = Prompts == 1,
                PendingMigration = false };
        }

        private static KubeProfileView Profile(string name) => new(Guid.NewGuid(), name,
            [new("Dev", "development", "https://dev.example.invalid"),
             new("Test", "testing", "https://test.example.invalid") { AuthStatus = "Bearer token" }],
            "Dev", "atlas", "1.36") { Generation = Guid.NewGuid() };

        public KubeProfileView[] List() => Empty ? [] : [First, Second];
        public KubeRoute[] Routes() => [new("jump", "Jump host"), new("alternate", "Secondary host")];
        public KubeGroupView[] Groups() => [new("a", "Blue"), new("b", "Green")];
        public KubeProfileView Import(byte[] data) => throw new NotSupportedException();
        public KubeProfileView[] Save(KubeEdit edit)
        {
            if (FailSave) throw new IOException("private detail");
            Saved = edit;
            Second = Second with { Name = edit.Name, Context = edit.Context, Namespace = edit.Namespace,
                Pin = edit.Pin, SshConnectionId = edit.SshConnectionId, GroupIds = edit.GroupIds };
            return List();
        }
        public KubeProfileView[] Remove(Guid id) => [First];
        public void Close() => Closed = true;
        public Task<Guid> ConnectAsync(KubeEdit edit, CancellationToken token)
        {
            Attempts.Add(edit);
            return Connect(token);
        }
        public Task CheckKubectlAsync(CancellationToken token)
        {
            ClientChecks++;
            return CheckClient(token);
        }
        public Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage message, CancellationToken token)
        {
            Calls.Add(message);
            return Task.FromResult(new WorkspaceFrame("result", new JsonObject()));
        }
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
        {
            Progress = progress;
            QueryProfile = edit;
            return Task.FromResult("fixture output");
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly KubernetesWindow Editor;
        internal KubeWorkspaceWindow? Workspace;
        private readonly IDisposable watch;

        internal Fixture(Profiles profiles, Guid? selected = null, bool connect = false, Func<Uri, Task>? guide = null)
        {
            Editor = new(profiles, selected: selected, connect: connect)
            { OpenInstallationGuide = guide ?? (_ => throw new InvalidOperationException("Unexpected guide launch")) };
            watch = Window.WindowOpenedEvent.AddClassHandler<KubeWorkspaceWindow>((window, _) => Workspace = window);
            Editor.Show();
            Pump();
        }

        internal static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }

        internal T Find<T>(string id, Window? owner = null) where T : Control =>
            (owner ?? Editor).GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == "Kube." + id);
        internal string Status => Find<TextBlock>("Status").Text!;
        internal void Click(string id, Window? owner = null)
        {
            Find<Button>(id, owner).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

        public void Dispose()
        {
            watch.Dispose();
            Workspace?.Close();
            Editor.Close();
            Pump();
        }
    }

    [AvaloniaFact]
    public void QuickQueriesAndInfoPreserveTheSelectedSshRoute()
    {
        var profiles = new Profiles { SupportsRoutedQueries = true };
        using var f = new Fixture(profiles, profiles.Second.Id);
        Assert.True(f.Find<Button>("Run").IsEnabled);
        Assert.True(f.Find<Button>("Info").IsEnabled);
        f.Click("Run");
        Assert.Equal("jump", profiles.QueryProfile?.SshConnectionId);
        f.Find<ComboBox>("Route").SelectedIndex = 2;
        f.Click("Info");
        Assert.Equal("alternate", profiles.QueryProfile?.SshConnectionId);
        f.Click("CloseInfo", Assert.Single(f.Editor.OwnedWindows));
        Assert.True(f.Find<Button>("Run").IsEnabled);
        profiles.Second = profiles.Second with { SshConnectionId = "missing" };
        using var blocked = new Fixture(profiles, profiles.Second.Id);
        Assert.False(blocked.Find<Button>("Run").IsEnabled);
        Assert.False(blocked.Find<Button>("Info").IsEnabled);
    }

    [AvaloniaFact]
    public void ChosenProfileOpensIndependentWorkspaceWithUnsavedSelections()
    {
        var profiles = new Profiles();
        var session = Guid.NewGuid();
        profiles.Connect = _ => Task.FromResult(session);
        using var f = new Fixture(profiles, profiles.Second.Id);
        Assert.Equal("Remote", f.Find<TextBox>("Name").Text);
        Assert.Equal("jump", Assert.IsType<KubeRoute>(f.Find<ComboBox>("Route").SelectedItem).Id);
        Assert.False(f.Find<Button>("Run").IsEnabled);
        Assert.False(f.Find<Button>("Info").IsEnabled);
        f.Find<ComboBox>("Context").SelectedIndex = 1;
        f.Find<ComboBox>("Route").SelectedIndex = 2;
        f.Find<ComboBox>("Client").SelectedItem = "1.37";
        f.Find<TextBox>("Name").Text = " Preview ";
        f.Find<TextBox>("Namespace").Text = " qa ";
        f.Click("Workspace");
        var edit = Assert.Single(profiles.Attempts);
        Assert.Equal(profiles.Second.Id, edit.Id);
        Assert.Equal(profiles.Second.Generation, edit.Generation);
        Assert.Equal("alternate", edit.SshConnectionId);
        Assert.Equal("qa", edit.Namespace);
        Assert.Equal("Test", edit.Context);
        Assert.Equal("1.37", edit.Pin);
        Assert.Equal("Preview", edit.Name);
        Assert.Null(profiles.Saved);
        Assert.True(profiles.Closed);
        Assert.False(f.Editor.IsVisible);
        var workspace = Assert.IsType<KubeWorkspaceWindow>(f.Workspace);
        Assert.True(workspace.IsVisible);
        Assert.Contains("Preview", workspace.Title);
        Assert.Contains(workspace.GetVisualDescendants().OfType<TextBlock>(), t =>
            t.Text?.Contains("Secondary host") == true && t.Text.Contains("test.example.invalid"));
        Assert.Contains(profiles.Calls, c => c.Operation == "overview");
        Assert.DoesNotContain(profiles.Calls, c => c.Operation == "close");
        workspace.Close();
        Fixture.Pump();
        Assert.Single(profiles.Calls, c => c.Operation == "close");
        Assert.All(profiles.Calls, c => Assert.Equal(session, c.Session));
    }

    [AvaloniaTheory]
    [InlineData("removed", "SSH route unavailable")]
    [InlineData("tool", "Install kubectl on PATH")]
    [InlineData("invalid", "Profile changed")]
    [InlineData("unexpected", "Could not start")]
    public void FailedConnectionsKeepTheSelectedRouteWithoutRunningDirectQueries(string failure, string expected)
    {
        var profiles = new Profiles();
        if (failure == "removed") profiles.Second = profiles.Second with { SshConnectionId = "removed" };
        profiles.Connect = _ => Task.FromException<Guid>(failure switch
        {
            "removed" => new InvalidDataException(expected),
            "tool" => new ToolUnavailableException(expected),
            "invalid" => new InvalidOperationException(expected),
            _ => new IOException("private details")
        });
        using var f = new Fixture(profiles, profiles.Second.Id);
        var route = f.Find<ComboBox>("Route");
        var selected = Assert.IsType<KubeRoute>(route.SelectedItem);
        if (failure == "removed") Assert.Contains("Missing SSH connection", selected.Name);
        f.Click("Workspace");
        Assert.Equal(profiles.Second.SshConnectionId, Assert.Single(profiles.Attempts).SshConnectionId);
        Assert.Null(f.Workspace);
        Assert.True(f.Editor.IsVisible);
        Assert.Contains(expected, f.Status);
        Assert.DoesNotContain("private details", f.Status);
        Assert.Contains("danger", f.Find<TextBlock>("Status").Classes);
        Assert.True(f.Find<Button>("Workspace").IsEnabled);
        Assert.False(f.Find<Button>("Cancel").IsVisible);
        Assert.False(f.Find<Button>("Run").IsEnabled);
        Assert.False(f.Find<Button>("Info").IsEnabled);
        route.SelectedIndex = 0;
        Assert.True(f.Find<Button>("Run").IsEnabled);
        Assert.True(f.Find<Button>("Info").IsEnabled);
        f.Click("Workspace");
        Assert.Null(profiles.Attempts.Last().SshConnectionId);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelOrCloseWhileConnectingReleasesALateSession(bool close)
    {
        var profiles = new Profiles();
        var pending = new TaskCompletionSource<Guid>();
        var session = Guid.NewGuid();
        CancellationToken stop = default;
        profiles.Connect = token => { stop = token; return pending.Task; };
        using var f = new Fixture(profiles, profiles.First.Id);
        f.Click("Workspace");
        Assert.True(f.Find<Button>("Cancel").IsVisible);
        Assert.False(f.Find<ComboBox>("Route").IsEffectivelyEnabled);
        Assert.False(f.Find<Button>("Workspace").IsEnabled);
        f.Click("Workspace");
        f.Click("Info");
        Assert.Single(profiles.Attempts);
        Assert.Null(profiles.Progress);
        if (close) f.Editor.Close();
        else f.Click("Cancel");
        Assert.True(stop.IsCancellationRequested);
        pending.SetResult(session);
        await Task.Yield();
        Fixture.Pump();
        Assert.Null(f.Workspace);
        var release = Assert.Single(profiles.Calls);
        Assert.Equal("close", release.Operation);
        Assert.Equal(session, release.Session);
        Assert.Equal(!close, f.Editor.IsVisible);
        if (!close)
        {
            Assert.True(f.Find<Button>("Run").IsEnabled);
            Assert.Contains("cancelled", f.Status);
        }
    }

    [AvaloniaTheory]
    [InlineData("Workspace")]
    [InlineData("Run")]
    [InlineData("Info")]
    public async Task DismissingUnlockStopsTheSelectedAction(string action)
    {
        var profiles = new Profiles();
        profiles.Second = profiles.Second with { Locked = true, Protected = true, SshConnectionId = null };
        using var f = new Fixture(profiles, profiles.Second.Id);
        f.Click(action);
        f.Click("CancelUnlock", Assert.Single(f.Editor.OwnedWindows));
        await Task.Yield();
        Fixture.Pump();
        Assert.Empty(profiles.Attempts);
        Assert.Null(profiles.Progress);
        Assert.True(f.Find<Button>(action).IsEnabled);
        Assert.Empty(f.Editor.OwnedWindows);
    }

    [AvaloniaFact]
    public void UnknownProfileCannotOpenAnotherClusterAndInvalidSelectionsCannotOpen()
    {
        var profiles = new Profiles();
        Assert.Throws<InvalidOperationException>(() => new KubernetesWindow(profiles, selected: Guid.NewGuid(), connect: true));
        using var f = new Fixture(profiles);
        Assert.Equal("Direct", f.Find<TextBox>("Name").Text);
        var context = f.Find<ComboBox>("Context");
        context.SelectedIndex = -1;
        f.Click("Workspace");
        Assert.Contains("select a context", f.Status);
        Assert.True(context.IsFocused);
        context.SelectedIndex = 0;
        var route = f.Find<ComboBox>("Route");
        route.SelectedIndex = 1;
        Assert.Contains("SSH route", f.Status);
        route.SelectedIndex = -1;
        f.Click("Workspace");
        Assert.Contains("access route", f.Status);
        Assert.True(route.IsFocused);
        route.SelectedIndex = 0;
        f.Find<TextBox>("Namespace").Text = null;
        f.Click("Workspace");
        Assert.Contains("namespace", f.Status);
        Assert.Empty(profiles.Attempts);
        Assert.Null(f.Workspace);
        Assert.True(f.Find<Button>("Run").IsEnabled);
    }

    [AvaloniaFact]
    public async Task UnlocksMigratingProfileBeforePromptingForTheEncryptedKey()
    {
        var profiles = new Profiles();
        profiles.Second = profiles.Second with { Locked = true, Protected = true, PendingMigration = true, SshConnectionId = null };
        using var f = new Fixture(profiles, profiles.Second.Id);
        f.Find<TextBox>("Namespace").Text = "custom";
        f.Click("Run");
        foreach (string prompt in new[] { "Profile passphrase", "Private key passphrase" })
        {
            var dialog = Assert.Single(f.Editor.OwnedWindows);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == prompt);
            f.Find<TextBox>("UnlockPassphrase", dialog).Text = "test";
            f.Click("Unlock", dialog);
            for (int i = 0; i < 200 && (dialog.IsVisible || f.Editor.OwnedWindows.Count == 0 && profiles.QueryProfile == null); i++)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
                Fixture.Pump();
            }
        }
        Assert.Equal(2, profiles.Prompts);
        Assert.Equal("custom", profiles.QueryProfile!.Namespace);
    }

    [AvaloniaFact]
    public void SavingPreservesGroupChoicesAndRouteAfterAWriteError()
    {
        var profiles = new Profiles { FailSave = true };
        using var f = new Fixture(profiles, profiles.Second.Id);
        f.Find<Expander>("Groups").IsExpanded = true;
        Fixture.Pump();
        var missing = f.Find<CheckBox>("Group-lost");
        Assert.Equal("Deleted group", missing.Content);
        Assert.True(missing.IsChecked);
        Assert.True(f.Find<CheckBox>("Group-a").IsChecked);
        Assert.False(f.Find<CheckBox>("Group-b").IsChecked);
        missing.IsChecked = false;
        f.Find<CheckBox>("Group-b").IsChecked = true;
        f.Find<TextBox>("NewGroups").Text = "Operations,Platform";
        f.Click("Save");
        Assert.Null(profiles.Saved);
        Assert.Contains("Could not save", f.Status);
        Assert.DoesNotContain("private detail", f.Status);
        profiles.FailSave = false;
        f.Click("Save");
        var edit = Assert.IsType<KubeEdit>(profiles.Saved);
        Assert.Equal(new[] { "a", "b" }, edit.GroupIds);
        Assert.Equal(new[] { "Operations", "Platform" }, edit.NewGroupNames);
        Assert.Equal("jump", edit.SshConnectionId);
        f.Find<TextBox>("NewGroups").Text = null;
        f.Click("Save");
        Assert.Empty(profiles.Saved!.NewGroupNames);
    }

    [AvaloniaFact]
    public void EmptyCatalogKeepsImportFocusedAndRejectsStaleActions()
    {
        using var f = new Fixture(new Profiles { Empty = true });
        f.Click("Workspace");
        Assert.Contains("Import a kubeconfig", f.Status);
        Assert.True(f.Find<Button>("Import").IsFocused);
        f.Click("Icon");
        f.Click("Cancel");
        Assert.Null(f.Workspace);
    }

    [AvaloniaFact]
    public void RightToLeftPickerShowsHelmResultsAndIgnoresLateProgress()
    {
        var prior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            var profiles = new Profiles();
            using var f = new Fixture(profiles);
            Assert.Equal(FlowDirection.RightToLeft, f.Editor.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, f.Find<TextBox>("Output").FlowDirection);
            f.Editor.Height = 490;
            f.Editor.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            f.Find<ComboBox>("Operation").SelectedItem = Operation.HelmReleases;
            f.Click("Run");
            Assert.Contains("Helm releases", f.Status);
            profiles.Progress!.Report("stale");
            Assert.Contains("Helm releases", f.Status);
        }
        finally { CultureInfo.CurrentUICulture = prior; }
    }
}
