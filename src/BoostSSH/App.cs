using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using BoostSSH.Sync;
using BoostSSH.Protection;
using BoostSSH.Terminal;
using System.Text.Json;
using System.Threading.Channels;

namespace BoostSSH;

internal sealed partial class App : Application
{
    internal static Link Hub = null!;
    internal static BrokerChannel? Control;
    internal Profiles Store { get; private set; } = null!;
    internal Account Account { get; private set; } = null!;
    internal Preferences Options { get; private set; } = new();
    internal readonly Dictionary<Guid, SessionWindow> Windows = [];
    private readonly Dictionary<(Guid Id, int Hop), (string Password, string Phrase)> logins = [];
    // The supervisor may queue a launch before it creates the worker and sends Attached.
    private readonly Dictionary<Guid, Guid> pendingGroups = [];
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
        try
        {
            var profiles = OperatingSystem.IsLinux()
                ? await Task.Run(() => new Profiles(Paths.Root))
                : new Profiles(Control ?? throw new InvalidOperationException("The credential broker is unavailable."));
            Control?.Listen(FromBroker);
            try { InitializeProfile(profiles); }
            catch { profiles.Dispose(); throw; }
        }
        catch (ProfileKeyException e)
        {
            ShowProfileError(e.Message);
            return;
        }
        var touchKeyboard = TouchKeyboard.Install();
        lifetime.Exit += (_, _) => { RemoveAgentTray(); syncTimer.Stop(); touchKeyboard.Dispose(); Account.Dispose(); Store.Dispose(); };
        syncTimer.Tick += async (_, _) => await Account.BackgroundSync();
        syncTimer.Start();
        await Unlock();
        if (quitting) return;
        Account.RefreshBroker();
        if (Control != null && OperatingSystem.IsWindows())
            UpdateAgentTray(Control.Call<AgentSettings>("agent.get"));
        WatchLock();
        _ = Account.BackgroundSync();
        ReadMessages();
    }

    // Keep the supervisor and existing sessions alive while the user unlocks
    // their keyring. Closing the dialog exits cleanly instead of crash-looping.
    private void ShowProfileError(string message)
    {
        var dialog = Ui.Panel("BoostSSH · Unlock saved data", out var body);
        dialog.ShowInTaskbar = true;
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        bool retry = false;
        body.Children.Add(Ui.Label(message));
        body.Children.Add(Ui.Actions(
            Ui.Action("Try again", "RetryProfile", () => { retry = true; dialog.Close(); }, true),
            Ui.Action("Exit", "ExitProfile", dialog.Close)));
        dialog.Closed += (_, _) => { if (retry) StartDesktop(); else Exit(); };
        dialog.Show();
    }

    internal void InitializeProfile(Profiles profiles)
    {
        Store = profiles;
        Account = new Account(Store);
        Options = Store.Get<Preferences>("options") ?? new();
        ApplyTheme();
        Account.Changed += ApplyTheme;
        Account.Changed += RefreshArtwork;
    }

    private void RefreshArtwork()
    {
        foreach (var window in Windows.Values) window.RefreshArtwork();
    }

    private void ApplyTheme()
    {
        var theme = Account.State.GetPreference("theme:dark");
        Options = Options with { Dark = theme == null ? Options.Dark : theme == "true" };
        RequestedThemeVariant = Options.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
    }

    public void Configure(Preferences options)
    {
        if (options.Dark != Options.Dark) Account.Edit(s => s.SetPreference("theme:dark", options.Dark ? "true" : "false"));
        Store.Set("options", options);
        Options = options;
        ApplyTheme();
        foreach (var s in live.Values) s.View.FontSize = Options.Font;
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
                if (unlocking != null) await unlocking.Task;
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
            case Op.Launch: ShowLauncher(); break;
            case Op.Attached:
                pendingGroups.Remove(msg.Id);
                var s = new Session(this, msg.Id, msg.Text ?? "Terminal", msg.Address);
                live.Add(msg.Id, s);
                var placement = msg.Place ?? new Placement(Guid.NewGuid());
                GetWindow(placement).Add(s, placement.Active);
                launcher?.UpdateTarget();
                break;
            case Op.Fail:
                if (live.TryGetValue(msg.Id, out var failed)) failed.ConnectionFailed(msg);
                else
                {
                    // A rejected launch has no worker to send Ended.
                    if (pendingGroups.Remove(msg.Id))
                    {
                        ClearLogin(msg.Id);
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
                ClearLogin(msg.Id);
                session.Alive = false;
                session.FailPending();
                if (session.Closing) session.Window.Remove(session);
                else session.ConnectionEnded();
                launcher?.UpdateTarget();
                CheckExit();
                break;
            case Op.Ready:
                ClearLogin(msg.Id);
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

    private void ClearLogin(Guid id)
    {
        for (int i = 0; i <= 8; i++) logins.Remove((id, i));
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

    internal void Open(SyncedConnection p, string? keyFile, SyncedIdentity? identity, string? startup, Guid? group = null,
        IReadOnlyList<SyncedConnection>? available = null, IReadOnlyList<SyncedIdentity>? identities = null,
        ForwardTarget[]? forwards = null, string? collection = null)
    {
        if (Account.State.BlockedConnections.Contains(p.Id)) throw new InvalidOperationException("Resolve this connection’s sync conflicts before connecting.");
        var route = Route(p, available ?? Account.State.Connections);
        identities ??= Account.State.Identities;
        Guid id = Guid.NewGuid();
        if (group == null && Options.Tabs)
        {
            group = Windows.Values.FirstOrDefault(x => x.IsVisible)?.Group;
            if (group == null && pendingGroups.Count != 0) group = pendingGroups.Values.First();
        }
        if (Account.Broker is { } broker)
        {
            var placement = new Placement(group ?? Guid.NewGuid(), Active: true);
            var request = new LoginRequest(id, p, Account.Revision, startup, forwards, collection);
            string ticket = broker.Call<string>("issue", request);
            pendingGroups.Add(id, placement.Group);
            Send(new(Op.Open, id, ticket, Place: placement));
            return;
        }
        var jumps = route.Select((hop,index) =>
        {
            var entry = identities.FirstOrDefault(x => x.Id == hop.IdentityId);
            if (entry != null) logins[(id,index + 1)] = (entry.Password, entry.Passphrase);
            return new StartSpec(hop.Host, hop.Port, hop.Username, hop.Protocol,
                PrivateKey: string.IsNullOrWhiteSpace(entry?.PrivateKey) ? null : entry.PrivateKey, PqOnly: Options.PqOnly);
        }).ToArray();
        if (identity != null) logins[(id,0)] = (identity.Password, identity.Passphrase);
        var key = string.IsNullOrWhiteSpace(identity?.PrivateKey) ? null : identity.PrivateKey;
        var spec = new StartSpec(p.Host, p.Port, p.Username, p.Protocol, keyFile, key, startup, Options.PqOnly, jumps, p.MoshCommand, forwards);
        // A recovered desktop resolves artwork from its own vault. Do not put
        // images, credentials or a copy of the profile in the session header.
        var address = Guid.TryParse(p.Id, out var profile) ? new SessionAddress("", "", profile) : null;
        var place = new Placement(group ?? Guid.NewGuid(), Active: true);
        pendingGroups.Add(id, place.Group);
        Send(new(Op.Open, id, p.DisplayName(), Start: spec, Place: place, Address: address));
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
            var saved = logins.GetValueOrDefault((session.Id, msg.B));
            if (msg.Kind == Op.AskHost) value = await CheckTrust(session, msg);
            else if (msg.Kind == Op.Password && !string.IsNullOrEmpty(saved.Password))
            {
                value = saved.Password;
                logins[(session.Id, msg.B)] = ("", saved.Phrase);
            }
            else if (msg.Kind == Op.Passphrase && !string.IsNullOrEmpty(saved.Phrase))
            {
                value = saved.Phrase;
                logins[(session.Id, msg.B)] = (saved.Password, "");
            }
            else
            {
                session.Window.Resume(session);
                value = await Ui.Ask(session.Window, session.Name, msg.Kind switch
                {
                    Op.Password => "Password", Op.Passphrase => "Private key passphrase",
                    _ => msg.Text ?? "Authentication"
                }, msg.A == 0);
            }
        }
        catch (Exception e) { await Ui.Warn(session.Window, e.Message); }
        finally { Send(new(Op.Answer, msg.Id, value, Request: msg.Request)); }
    }
}
