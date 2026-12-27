using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

// Use the production broker channel with a synthetic responder. No real
// profile, external agent listener, shell launch, clipboard or export.
public sealed class AgentWindowsTests
{
    internal sealed class Fixture : IDisposable
    {
        // Real links are initialized before Avalonia starts. Never capture
        // its UI context for the pipe writer which services synchronous calls.
        private readonly PipePair pair;
        private readonly BrokerChannel server;
        internal readonly BrokerChannel Api;
        internal readonly Profiles Profiles;
        internal readonly Window Owner = new();
        internal readonly Account Account;
        internal AgentIdentity[] Keys;
        internal AgentIdentity[] External = [new("SHA256:a", "Work laptop", "SHA256:a"), new("SHA256:b", "Hardware key", "SHA256:b")];
        internal ForwardChoice SavedForward = ForwardChoice.Off;
        internal TaskCompletionSource? PendingPreview;
        internal AgentSettings Config = AgentSettings.Default;
        internal RequestForwarding? Asked;
        internal ForwardGrant? Grant;
        internal ExportAliases? Export;
        internal volatile bool Shell;
        internal string? Failure;
        internal int Saves;
        internal readonly SyncState State = SyncState.CreateLocal();
        private long revision;

        public Fixture(int count = 2)
        {
            var context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try { pair = new PipePair(); }
            finally { SynchronizationContext.SetSynchronizationContext(context); }
            Keys = Enumerable.Range(1, count).Select(i =>
                new AgentIdentity(Guid.NewGuid().ToString(), "Synthetic key " + i, "SHA256:fixture" + i, "v" + i)).ToArray();
            foreach (var key in Keys) State.Upsert(new SyncedIdentity(key.Id, key.Label, "operator"));
            server = new(pair.A);
            Api = new(pair.B);
            server.Listen(async (method, data) =>
            {
                var result = Respond(method, data);
                if (method == "forward.get" && Asked?.Origin != null && PendingPreview is { } pending)
                    await pending.Task.ConfigureAwait(false);
                return result;
            });
            Api.Listen((_, _) => throw new InvalidDataException());
            Profiles = new(Api);
            Account = new(Profiles);
            Owner.Show();
        }

        internal SyncedConnection Add(string? via = null, string protocol = "ssh", bool linked = true)
        {
            var target = new SyncedConnection(Guid.NewGuid().ToString(), "Example", "example.invalid",
                Username: "operator", Protocol: protocol, IdentityId: linked ? Keys[0].Id : null, ViaId: via);
            State.Upsert(target);
            Account.RefreshBroker();
            return target;
        }

        private object? Respond(string op, JsonElement json)
        {
            if (Failure == op) throw new InvalidOperationException("Test decline");
            switch (op)
            {
                case "setting.read": return null;
                case "setting.write": return true;
                case "agent.get": return Config;
                case "agent.keys": return Keys;
                case "agent.save":
                    Config = json.Deserialize<AgentSettings>()!;
                    Interlocked.Increment(ref Saves);
                    return Config;
                case "aliases":
                    Export = json.Deserialize<ExportAliases>();
                    return @"C:\test's\config";
                case "wsl.install": return "example setup command";
                case "shell": Shell = true; return true;
                case "forward.get":
                    Asked = json.Deserialize<RequestForwarding>()!;
                    return new AgentPicker(SavedForward, Asked.Origin == null ? Keys : External);
                case "forward.save":
                    Grant = json.Deserialize<ForwardGrant>();
                    return true;
                case "edit":
                    foreach (var edit in json.Deserialize<EditBatch>()!.Changes) edit.Apply(State);
                    goto case "view";
                case "view": return new AccountView(State.Export(), false, "Local test", false, ++revision);
                default: throw new InvalidOperationException("Unexpected operation " + op);
            }
        }
        public void Dispose()
        {
            Owner.Close();
            Pump();
            Account.Dispose();
            Profiles.Dispose();
            Api.Dispose();
            server.Dispose();
            pair.Dispose();
        }
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
    private static async Task Until(Func<bool> ready)
    {
        for (int i = 0; i < 300 && !ready(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            Pump();
        }
        Pump();
        Assert.True(ready());
    }
    private static async Task<Window> Child(Window owner)
    {
        await Until(() => owner.OwnedWindows.Any());
        var dialog = Assert.Single(owner.OwnedWindows);
        Assert.False(dialog.CanResize);
        bool settings = AutomationProperties.GetAutomationId(dialog) == "SettingsDialog";
        Assert.InRange(dialog.Width, 320, settings ? 900 : 580);
        Assert.InRange(dialog.MaxHeight, 200, settings ? 740 : 690);
        return dialog;
    }
    private static T Find<T>(Window w, string id) where T : Control =>
        w.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == id);
    private static void Click(Window w, string id)
    {
        var button = Find<Button>(w, id);
        Assert.True(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, id);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }
    private static void Check(Window w, string id, bool on = true)
    {
        Find<CheckBox>(w, id).IsChecked = on;
        Pump();
    }
    private static async Task Finish(Task pending)
    {
        await Until(() => pending.IsCompleted);
        await pending;
    }

    [AvaloniaFact]
    public async Task LauncherSettingsEmbedsLocalAgentWithSeparateBoundedLists()
    {
        using var f = new Fixture(40);
        var app = (App)Application.Current!;
        app.InitializeProfile(f.Profiles);
        app.ShowLauncher();
        Pump();
        var launcher = app.Launcher!;
        try
        {
            Click(launcher, "Settings");
            var settings = await Child(launcher);
            if (!OperatingSystem.IsWindows())
            {
                Assert.DoesNotContain(settings.GetVisualDescendants().OfType<Button>(),
                    x => AutomationProperties.GetAutomationId(x) == "SshAgent");
                settings.Close();
                return;
            }
            var navigation = Find<TabControl>(settings, "SettingsTabs");
            navigation.SelectedItem = Find<TabItem>(settings, "SettingsAgent");
            await Until(() => settings.GetVisualDescendants().OfType<CheckBox>()
                .Any(c => AutomationProperties.GetAutomationId(c) == "EnableWindowsAgent"));
            Assert.Empty(settings.OwnedWindows);
            var win = settings;
            Assert.False(Find<Button>(win, "TrustedShell").IsEffectivelyVisible);
            Check(win, "EnableWindowsAgent");
            var native = Find<ScrollViewer>(win, "WindowsAgentKeys");
            Assert.Equal(245, native.MaxHeight);
            Check(win, "EnableWslAgent");
            var linux = Find<ScrollViewer>(win, "WslAgentKeys");
            foreach (var list in new[] { native, linux })
            {
                Assert.Equal(110, list.MaxHeight);
                Assert.True(list.Extent.Height > list.Viewport.Height);
            }
            Check(win, "WindowsKey" + f.Keys[0].Id);
            Check(win, "WslKey" + f.Keys[1].Id);
            Click(win, "ApplyAgent");
            await Until(() => Find<Button>(win, "TrustedShell").IsEffectivelyVisible);
            Assert.Equal(f.Keys[0].Id, Assert.Single(f.Config.Keys));
            Assert.Equal(f.Keys[1].Id, Assert.Single(f.Config.WslKeys));
            Assert.InRange(win.Bounds.Height, 200, 740);
            Click(win, "TrustedShell");
            await Until(() => f.Shell);
            Check(win, "WindowsKey" + f.Keys[2].Id);
            Assert.False(Find<Button>(win, "WindowsAgentSetup").IsEffectivelyVisible);
            Assert.Contains("Apply changes", Find<TextBlock>(win, "AgentStatus").Text);
            Check(win, "EnableWindowsAgent", false);
            Check(win, "EnableWslAgent", false);
            Click(win, "ApplyAgent");
            await Until(() => f.Saves == 2 && Find<TextBlock>(win, "AgentStatus").Text == "Local agent disabled.");
            Assert.False(f.Config.Windows || f.Config.Wsl);
            Check(win, "EnableWindowsAgent");
            Check(win, "WindowsKey" + f.Keys[0].Id);
            Check(win, "WindowsKey" + f.Keys[2].Id, false);
            Click(win, "SaveSettings");
            await Until(() => !settings.IsVisible);
            Assert.Equal(3, f.Saves);
            Assert.True(f.Config.Windows);
            Assert.Equal(f.Keys[0].Id, Assert.Single(f.Config.Keys));
        }
        finally { launcher.Close(); Pump(); app.Account.Dispose(); }
    }

    [AvaloniaFact]
    public async Task EmbeddedAgentRetriesLoadingAndRestoresEditingAfterASaveFailure()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var host = new AgentSettingsHost(f.Owner, f.Account);
        f.Owner.Content = host.Body;
        f.Failure = "agent.get";
        await host.Load();
        Assert.True(Find<Button>(f.Owner, "RetryAgentSettings").IsEnabled);
        f.Failure = null;
        Click(f.Owner, "RetryAgentSettings");
        await Until(() => f.Owner.GetVisualDescendants().OfType<CheckBox>().Any(control =>
            AutomationProperties.GetAutomationId(control) == "EnableWindowsAgent"));
        await host.Load();
        Assert.Single(host.Body.Children);
        Check(f.Owner, "EnableWindowsAgent");
        Check(f.Owner, "WindowsKey" + f.Keys[0].Id);
        f.Failure = "agent.save";
        await Assert.ThrowsAsync<InvalidOperationException>(host.Save);
        Assert.True(host.Body.IsEnabled);
        f.Failure = null;
        await host.Save();
        Assert.True(f.Config.Windows);
        Assert.Equal(f.Keys[0].Id, Assert.Single(f.Config.Keys));
        Assert.Equal(1, f.Saves);
    }

    [AvaloniaFact]
    public async Task ForwardsHandleEmptyUnavailableKeysAndScope()
    {
        using var f = new Fixture(0);
        var pending = AgentWindows.Forward(f.Owner, f.Api, null, "team", new ForwardChoice(AgentMode.Selected, ["removed"]));
        var window = await Child(f.Owner);
        Assert.Equal(new RequestForwarding("", "team"), f.Asked);
        var save = Find<Button>(window, "ForwardSave");
        var status = Find<TextBlock>(window, "ForwardStatus");
        Assert.Contains("Import a private key", status.Text);
        Assert.Contains("danger", status.Classes);
        Assert.False(save.IsEnabled);
        var mode = Find<ComboBox>(window, "ForwardMode");
        mode.SelectedIndex = 2;
        Assert.False(save.IsEnabled);
        Assert.False(Find<ScrollViewer>(window, "ForwardKeyList").IsVisible);
        mode.SelectedIndex = 0;
        Click(window, "ForwardSave");
        await Finish(pending);
        Assert.Equal(AgentMode.Off, (await pending)!.Mode);
        pending = AgentWindows.Forward(f.Owner, f.Api, "test");
        window = await Child(f.Owner);
        Click(window, "Cancel");
        Assert.Null(await pending);
    }

    [AvaloniaFact]
    public async Task HostedAllShowsEligibleFingerprintsAndExcludesUnavailableIdentities()
    {
        using var f = new Fixture();
        f.Keys[1] = f.Keys[1] with { Fingerprint = "Key unavailable · check the saved passphrase" };
        f.SavedForward = new(AgentMode.Selected, [f.Keys[1].Id]);
        var pending = AgentWindows.Forward(f.Owner, f.Api, "test");
        var win = await Child(f.Owner);
        var status = Find<TextBlock>(win, "ForwardStatus");
        Assert.Contains("1 eligible key.", status.Text);
        Assert.Contains("1 unavailable", status.Text);
        Assert.False(Find<Button>(win, "ForwardPreview").IsEffectivelyVisible);
        var only = Assert.Single(win.GetVisualDescendants().OfType<CheckBox>());
        Assert.Equal(f.Keys[0].Id, only.Tag);
        Assert.False(only.IsChecked);
        Click(win, "ForwardSave");
        Click(await Child(win), "OK");
        Find<ComboBox>(win, "ForwardMode").SelectedIndex = 2;
        Pump();
        var rows = Find<ScrollViewer>(win, "ForwardKeyList");
        Assert.True(rows.IsEffectivelyVisible);
        var text = rows.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text).ToArray();
        Assert.Contains(f.Keys[0].Label, text);
        Assert.Contains(f.Keys[0].Fingerprint, text);
        Assert.DoesNotContain(f.Keys[1].Label, text);
        Click(win, "ForwardSave");
        await Finish(pending);
        Assert.Equal(AgentMode.All, (await pending)!.Mode);
        Assert.Null((await pending)!.Origin);
    }

    [AvaloniaFact]
    public async Task UnusableHostedKeysDoNotPreventReviewingAnExternalAgent()
    {
        using var f = new Fixture();
        f.Keys = [f.Keys[0] with { Fingerprint = "SHA256:" }, f.Keys[1] with { Fingerprint = "Unavailable" }];
        f.External = [new("agent-id", "External key", "agent-fingerprint")];
        f.SavedForward = new(AgentMode.All, []);
        var pending = AgentWindows.Forward(f.Owner, f.Api, "test");
        var win = await Child(f.Owner);
        var status = Find<TextBlock>(win, "ForwardStatus");
        var save = Find<Button>(win, "ForwardSave");
        Assert.Contains("No usable", status.Text);
        Assert.Contains("passphrases", status.Text);
        Assert.False(save.IsEnabled);
        Find<ComboBox>(win, "ForwardMode").SelectedIndex = 1;
        Assert.False(save.IsEnabled);
        Find<ComboBox>(win, "ForwardSource").SelectedIndex = 1;
        Pump();
        Assert.DoesNotContain("danger", status.Classes);
        Click(win, "ForwardPreview");
        await Until(() => save.IsEnabled);
        Check(win, "ForwardKeyagent-id");
        Click(win, "ForwardSave");
        await Finish(pending);
        Assert.Equal("agent-id", Assert.Single((await pending)!.Keys));
    }

    [AvaloniaFact]
    public async Task PreviewingSystemKeysKeepsSelectionsSeparateAndSavesOnlyFingerprints()
    {
        using var f = new Fixture();
        var target = f.Add();
        var pending = Editors.Profile(f.Owner, f.Account, target);
        var form = await Child(f.Owner);
        Click(form, "ForwardKeys");
        var win = await Child(form);
        var source = Find<ComboBox>(win, "ForwardSource");
        Assert.False(source.IsEffectivelyVisible);
        Assert.Equal(OperatingSystem.IsWindows() ? 3 : 2, source.ItemCount);
        Find<ComboBox>(win, "ForwardMode").SelectedIndex = 1;
        Pump();
        Check(win, "ForwardKey" + f.Keys[0].Id);
        source.SelectedIndex = 1;
        Pump();
        Assert.Null(f.Asked!.Origin);
        Assert.False(Find<Button>(win, "ForwardSave").IsEnabled);
        Assert.Contains("external agent", Find<TextBlock>(win, "ForwardWarning").Text);
        Click(win, "ForwardPreview");
        await Until(() => Find<Button>(win, "ForwardSave").IsEnabled);
        Assert.Equal(new AgentOrigin(AgentSource.System), f.Asked.Origin);
        Check(win, "ForwardKeySHA256:b");
        source.SelectedIndex = 0;
        Pump();
        Assert.True(Find<CheckBox>(win, "ForwardKey" + f.Keys[0].Id).IsChecked);
        source.SelectedIndex = 1;
        Pump();
        Click(win, "ForwardPreview");
        await Until(() => Find<Button>(win, "ForwardSave").IsEnabled);
        Assert.True(Find<CheckBox>(win, "ForwardKeySHA256:b").IsChecked);
        Click(win, "ForwardSave");
        await Until(() => Find<Button>(form, "ForwardKeys").Content!.ToString()!.Contains("1 system key"));
        Assert.Null(f.Grant);
        Click(form, "SaveProfile");
        await Finish(pending);
        Assert.Equal(new AgentOrigin(AgentSource.System), f.Grant!.Choice.Origin);
        Assert.Equal("SHA256:b", Assert.Single(f.Grant.Choice.Keys));
    }

    [AvaloniaFact]
    public async Task SavedNativeForwardingCanBeDisabledEvenWhenAgentIsUnavailable()
    {
        using var f = new Fixture();
        f.SavedForward = new(AgentMode.Selected, ["SHA256:b"], new(AgentSource.System));
        var pending = AgentWindows.Forward(f.Owner, f.Api, "target", "team");
        var win = await Child(f.Owner);
        Assert.Equal(new RequestForwarding("target", "team"), f.Asked);
        Assert.Equal(1, Find<ComboBox>(win, "ForwardSource").SelectedIndex);
        f.Failure = "forward.get";
        Click(win, "ForwardPreview");
        var status = Find<TextBlock>(win, "ForwardStatus");
        await Until(() => status.Text == "Test decline");
        Assert.False(Find<Button>(win, "ForwardSave").IsEnabled);
        Find<ComboBox>(win, "ForwardMode").SelectedIndex = 0;
        Click(win, "ForwardSave");
        await Finish(pending);
        Assert.Equal(AgentMode.Off, (await pending)!.Mode);
        Assert.Null((await pending)!.Origin);
    }

    [AvaloniaFact]
    public async Task NativeReviewHandlesEmptyAgentsAndRestoresSavedFingerprints()
    {
        using var f = new Fixture();
        var origin = new AgentOrigin(AgentSource.System);
        f.SavedForward = new(AgentMode.Selected, ["SHA256:a"], origin);
        var pending = AgentWindows.Forward(f.Owner, f.Api, "target", "team");
        var win = await Child(f.Owner);
        var keys = f.External;
        f.External = [];
        Click(win, "ForwardPreview");
        var status = Find<TextBlock>(win, "ForwardStatus");
        await Until(() => status.Text!.Contains("No keys"));
        Assert.False(Find<Button>(win, "ForwardSave").IsEnabled);
        f.External = [keys[0]];
        Click(win, "ForwardPreview");
        await Until(() => Find<Button>(win, "ForwardSave").IsEnabled);
        Assert.Equal(new RequestForwarding("target", "team", origin), f.Asked);
        Assert.True(Find<CheckBox>(win, "ForwardKeySHA256:a").IsChecked);
        Find<ComboBox>(win, "ForwardMode").SelectedIndex = 2;
        Pump();
        Assert.Contains(win.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "SHA256:a");
        Click(win, "ForwardSave");
        await Finish(pending);
        var result = (await pending)!;
        Assert.Equal(origin, result.Origin);
        Assert.Equal(AgentMode.All, result.Mode);
        Assert.Empty(result.Keys);
    }

    [AvaloniaFact]
    public async Task ChangingTheSourceCancelsAStaleNativePreview()
    {
        using var f = new Fixture();
        f.SavedForward = new(AgentMode.Selected, [], new(AgentSource.System));
        var pending = AgentWindows.Forward(f.Owner, f.Api, "target");
        var win = await Child(f.Owner);
        f.PendingPreview = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Click(win, "ForwardPreview");
            await Until(() => f.Asked?.Origin != null);
            Assert.False(Find<Button>(win, "ForwardPreview").IsEnabled);
            Find<ComboBox>(win, "ForwardSource").SelectedIndex = 0;
            Pump();
        }
        finally { f.PendingPreview.TrySetResult(); }
        Check(win, "ForwardKey" + f.Keys[1].Id);
        Click(win, "ForwardSave");
        await Finish(pending);
        Assert.Null((await pending)!.Origin);
        Assert.Equal(f.Keys[1].Id, Assert.Single((await pending)!.Keys));
    }

    [AvaloniaFact]
    public async Task WslRequiresExplicitDistroAndSocketAndInvalidatesOldSelections()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var pending = AgentWindows.Forward(f.Owner, f.Api, "target", "team");
        var win = await Child(f.Owner);
        Find<ComboBox>(win, "ForwardMode").SelectedIndex = 1;
        Find<ComboBox>(win, "ForwardSource").SelectedIndex = 2;
        Pump();
        var command = Find<TextBox>(win, "ForwardWslCommand");
        Assert.True(command.IsReadOnly);
        Assert.Contains("$WSL_DISTRO_NAME", command.Text);
        Assert.Contains("$SSH_AUTH_SOCK", command.Text);
        var distro = Find<TextBox>(win, "ForwardDistro");
        var socket = Find<TextBox>(win, "ForwardSocket");
        var preview = Find<Button>(win, "ForwardPreview");
        var save = Find<Button>(win, "ForwardSave");
        Assert.False(preview.IsEnabled);
        distro.Text = "Ubuntu";
        socket.Text = "relative";
        Pump();
        Assert.False(preview.IsEnabled);
        socket.Text = "/run/user/1000/socket";
        await Until(() => preview.IsEnabled);
        Assert.False(save.IsEnabled);
        Assert.Null(f.Asked!.Origin);
        Click(win, "ForwardPreview");
        await Until(() => save.IsEnabled);
        Assert.Equal(new AgentOrigin(AgentSource.Wsl, "Ubuntu", socket.Text), f.Asked.Origin);
        Check(win, "ForwardKeySHA256:a");
        distro.Text = "Debian";
        await Until(() => !save.IsEnabled);
        Click(win, "ForwardPreview");
        await Until(() => save.IsEnabled);
        Assert.False(Find<CheckBox>(win, "ForwardKeySHA256:a").IsChecked);
        Check(win, "ForwardKeySHA256:b");
        Click(win, "ForwardSave");
        await Finish(pending);
        Assert.Equal(new AgentOrigin(AgentSource.Wsl, "Debian", socket.Text), (await pending)!.Origin);
        Assert.Equal("SHA256:b", Assert.Single((await pending)!.Keys));
    }

    [AvaloniaFact]
    public async Task NewConnectionRequiresALoginBeforeSavingForwarding()
    {
        using var f = new Fixture();
        var pending = Editors.Profile(f.Owner, f.Account, null);
        var form = await Child(f.Owner);
        Find<TextBox>(form, "ProfileHost").Text = "example.invalid";
        Click(form, "ForwardKeys");
        var picker = await Child(form);
        Find<ComboBox>(picker, "ForwardMode").SelectedIndex = 2;
        Click(picker, "ForwardSave");
        await Until(() => Find<Button>(form, "ForwardKeys").Content!.ToString()!.Contains("all keys"));
        Click(form, "SaveProfile");
        Click(await Child(form), "OK");
        Assert.Empty(f.State.Connections);
        Assert.Null(f.Grant);
        Click(form, "Cancel");
        await Finish(pending);
    }

    [AvaloniaFact]
    public async Task SshEditorRemembersDraftAndBindsGrantAfterSaving()
    {
        using var f = new Fixture();
        var connection = f.Add();
        var pending = Editors.Profile(f.Owner, f.Account, connection);
        var form = await Child(f.Owner);
        var protocol = Find<ComboBox>(form, "ProfileProtocol");
        foreach (var index in new[] { 1, 2, 3 })
        {
            protocol.SelectedIndex = index;
            Assert.False(Find<Button>(form, "ForwardKeys").IsVisible);
        }
        protocol.SelectedIndex = 0;
        Click(form, "ForwardKeys");
        var picker = await Child(form);
        Assert.Equal(connection.Id, f.Asked!.Id);
        var mode = Find<ComboBox>(picker, "ForwardMode");
        Assert.Equal(0, mode.SelectedIndex);
        mode.SelectedIndex = 1;
        Pump();
        Check(picker, "ForwardKey" + f.Keys[1].Id);
        Click(picker, "ForwardSave");
        await Until(() => Find<Button>(form, "ForwardKeys").Content!.ToString()!.Contains('1'));
        Assert.Null(f.Grant);
        Click(form, "ForwardKeys");
        picker = await Child(form);
        Assert.True(Find<CheckBox>(picker, "ForwardKey" + f.Keys[1].Id).IsChecked);
        Click(picker, "Cancel");
        Click(form, "SaveProfile");
        await Finish(pending);
        Assert.True(f.Grant!.Matches(connection));
        Assert.Equal(f.Keys[1].Id, Assert.Single(f.Grant.Choice.Keys));
    }

    [AvaloniaFact]
    public async Task SettingsReviewsApplicationsAndReportsDeclinedSave()
    {
        using var f = new Fixture();
        var pending = AgentWindows.Settings(f.Owner, f.Account);
        var win = await Child(f.Owner);
        foreach (var value in new[] { AgentCallerMode.AllowList, AgentCallerMode.BlockList, AgentCallerMode.Off })
        {
            Click(win, "AgentRulesEdit");
            var rules = await Child(win);
            Find<ComboBox>(rules, "AgentMode").SelectedIndex = (int)value;
            Check(rules, "AgentTrustedOnly");
            Click(rules, "AgentSave");
            Click(win, "ApplyAgent");
            await Until(() => f.Config.Policy.Mode == value);
            Assert.True(f.Config.Policy.TrustedOnly);
        }
        Click(win, "AgentRulesEdit");
        Click(await Child(win), "AgentCancel");
        f.Failure = "agent.save";
        Click(win, "ApplyAgent");
        Click(await Child(win), "OK");
        win.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, null);
        win.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Finish(pending);
    }

    [AvaloniaFact]
    public async Task AgentTrayIsOptInAndClearsWhenBothEndpointsAreOff()
    {
        using var f = new Fixture();
        Assert.False(AgentSettings.Default.KeepInTray);
        Assert.False((AgentSettings.Default with { KeepInTray = true }).WantsTray());
        var pending = AgentWindows.Settings(f.Owner, f.Account);
        var win = await Child(f.Owner);
        var tray = Find<CheckBox>(win, "KeepAgentInTray");
        Assert.Equal(OperatingSystem.IsWindows(), tray.IsVisible);
        Assert.False(tray.IsEnabled);
        Assert.False(tray.IsChecked);
        if (OperatingSystem.IsWindows())
        {
            Check(win, "EnableWslAgent");
            Check(win, "WslKey" + f.Keys[0].Id);
            Assert.True(tray.IsEnabled);
            Check(win, "KeepAgentInTray");
            Click(win, "ApplyAgent");
            await Until(() => Find<TextBlock>(win, "AgentStatus").Text!.Contains("unavailable"));
            Assert.True(f.Config.WantsTray());
            Check(win, "EnableWindowsAgent");
            Check(win, "WindowsKey" + f.Keys[1].Id);
            Check(win, "EnableWslAgent", false);
            Assert.True(tray.IsChecked);
            Click(win, "ApplyAgent");
            await Until(() => f.Saves == 2 && Find<Button>(win, "TrustedShell").IsEffectivelyVisible);
            Assert.True(f.Config.Windows && f.Config.WantsTray());
            Check(win, "EnableWindowsAgent", false);
            Assert.False(tray.IsChecked);
            Click(win, "ApplyAgent");
            await Until(() => f.Saves == 3 && Find<TextBlock>(win, "AgentStatus").Text == "Local agent disabled.");
            Assert.False(f.Config.KeepInTray);
        }
        Click(win, "Close");
        await Finish(pending);
    }

    [AvaloniaFact]
    public async Task TrayMenuRequiresPinToLockAndSharesDisconnectConfirmation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var d = new WindowTests.Desktop();
        var app = d.App;
        var settings = AgentSettings.Default with { Windows = true, KeepInTray = true };
        app.UpdateAgentTray(settings);
        Assert.False(app.AgentTrayActive); // no real notification area in headless mode
        var menu = app.AgentTrayMenu().Items.OfType<NativeMenuItem>().ToArray();
        Assert.Equal(["Open BoostSSH", "Lock BoostSSH", "Exit BoostSSH"], menu.Select(x => x.Header));
        Assert.False(menu[1].IsVisible);
        d.Store.Set("pin", new LockCode([], []));
        Assert.True(app.AgentTrayMenu().Items.OfType<NativeMenuItem>().ElementAt(1).IsVisible);
        d.Main.Close();
        Assert.Null(app.Launcher);
        app.OpenFromTray();
        Assert.True(d.Main.IsVisible);
        d.Add();
        app.OpenFromTray(exit: true);
        var confirm = await Child(d.Main);
        Assert.Equal("Exit BoostSSH", confirm.Title);
        app.OpenFromTray();
        Assert.Same(confirm, Assert.Single(d.Main.OwnedWindows));
        Click(confirm, "Cancel");
        Assert.True(app.HasConnections);
        Click(d.Main, "Exit");
        Click(await Child(d.Main), "Cancel");
    }

    [AvaloniaFact]
    public async Task ChangedKeysNeedReviewAndWindowsOnlyRulesPreventWslSetup()
    {
        using var f = new Fixture();
        var id = f.Keys[0].Id;
        f.Config = new(true, false, [id], [], new(), new() { [id] = "old" }, 47);
        var pending = AgentWindows.Settings(f.Owner, f.Account);
        var win = await Child(f.Owner);
        Assert.Contains("fingerprints", Find<TextBlock>(win, "AgentStatus").Text);
        Assert.False(Find<Button>(win, "TrustedShell").IsEffectivelyVisible);
        Check(win, "EnableWslAgent");
        Click(win, "AgentRulesEdit");
        var rules = await Child(win);
        Check(rules, "AgentBlockAi");
        Click(rules, "AgentSave");
        await Until(() => !Find<Button>(win, "ApplyAgent").IsEnabled);
        Assert.Equal(AgentSettings.WslConflict, Find<TextBlock>(win, "AgentStatus").Text);
        Check(win, "EnableWslAgent", false);
        Click(win, "ApplyAgent");
        await Until(() => Find<Button>(win, "TrustedShell").IsEffectivelyVisible);
        Assert.Equal(47, f.Config.Revision);
        Assert.Equal(f.Keys[0].Version, f.Config.Versions![id]);
        Click(win, "Close");
        await Finish(pending);
    }

    [AvaloniaFact]
    public async Task OpenSshSetupAndAliasExportNeverSelectJumpRoutes()
    {
        using var f = new Fixture();
        string[] selected = [f.Keys[0].Id];
        f.Config = new(true, true, selected, selected, new(), new() { [selected[0]] = f.Keys[0].Version });
        var pending = AgentWindows.Settings(f.Owner, f.Account);
        var win = await Child(f.Owner);
        Click(win, "WindowsAliases");
        Click(await Child(win), "OK");
        var connection = f.Add();
        f.Add(connection.Id);
        f.Add(linked: false);
        f.Add(protocol: "telnet", linked: false);
        foreach (var wsl in new[] { false, true })
        {
            Click(win, wsl ? "WslAgentSetup" : "WindowsAgentSetup");
            var setup = await Child(win);
            var command = Find<TextBox>(setup, "AgentCommand");
            Assert.True(command.IsReadOnly);
            Assert.Contains(wsl ? "example setup command" : "SSH_AUTH_SOCK", command.Text);
            Click(setup, "Close");
            Click(win, wsl ? "WslAliases" : "WindowsAliases");
            var aliases = await Child(win);
            Assert.Single(aliases.GetVisualDescendants().OfType<CheckBox>());
            Assert.False(Find<Button>(aliases, "ExportAgentAliases").IsEnabled);
            Check(aliases, "Alias" + connection.Id);
            f.Failure = "aliases";
            Click(aliases, "ExportAgentAliases");
            Click(await Child(aliases), "OK");
            f.Failure = null;
            Click(aliases, "ExportAgentAliases");
            var result = await Child(aliases);
            Assert.Equal(wsl, f.Export!.Wsl);
            Assert.Equal(connection.Id, Assert.Single(f.Export.Connections));
            string? commandLine = Find<TextBox>(result, "AgentCommand").Text;
            Assert.Contains(wsl ? "wslpath" : "test''s", commandLine);
            Assert.EndsWith(" " + AgentEndpoint.Alias(connection), commandLine);
            Click(result, "Close");
            await Until(() => !aliases.IsVisible);
        }
        Click(win, "Close");
        await Finish(pending);
    }
}
