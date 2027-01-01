using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using BoostSSH.Sync;
using BoostSSH.Terminal;
using System.Text.Json;
using System.Threading.Channels;
using BoostSSH.Launching;

namespace BoostSSH;

internal sealed partial class App : Application
{
    internal static Link Hub = null!;
    internal static BrokerChannel? Control;
    internal Profiles Store { get; private set; } = null!;
    internal McpAssistant Assistant { get; private set; } = null!;
    internal Account Account { get; private set; } = null!;
    internal Preferences Options { get; private set; } = new();
    internal readonly Dictionary<Guid, SessionWindow> Windows = [];
    private Func<LoginRequest, string> issue = null!;
    // The supervisor may queue a launch before it creates the worker and sends Attached.
    private readonly Dictionary<Guid, (Guid Group, string Profile)> pendingGroups = [];
    internal IEnumerable<(Guid Id, string Profile)> PendingSessions =>
        pendingGroups.Select(pair => (pair.Key, pair.Value.Profile));
    private readonly Dictionary<Guid, Session> live = [];
    internal bool HasConnections => pendingGroups.Count != 0 || Windows.Values.Any(w => w.HasRunning);
    private IClassicDesktopStyleApplicationLifetime lifetime = null!;
    private Launcher? launcher;
    internal Launcher? Launcher => launcher;
    private bool quitting;
    private readonly DispatcherTimer syncTimer = new() { Interval = TimeSpan.FromMinutes(15) };

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        var source = new Uri("avares://BoostSSH/Styles.axaml");
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(source) { Source = source });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        if (desktop.Args is ["--viewer" or "--smoke-test"])
        {
            desktop.MainWindow = CaptureViewer.CreateWindow(desktop);
            base.OnFrameworkInitializationCompleted();
            return;
        }
        lifetime = desktop;
        lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        base.OnFrameworkInitializationCompleted();
        Dispatcher.UIThread.Post(StartDesktop);
    }

    private async void StartDesktop()
    {
        var control = Control ?? throw new InvalidOperationException("The credential broker is unavailable.");
        control.Listen(FromBroker);
        InitializeProfile(new Profiles(control));
        var touchKeyboard = TouchKeyboard.Install();
        lifetime.Exit += (_, _) =>
        {
            Assistant.Dispose();
            RemoveAgentTray();
            syncTimer.Stop();
            drivePrompts?.Dispose();
            touchKeyboard.Dispose();
            Account.Dispose();
            Store.Dispose();
        };
        await Unlock();
        if (quitting) return;
        if (Account.Revision == 0) Account.RefreshBroker();
        syncTimer.Tick += async (_, _) =>
        {
            if (unlocking == null) await Account.BackgroundSync();
        };
        syncTimer.Start();
        var clusterStore = new BrokerKubernetes(control, Account.KubernetesChanged);
        foreach (var saved in control.Call<BoostSSH.Kubernetes.LiveWorkspace[]>("kube.resume"))
        {
            var workspace = new BoostSSH.Kubernetes.KubeWorkspaceWindow(
                new(clusterStore, saved.Session), saved.Profile, saved.Server, saved.Route, saved.Streams,
                ConnectionIconPicker.Preview(ConnectionIcon.Read(Account.State, saved.Profile.Id.ToString(), true), true))
                { Icon = SessionWindow.ClusterIcon(this, saved.Profile.Id), TerminalHost = CreateKubeHost() };
            workspace.Show();
        }
        Assistant.Start();
        if (OperatingSystem.IsWindows())
            UpdateAgentTray(control.Call<AgentSettings>("agent.get"));
        WatchLock();
        _ = Account.BackgroundSync();
        ReadMessages();
    }

    internal void InitializeProfile(Profiles profiles, Func<LoginRequest, string>? issueTicket = null)
    {
        issue = issueTicket ?? (request => (profiles.Broker ??
            throw new InvalidOperationException("Reconnect to the credential broker.")).Call<string>("issue", request));
        Store = profiles;
        Assistant?.Dispose();
        Assistant = new McpAssistant(this);
        Account = new Account(Store);
        Options = Store.Get<Preferences>("options") ?? new();
        ApplySyncedPreferences();
        Account.Changed += ApplySyncedPreferences;
        Account.Changed += RefreshArtwork;
    }

    private void RefreshArtwork()
    {
        foreach (var window in Windows.Values) window.RefreshArtwork();
    }

    internal int BackspaceCharacter { get; private set; } = 127;
    internal TerminalPreferences TerminalOptions { get; private set; } = new();

    private void ApplySyncedPreferences()
    {
        TerminalOptions = TerminalPreferences.Read(Account.State, Options.Font);
        BackspaceCharacter = TerminalOptions.Backspace;
        foreach (var session in Terminals)
        {
            var preferences = TerminalFor(session);
            ApplyTerminalAppearance(session.View, preferences);
            if (session.AppliedTheme != preferences.Theme && !session.Closing)
            {
                if (session.Cluster != null) session.Cluster.SetTheme(preferences.Theme);
                else if (session.Alive) Send(new(Op.Theme, session.Id, A: preferences.Theme));
            }
            session.AppliedTheme = preferences.Theme;
        }
        var theme = Account.State.GetPreference("theme:dark");
        Options = Options with { Dark = theme == null ? Options.Dark : theme == "true" };
        RequestedThemeVariant = Options.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
    }

    internal TerminalPreferences TerminalFor(Session session) =>
        TerminalPreferences.Read(Account.State, Options.Font, session.TerminalSettingsId);

    internal void ApplyTerminalAppearance(TerminalView.TerminalControl view, TerminalPreferences? options = null)
    {
        var preferences = options ?? TerminalOptions;
        var face = preferences.SelectedFont.Typeface;
        if (!view.FontFamily.Equals(face)) view.FontFamily = face;
        if (view.FontSize != preferences.Size) view.FontSize = preferences.Size;
        view.TerminalMargin = preferences.Margin;
        view.BackspaceCharacter = preferences.Backspace;
        view.BellMode = preferences.Bell;
        var colors = TerminalCatalog.Scheme(preferences.Theme);
        view.BackgroundColor = colors.Background;
        view.CursorColor = colors.Foreground;
    }

    public void Configure(Preferences options, TerminalPreferences? terminal = null, TerminalPreferences? original = null)
    {
        var before = (original ?? TerminalOptions).Values();
        if (options.Dark != Options.Dark || terminal != null && terminal.Values().Any(p => p.Value != before[p.Key]))
            Account.Edit(s =>
            {
                if (options.Dark != Options.Dark) s.SetPreference("theme:dark", options.Dark ? "true" : "false");
                terminal?.ApplyChanges(s, original ?? TerminalOptions);
            });
        Store.Set("options", options);
        Options = options;
        ApplySyncedPreferences();
        foreach (var window in Windows.Values) window.FitTabs();
    }

    public void NewTab(Guid group)
    {
        ShowLauncher();
        launcher!.TargetGroup = group;
    }

    public void ShowLauncher()
    {
        if (launcher == null)
        {
            launcher = new Launcher(this);
            launcher.Closed += (_, _) => { launcher = null; CheckExit(); };
            launcher.Show();
        }
        else
        {
            if (launcher.WindowState == WindowState.Minimized) launcher.WindowState = WindowState.Normal;
            launcher.Show();
            launcher.Activate();
            launcher.TargetGroup = null;
        }
    }

    public void CheckExit()
    {
        if (quitting) return;
        if (lifetime?.Windows.OfType<BoostSSH.Kubernetes.KubeWorkspaceWindow>().Any(w => w.IsVisible) == true)
            return;
        if (launcher == null && Windows.Count == 0 && live.Count == 0 && pendingGroups.Count == 0)
        {
            if (!AgentTrayActive) Exit();
        }
        else if (launcher == null && Windows.Values.All(w => !w.IsVisible) && live.Count != 0) ShowLauncher();
    }

    public async void Exit()
    {
        if (quitting || lifetime == null) return;
        quitting = true;
        RemoveAgentTray();
        try { await Hub.Send(new(Op.Exit)); await Hub.Finish(); }
        catch (Exception e) { Paths.Log(e); }
        lifetime?.Shutdown();
    }

    public async void Send(Packet msg)
    {
        if (quitting) return;
        try { await Hub.Send(msg); }
        catch (ChannelClosedException) { if (!quitting) lifetime?.Shutdown(); }
    }

    private async void ReadMessages()
    {
        try
        {
            while (!quitting)
            {
                var msg = await Hub.Read();
                if (unlocking != null)
                {
                    if (msg.Kind == Op.Launch) OpenFromTray();
                    await unlocking.Task;
                }
                if (quitting) break;
                Dispatch(msg);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            if (!quitting) lifetime.Shutdown();
        }
    }

    internal void Dispatch(Packet msg)
    {
        switch (msg.Kind)
        {
            case Op.Launch: _ = Activate(msg); break;
            case Op.Attached:
                bool requested = pendingGroups.Remove(msg.Id);
                var s = new Session(this, msg.Id, msg.Text ?? "Terminal", msg.Address);
                live.Add(msg.Id, s);
                var placement = msg.Place ?? new Placement(Guid.NewGuid());
                var destination = GetWindow(placement);
                destination.Add(s, placement.Active, requested ? null : placement.Index);
                // The worker may have changed theme since its original recovery header.
                Send(new(Op.Theme, s.Id, A: TerminalFor(s).Theme));
                if (requested && placement.Active && destination.WindowState == WindowState.Minimized)
                    destination.Resume(s);
                break;
            case Op.Fail:
                if (live.TryGetValue(msg.Id, out var failed)) failed.ConnectionFailed(msg);
                else
                {
                    // A rejected launch has no worker to send Ended.
                    if (pendingGroups.Remove(msg.Id))
                    {
                        if (launcher == null) ShowLauncher();
                    }
                    if (launcher != null) _ = Ui.Warn(launcher, msg.Text ?? "Connection failed");
                }
                break;
            default:
                if (live.TryGetValue(msg.Id, out var session)) Handle(session, msg);
                break;
        }
    }

    internal void Handle(Session session, Packet msg)
    {
        if (msg.Details != null) session.Details = msg.Details;
        switch (msg.Kind)
        {
            case Op.Notice: session.Notice(msg); break;
            case Op.Result: session.Complete(msg); break;
            case Op.Frame:
                session.View.Snapshot = JsonSerializer.Deserialize<TerminalSnapshot>(msg.Data!);
                Send(new(Op.Drawn, msg.Id));
                break;
            case Op.Ended:
                live.Remove(msg.Id);
                session.Alive = false;
                session.View.IsReadOnly = true;
                session.FailPending();
                if (session.Closing) session.Window.Remove(session);
                else session.ConnectionEnded();
                launcher?.UpdateTarget();
                CheckExit();
                break;
            case Op.Ready:
                session.ConnectionReady();
                break;
            case Op.AskHost or Op.Password or Op.Passphrase or Op.Challenge:
                Prompt(session, msg);
                break;
        }
    }

    internal SessionWindow GetWindow(Placement p)
    {
        if (Windows.TryGetValue(p.Group, out var win)) return win;
        win = new SessionWindow(this, p);
        Windows.Add(p.Group, win);
        return win;
    }

    internal void Move(Session session, Guid group)
    {
        if (session.Window.Group == group) return;
        var dest = GetWindow(new Placement(group));
        var original = session.Window;
        original.Release(session);
        try { dest.Add(session, true); }
        catch { dest.Release(session); original.Add(session, true); throw; }
        finally { original.CloseIfEmpty(); dest.CloseIfEmpty(); launcher?.UpdateTarget(); }
    }

    internal static List<SyncedConnection> Route(SyncedConnection p, IReadOnlyList<SyncedConnection> available)
    {
        var hops = new List<SyncedConnection>();
        var seen = new HashSet<string> { p.Id };
        while (p.ViaId is string via)
        {
            if (hops.Count >= 8 || !seen.Add(via)) throw new InvalidOperationException("Invalid jump route.");
            p = available.FirstOrDefault(c => c.Id == via && c.Protocol == "ssh")
                ?? throw new InvalidOperationException("A required jump host is unavailable.");
            hops.Insert(0, p);
        }
        return hops;
    }

    internal Guid Open(SyncedConnection p, string? startup, Guid? group = null,
        IReadOnlyList<SyncedConnection>? available = null,
        ForwardTarget[]? forwards = null, string? collection = null, bool? tabs = null, Guid activation = default)
    {
        if (Account.State.BlockedConnections.Contains(p.Id)) throw new InvalidOperationException("Resolve this connection’s sync conflicts before connecting.");
        Route(p, available ?? Account.State.Connections);
        Guid id = Guid.NewGuid();
        if (group == null && (tabs ?? Options.Tabs)) group = DefaultTabGroup();
        var placement = new Placement(group ?? Guid.NewGuid(), Active: true);
        string ticket = issue(new(id, p, Account.Revision, startup, forwards, collection));
        pendingGroups.Add(id, (placement.Group, p.Id));
        Send(new(Op.Open, id, ticket, Place: placement, Request: activation));
        return id;
    }

    internal static string Canonical(string host, int port)
    {
        var address = host.Contains(':') ? $"[{host}]" : host;
        return port == 22 ? address : address + ":" + port;
    }

    private async Task<string?> CheckTrust(Session session, Packet msg)
    {
        var key = JsonSerializer.Deserialize<string[]>(msg.Data!)!;
        string endpoint = Canonical(msg.Text!, msg.A);
        var known = Account.State.Hosts.Where(h => string.Equals(h.Hostname, endpoint, StringComparison.OrdinalIgnoreCase)).ToList();
        if (known.Any(h => h.Type == key[0] && h.Key == key[1])) return "once";
        session.Window.Resume(session);
        string? action = await Ui.ReviewHost(session.Window, msg.Text!, msg.A, key[0], key[2], known.Count != 0);
        if (known.Count != 0) return null;
        if (action == "Once") return "once";
        if (action != "Save") return null;
        Account.Edit(state =>
        {
            if (state.Hosts.Any(h => h.Hostname.Equals(endpoint, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Host trust changed during review. Connect again.");
            state.Upsert(new SyncedHost(Guid.NewGuid().ToString(), endpoint, key[0], key[2], key[1]));
        });
        return "save";
    }

    private async void Prompt(Session session, Packet msg)
    {
        string? value = null;
        try
        {
            if (msg.Kind == Op.AskHost) value = await CheckTrust(session, msg);
            else
            {
                session.Window.Resume(session);
                value = await Ui.Ask(session.Window, session.Name, msg.Kind switch
                {
                    Op.Password => Strings.Get("Password"), Op.Passphrase => "Private key passphrase",
                    _ => msg.Text ?? "Authentication"
                }, msg.A == 0);
            }
        }
        catch (Exception e) { await Ui.Warn(session.Window, e.Message); }
        finally { Send(new(Op.Answer, msg.Id, value, Request: msg.Request)); }
    }
}
