using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

// Real desktop callbacks on a private control pipe, with a separate worker
// pipe. No session process, Google account or external SSH agent is used.
public sealed class BrokerWindowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Id() => Guid.NewGuid().ToString();

    private sealed class Desktop : IDisposable
    {
        private readonly ProfileFixture profile = new();
        private readonly PipePair control, worker;
        private readonly BrokerChannel? previousControl = App.Control;
        private readonly Link previousHub = App.Hub;
        internal readonly App Ui = (App)Application.Current!;
        internal readonly CredentialBroker Broker;
        internal readonly BrokerChannel Server;

        internal Desktop(string? pin = null)
        {
            // The writer services synchronous calls from the window thread.
            // Keep the link pumps independent of the headless dispatcher.
            var context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try { control = new(); worker = new(); }
            finally { SynchronizationContext.SetSynchronizationContext(context); }

            if (pin != null) profile.Store.Set("pin", LockCode.Create(pin));
            Broker = new(profile.Store) { Confirm = _ => false };
            Server = new(control.A);
            Broker.Attach(Server);
            App.Hub = worker.A;
            App.Control = new BrokerChannel(control.B);
            App.Control.Listen(Ui.FromBroker);
            Ui.InitializeProfile(new Profiles(App.Control));
            if (pin == null) Ui.Account.RefreshBroker();
        }

        internal Task<Packet> ReadOpen() => worker.B.Read(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        public void Dispose()
        {
            Ui.Launcher?.Close();
            Pump();
            Ui.Account.Dispose();
            Ui.Store.Dispose();
            App.Control?.Dispose();
            App.Control = previousControl;
            App.Hub = previousHub;
            Broker.Dispose();
            control.Dispose();
            worker.Dispose();
            profile.Dispose();
        }
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<Window> Dialog(Window owner)
    {
        for (int i = 0; i < 500; i++)
        {
            Pump();
            if (owner.OwnedWindows.Any(w => w.IsVisible))
                return Assert.Single(owner.OwnedWindows, w => w.IsVisible);
            await Task.Delay(10, Ct);
        }
        throw new TimeoutException("No broker dialog opened.");
    }

    private static T Find<T>(Window dialog, string id) where T : Control =>
        dialog.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void Click(Window dialog, string id)
    {
        Find<Button>(dialog, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    [AvaloniaFact]
    public async Task OpeningSavedRouteSendsOnlyPlacementAndOneUseTicket()
    {
        using var d = new Desktop();
        var login = new SyncedIdentity(Id(), "Operator", "tester", "fixture-password", "fixture-key", "fixture-phrase");
        var jump = new SyncedConnection(Id(), "Gateway", "gateway.test", IdentityId: login.Id);
        var target = new SyncedConnection(Id(), "Build", "build.test", IdentityId: login.Id, ViaId: jump.Id);
        d.Ui.Account.Edit(s => { s.Upsert(login); s.Upsert(jump); s.Upsert(target); });
        d.Ui.ShowLauncher();
        var saved = d.Ui.Account.State.Connections.Single(c => c.Id == target.Id);
        var shown = Assert.Single(d.Ui.Account.State.Identities);
        Assert.StartsWith(SyncState.Saved, shown.PrivateKey);
        var group = Guid.NewGuid();
        var port = new ForwardTarget(8080, "service.test", 80);
        d.Ui.Open(saved, null, shown, "echo ready", group, forwards: [port]);
        var message = await d.ReadOpen();
        try
        {
            Assert.NotEqual(Guid.Empty, message.Id);
            Assert.Matches("^[0-9A-F]{64}$", message.Text!);
            Assert.Equal(new Packet(Op.Open, message.Id, message.Text, Place: new(group, Active: true)), message);
            var spec = d.Broker.Redeem(message).Start!;
            Assert.Equal(saved.Host, spec.Host);
            Assert.Equal("echo ready", spec.Startup);
            Assert.Equal(port, Assert.Single(spec.Forwards!));
            Assert.True(spec.LoginAgent);
            Assert.Null(spec.PrivateKey);
            var hop = Assert.Single(spec.JumpHosts!);
            Assert.Equal(jump.Host, hop.Host);
            Assert.Null(hop.PrivateKey);
            Assert.True(hop.LoginAgent);
            Assert.Throws<InvalidOperationException>(() => d.Broker.Redeem(message));
        }
        finally
        {
            d.Broker.End(message.Id);
            d.Ui.Dispatch(new(Op.Fail, message.Id, "Test worker stopped"));
            Click(await Dialog(d.Ui.Launcher!), "OK");
        }
    }

    [AvaloniaFact]
    public void PinValidationUsesBrokerWithoutExposingTheVerifier()
    {
        using var d = new Desktop("6294");
        var pin = d.Ui.Store.Get<LockCode>("pin")!;
        Assert.Empty(pin.Salt);
        Assert.Empty(pin.Hash);
        Assert.False(d.Ui.ValidatePin("1111"));
        Assert.Throws<InvalidOperationException>(d.Ui.Account.RefreshBroker);
        Assert.True(d.Ui.ValidatePin("6294"));
        d.Ui.Account.RefreshBroker();
        Assert.True(d.Ui.Account.Revision > 0);
    }

    [AvaloniaFact]
    public async Task VaultChoiceAndMaskedPassphraseUseTheDesktopDispatcher()
    {
        using var d = new Desktop();
        var vault = new DriveVault(Id(), 1, "Test vault");
        var choices = new[] { vault };
        Assert.Null(await d.Server.Request<VaultSelection?>("vaults", choices, Ct));
        d.Ui.Account.ChooseVault = list =>
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            return Task.FromResult<(DriveVault?, string)?>((Assert.Single(list), "fixture-code"));
        };
        Assert.Equal(new VaultSelection(vault, "fixture-code"),
            await d.Server.Request<VaultSelection?>("vaults", choices, Ct));
        d.Ui.Account.ChooseVault = _ => Task.FromResult<(DriveVault?, string)?>(null);
        Assert.Null(await d.Server.Request<VaultSelection?>("vaults", choices, Ct));
        Assert.Null(await d.Server.Request<string?>("passphrase", "Test key", Ct));
        d.Ui.ShowLauncher();
        var pending = d.Server.Request<string?>("passphrase", "Test key", Ct);
        var prompt = await Dialog(d.Ui.Launcher!);
        Assert.Equal("Test key", prompt.Title);
        var field = Find<TextBox>(prompt, "Response");
        Assert.NotEqual('\0', field.PasswordChar);
        Assert.True(string.IsNullOrEmpty(field.Text));
        field.Text = "fixture-entry";
        Click(prompt, "Continue");
        Assert.Equal("fixture-entry", await pending);
        pending = d.Server.Request<string?>("passphrase", "Test key", Ct);
        Click(await Dialog(d.Ui.Launcher!), "Cancel");
        Assert.Null(await pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.Server.Request<bool>("unknown", token: Ct));
    }

    [AvaloniaFact]
    public async Task ApprovalWithoutOwnerIsDeniedAndLauncherReturnsExplicitDecision()
    {
        using var d = new Desktop();
        AgentCallerNode[] chain = [new(55, "ssh.exe", "", 2), new(54, "codex.exe", "", 1)];
        var request = new AgentCallerRequest(chain, 1, "Sign", "SHA256:fixture", false, false, false, false, null);
        Task<AgentCallerAnswer> Ask() => d.Server.Request<AgentCallerAnswer>("approve", request, Ct);
        Assert.Equal(new AgentCallerAnswer(), await Ask());
        d.Ui.ShowLauncher();
        var pending = Ask();
        var dialog = await Dialog(d.Ui.Launcher!);
        Assert.Equal(request.KeyId, Find<TextBlock>(dialog, "AgentFingerprint").Text);
        Assert.Equal("codex.exe", Find<TextBlock>(dialog, "AgentTarget").Text);
        Find<CheckBox>(dialog, "AgentRemember").IsChecked = true;
        Click(dialog, "AgentAllow");
        Assert.Equal(new AgentCallerAnswer(true, 1, true), await pending);
        pending = Ask();
        Click(await Dialog(d.Ui.Launcher!), "AgentDeny");
        Assert.Equal(new AgentCallerAnswer(false, 1, false), await pending);
    }
}
