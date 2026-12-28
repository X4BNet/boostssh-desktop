using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BoostSSH.TerminalView;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class Session
{
    public Guid Id { get; }
    public string Name { get; }
    public SessionAddress? Address { get; }
    public string Destination => Address?.Endpoint ?? Name;
    public string Message { get; private set; } = Strings.Get("Connecting…");
    public bool Alive = true, Closing;
    internal Placement? LastPlacement;
    internal SessionDetails? Details;
    public SessionWindow Window = null!;
    public TerminalControl View { get; }
    internal int AppliedTheme;

    private readonly App app;

    public Session(App app, Guid id, string name, SessionAddress? address = null)
    {
        this.app = app;
        Address = address;
        Id = id;
        Name = string.IsNullOrWhiteSpace(name) ? address?.Endpoint ?? Strings.Get("Terminal") : name;
        View = new TerminalControl
        {
            FlowDirection = FlowDirection.LeftToRight,
            FontSize = app.Options.Font, TerminalType = address?.TerminalType ?? app.TerminalOptions.Type,
            UseUtf8 = address?.Utf8 ?? app.TerminalOptions.Utf8, BackspaceCharacter = app.BackspaceCharacter
        };
        var preferences = app.TerminalFor(this);
        app.ApplyTerminalAppearance(View, preferences);
        AppliedTheme = preferences.Theme;
        View.SoundBellRequested += () => { if (!TerminalBell.TryPlay()) View.FlashBell(); };
        AutomationProperties.SetName(View, Strings.Get("Terminal"));
        View.LinkRequested += async uri =>
        {
            if (uri.Scheme is not ("http" or "https") || await Choose(Window, "Open link", uri.AbsoluteUri, "Open", "Cancel") != "Open") return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception e) { await Warn(Window, e.Message); }
        };
        View.Input += SendInput;
        View.ScrollRequested += offset => app.Send(new(Op.Scroll, Id, A: offset));
        View.ResizeRequested += (w, h) => app.Send(new(Op.Resize, Id, A: w, B: h));
    }

    internal void SendInput(byte[] bytes)
    {
        if (!Alive || Closing) return;
        for (int pos = 0; pos < bytes.Length; pos += 32768)
            app.Send(new(Op.Input, Id, Data: bytes.AsSpan(pos, Math.Min(32768, bytes.Length - pos)).ToArray()));
    }

    private readonly Dictionary<Guid, TaskCompletionSource<Packet>> requests = [];
    public Task<Packet> Call(Packet request) => Call(request, default);

    internal async Task<Packet> Call(Packet request, CancellationToken cancellationToken)
    {
        if (!Alive || Closing) throw new IOException("This session has disconnected.");
        var id = Guid.NewGuid();
        var task = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        requests[id] = task;
        try
        {
            await App.Hub.Send(request with { Id = Id, Request = id });
            var response = await task.Task.WaitAsync(cancellationToken);
            return response.A == -1 ? throw new IOException(response.Text) : response;
        }
        finally { requests.Remove(id); }
    }

    public void Complete(Packet msg)
    {
        if (requests.TryGetValue(msg.Request, out var request)) request.TrySetResult(msg);
        else if (msg.Text != null) Status(msg.Text);
    }
    public void FailPending()
    {
        foreach (var t in requests.Values) t.TrySetException(new IOException("The connection closed. Verify the result before retrying."));
    }

    public void Status(string status)
    {
        Message = status;
        Window.UpdateTitle();
    }
}

internal sealed partial class SessionWindow : Window
{
    private readonly App app;
    private readonly List<Session> tabs = [];
    private readonly Dictionary<Guid, TabHeader> headers = [];
    // Only attach visible headers to the visual tree. An accessibility client walking
    // this window need not query a hundred offscreen buttons on every navigation pass.
    private readonly ItemsControl strip = new()
    {
        ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel
            { Orientation = Orientation.Horizontal, CacheLength = 0 })
    };
    private readonly ContentControl surface = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch };
    private Session? active;
    private bool allowClose, asking;
    public Guid Group { get; }
    public string Caption => active?.Name ?? Strings.Get("Terminal");
    public bool HasRunning => tabs.Any(x => x.Alive);
    internal IEnumerable<Session> LiveSessions => tabs.Where(x => x.Alive && !x.Closing);
    private readonly DispatcherTimer save = new() { Interval = TimeSpan.FromMilliseconds(180) };

    public SessionWindow(App app, Placement p)
    {
        this.app = app;
        Group = p.Group;
        FlowDirection = Ui.Direction;
        Width = p.Width > 0 ? p.Width : 864;
        Height = p.Height > 0 ? p.Height : 540;
        MinWidth = 500;
        MinHeight = 220;
        if (p.Width > 0 && Screens.All.Any(x => x.WorkingArea.Contains(new PixelPoint(p.X, p.Y))))
            Position = new PixelPoint(p.X, p.Y);
        Content = BuildTerminal();
        TouchKeyboard.TrackDockedPane(this);
        EnableWindowMerging();
        Closing += (_, e) =>
        {
            if (allowClose || e.CloseReason != WindowCloseReason.WindowClosing) return;
            e.Cancel = true;
            Dispatcher.UIThread.Post(() => _ = CloseSessions([.. tabs]));
        };
        Closed += (_, _) => { save.Stop(); app.Windows.Remove(Group); app.CheckExit(); };
        PositionChanged += (_, _) => SaveSoon();
        SizeChanged += (_, _) => { FitTabs(); SaveSoon(); };
        save.Tick += (_, _) => { save.Stop(); Remember(); };
        AddHandler(KeyDownEvent, OnShortcut, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (active != null && (e.Key == Key.Apps || e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift))
        {
            e.Handled = true;
            ShowTerminalMenu(active, keyboard: true);
            return;
        }
        if (e.Key == Key.Tab && tabs.Count > 1 && active != null &&
            (e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)))
        {
            int direction = e.KeyModifiers == KeyModifiers.Control ? 1 : -1;
            Select(tabs[(tabs.IndexOf(active) + direction + tabs.Count) % tabs.Count]);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Shift) || active == null) return;
        if (e.Key == Key.D) Detach();
        else if (e.Key == Key.W) _ = CloseSessions([active]);
        else if (e.Key == Key.N) app.ShowLauncher();
        else if (e.Key == Key.T) app.NewTab(Group);
        else return;
        e.Handled = true;
    }

    private void SaveSoon() { save.Stop(); save.Start(); }
    private void Remember()
    {
        for (int i = 0; i < tabs.Count; i++)
        {
            Session s = tabs[i];
            var place = new Placement(Group, i, false, Position.X, Position.Y, Bounds.Width, Bounds.Height, active == s);
            if (s.Alive && place != s.LastPlacement)
            {
                app.Send(new(Op.Layout, s.Id, Place: place));
                s.LastPlacement = place;
            }
        }
    }

    public void Add(Session s, bool focus)
    {
        s.Window = this;
        tabs.Add(s);
        // Keep one set of controls and drag handlers for the lifetime of a tab.
        var header = CreateTab(s);
        headers.Add(s.Id, header);
        // Keep the virtual panel's slots stable while dragging between them.
        strip.Items.Add(new Grid { Children = { header.Root } });
        if (focus || active == null) ApplyWindowIcon(header.Artwork);
        // Older layouts could mark a terminal hidden. Always recover it visibly.
        if (!IsVisible) Show();
        Select(focus || active == null ? s : active);
    }

    private void Select(Session s)
    {
        // A menu click may arrive after the worker closed or the tab moved.
        if (!headers.TryGetValue(s.Id, out var header)) return;
        if (active != s) ContextMenu?.Close();
        active = s;
        ApplyWindowIcon(header.Artwork);
        surface.Content = s.View;
        FitTabs();
        UpdateTitle();
        app.Launcher?.UpdateTarget();
        if (IsVisible) Dispatcher.UIThread.Post(() =>
        {
            if (active != s || ContextMenu?.IsOpen == true) return;
            s.View.Focus();
        }, DispatcherPriority.Loaded);
        Remember();
    }

    private void EnableDrag(Button tab, Session session)
    {
        Point? origin = null;
        tab.AddHandler(PointerPressedEvent, (_, e) =>
        {
            var pointer = e.GetCurrentPoint(tab).Properties;
            if (pointer.IsLeftButtonPressed) origin = e.GetPosition(this);
            else if (pointer.IsMiddleButtonPressed)
            {
                e.Handled = true;
                _ = CloseSessions([session]);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        tab.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (origin is not { } start) return;
            origin = null;
            var point = e.GetPosition(this);
            if (((Vector)(point - start)).Length < 10) return;
            if (new Rect(Bounds.Size).Contains(point))
            {
                if (ReorderTab(session, point)) e.Handled = true;
                return;
            }
            PixelPoint screen = this.PointToScreen(point);
            var target = DropWindow(screen, headerOnly: false);
            e.Handled = true;
            app.Move(session, target?.Group ?? Guid.NewGuid());
            target?.Activate();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    public void UpdateTitle()
    {
        if (active == null) return;
        Title = Describe(active) + (active.Message.Length == 0 ? "" : " — " + active.Message) + " · BoostSSH";
        UpdateStatus(active);
    }

    private void Detach() { if (active != null && tabs.Count > 1) app.Move(active, Guid.NewGuid()); }
    public void Release(Session s)
    {
        int index = tabs.IndexOf(s);
        if (index < 0) return;
        tabList.ContextMenu?.Close();
        tabs.RemoveAt(index);
        headers.Remove(s.Id);
        strip.Items.RemoveAt(index);
        if (active == s) { surface.Content = null; active = null; }
        if (tabs.Count != 0) Select(active ?? tabs[Math.Min(index, tabs.Count - 1)]);
    }

    public void Remove(Session s) { Release(s); CloseIfEmpty(); }
    public void CloseIfEmpty()
    {
        if (tabs.Count == 0) { allowClose = true; Close(); }
    }

    public void Resume(Session? session = null)
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if ((session ?? active) is { } target) Select(target);
    }

    private async Task CloseSessions(Session[] targets)
    {
        if (asking) return;
        asking = true;
        try
        {
            var alive = targets.Where(t => t.Alive && !t.Closing).ToArray();
            if (alive.Length > 0 && app.Options.Ask)
            {
                var subject = alive.Length == 1 ? alive[0].Name : $"all {alive.Length} sessions in this window";
                var response = await Choose(this, "Close connection",
                    $"Disconnect {subject}?\n\nThis stops the terminal, file transfers and port forwards.",
                    "Disconnect", "Cancel");
                if (response != "Disconnect") return;
            }
            foreach (var s in targets)
            {
                if (!s.Alive) Remove(s);
                else { s.Closing = true; app.Send(new(Op.Close, s.Id)); }
            }
            app.Launcher?.UpdateTarget();
        }
        finally { asking = false; }
    }
}
