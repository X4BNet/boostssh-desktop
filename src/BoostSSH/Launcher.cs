using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BoostSSH.Sync;
using BoostSSH.Kubernetes;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class Launcher : Window
{
    private readonly App app;
    private readonly IKubeProfiles? clusterStore;
    private KubeProfileView[] clusterProfiles = [];
    private bool clusterLoadFailed;
    private sealed record KubeRow(KubeProfileView Profile, string GroupId)
    {
        internal string Key => "kube:" + Profile.Id + ":" + GroupId;
    }
    private sealed record SavedRow(SyncedConnection Profile, string GroupId, string Address,
        string SearchText, KubeRow? Cluster = null);
    private readonly TextBox host = Field(Strings.Get("user@host or IP address"), "Host");
    private readonly ComboBox protocol = new ComboBox { ItemsSource = new[] { "SSH", "Telnet", Strings.Get("Local"), "Mosh" },
        SelectedIndex = 0, MinWidth = 100, MaxWidth = 150 }.Id("Protocol");
    private readonly TextBox search = Field(Strings.Get("Search by name, group or host"), "Search");
    private readonly ListBox list = new ListBox { MinHeight = 94 }.Id("Connections");
    private readonly TextBlock status = Label("", 13).Id("Status");
    private readonly TextBlock quickError = Label("", 13).Id("QuickError");
    private static string EmptyAddressBook => Paths.IsPackaged
        ? "The Store app has its own address book.\nAdd a connection, import a backup in Settings or choose Sync."
        : Strings.Get("Save a connection or sync your address book.");
    private readonly TextBlock empty = Label(EmptyAddressBook, 13);
    private readonly Button sync, cancelSignIn, edit, more, connect;
    private readonly Dictionary<string, Button> rowButtons = [];
    private readonly HashSet<string> collapsedGroups;
    private readonly HashSet<string> collapsedMatches = [];
    private Button? primaryRow;
    private readonly Button clearSearch;
    private readonly ComboBox sort = new ComboBox { ItemsSource = new[] { Strings.Get("Name A–Z"), Strings.Get("Most used") }, MinWidth = 122 }.Id("Sort");
    private readonly Dictionary<string, int> useCounts;
    private readonly Button cancelTarget;
    private readonly TextBlock targetName = Label("", 13, true);
    private Guid? targetGroup;

    internal Guid? TargetGroup
    {
        set
        {
            targetGroup = value;
            UpdateTarget();
            host.Focus();
        }
    }

    internal void UpdateTarget()
    {
        if (targetGroup is Guid id && app.Windows.TryGetValue(id, out var window) && window.IsVisible)
            targetName.Text = $"New tab in {window.Caption}";
        else targetGroup = null;
        targetName.IsVisible = cancelTarget.IsVisible = targetGroup.HasValue;
        status.IsVisible = !targetGroup.HasValue;
    }
    private SyncedConnection? Selected => (list.SelectedItem as ListBoxItem)?.Tag as SyncedConnection;
    private KubeRow? SelectedCluster => (list.SelectedItem as ListBoxItem)?.Tag as KubeRow;
    private string? SelectedKey => Selected?.Id ?? SelectedCluster?.Key;
    private string Protocol => protocol.SelectedIndex switch { 1 => "telnet", 2 => "local", 3 => "mosh", _ => "ssh" };
    private Account Account => app.Account;

    public Launcher(App app, IKubeProfiles? clusters = null)
    {
        this.app = app;
        clusterStore = clusters ?? (Account.Broker is { } broker ? new BrokerKubernetes(broker, Account.RefreshBroker) : null);
        FlowDirection = Ui.Direction;
        host.FlowDirection = FlowDirection.LeftToRight;
        useCounts = app.Store.Get<Dictionary<string, int>>("localOpenCounts") ?? [];
        collapsedGroups = app.Store.Get<HashSet<string>>("collapsedGroups") ?? [];
        sort.SelectedIndex = app.Store.Get<string>("savedSort") == "frequent" ? 1 : 0;
        Title = "BoostSSH";
        Width = 640; Height = 592; MinWidth = 560; MinHeight = 490;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var panel = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto") };
        void Place(Control control, int row)
        {
            Grid.SetRow(control, row);
            panel.Children.Add(control);
        }

        sync = Tool(Strings.Get("Sync"), "Sync", Sync, "sync");
        cancelSignIn = Tool(Strings.Get("Cancel sign-in"), "CancelSignIn", Account.CancelSignIn, "close");
        var tools = new WrapPanel
        {
            Children = { sync, cancelSignIn, Tool(Strings.Get("Settings"), "Settings", Settings, "settings"),
                Tool(Strings.Get("Logs"), "Logs", Logs, "logs") }
        };
        var brand = Label("BoostSSH", 20, true);
        var bar = new AdaptiveRow(Row(Brand(), brand), tools);
        Place(Bar(bar, top: true), 0);

        var top = new StackPanel { Spacing = 8, Margin = new Thickness(20, 16, 20, 10) };
        top.Children.Add(Section(Strings.Get("Quick connect")));
        connect = Action(Strings.Get("Connect"), "Connect", Quick, true);
        connect.MinWidth = 88;
        var saveQuick = Action(Strings.Get("Save…"), "SaveQuick", SaveQuick);
        saveQuick.IsEnabled = false;
        ToolTip.SetTip(saveQuick, "Save this address as a connection");
        AutomationProperties.SetName(protocol, Strings.Get("Protocol"));
        AutomationProperties.SetName(host, Strings.Get("Host"));
        top.Children.Add(new AdaptiveRow(Across(protocol, host, "Auto,*"), Row(connect, saveQuick)));
        quickError.IsVisible = false;
        quickError.Classes.Add("danger");
        top.Children.Add(quickError);

        var manage = MenuButton(Strings.Get("Manage…"), "Manage", ManageMenu);
        manage.Classes.Add("flat");
        ToolTip.SetTip(manage, "Identities, groups, port forwards, snippets, shared connections and Kubernetes");
        var create = Action(Strings.Get("New"), "NewProfile", () => Edit(null));
        Decorate(create, "add");
        var heading = Across(Section(Strings.Get("Saved connections")), Row(manage, create));
        heading.Margin = new Thickness(0, 8, 0, 0);
        top.Children.Add(heading);
        AutomationProperties.SetName(search, Strings.Get("Search saved connections"));
        search.Padding = new Thickness(34, 5, 8, 5);
        search.MinWidth = 160;
        var magnifier = Glyph(SearchPath);
        magnifier.Margin = new Thickness(11, 0, 0, 0);
        magnifier.HorizontalAlignment = HorizontalAlignment.Left;
        clearSearch = Action(Strings.Get("Clear"), "ClearSearch", () => { search.Text = ""; search.Focus(); });
        AutomationProperties.SetName(clearSearch, Strings.Get("Clear search"));
        clearSearch.Classes.Add("flat");
        clearSearch.IsVisible = false;
        AutomationProperties.SetName(sort, Strings.Get("Sort saved connections"));
        ToolTip.SetTip(sort, "Sort each group by name or how often you open each connection on this PC");
        sort.SelectionChanged += (_, _) =>
        {
            app.Store.Set("savedSort", sort.SelectedIndex == 1 ? "frequent" : "name");
            Refresh();
        };
        var by = Label(Strings.Get("Sort by"), 13);
        by.Classes.Add("muted");
        // Keep Clear with its field even when a long sort choice needs a second line.
        var query = Across(new Grid { Children = { search, magnifier } }, clearSearch);
        query.ColumnSpacing = 0;
        clearSearch.Margin = new Thickness(8, 0, 0, 0);
        var filters = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { by, sort } };
        top.Children.Add(new AdaptiveRow(query, filters));
        Place(top, 1);

        var center = new ConnectionArea { Margin = new Thickness(20, 0) };
        AutomationProperties.SetName(list, Strings.Get("Saved connections"));
        center.Children.Add(list);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.TextAlignment = TextAlignment.Center;
        empty.Classes.Add("muted");
        empty.IsHitTestVisible = false;
        center.Children.Add(empty);
        Place(center, 2);

        edit = Action(Strings.Get("Edit…"), "Edit", EditSelected);
        more = MenuButton(Strings.Get("More"), "More", ConnectionMenu);
        Decorate(more, "more");
        ToolTip.SetTip(more, "Change the icon, duplicate or delete this connection (Shift+F10)");
        var actions = Row(edit, more);
        actions.Margin = new Thickness(20, 12, 20, 16);
        Place(actions, 3);
        status.Classes.Add("muted");
        var exit = Action(Strings.Get("Exit"), "Exit", ExitAll);
        exit.Classes.Add("flat");
        cancelTarget = Action(Strings.Get("Cancel"), "CancelNewTab", () => TargetGroup = null);
        cancelTarget.Classes.Add("flat");
        targetName.TextTrimming = TextTrimming.CharacterEllipsis;
        targetName.TextWrapping = TextWrapping.NoWrap;
        Place(Bar(Across(new Grid { Children = { status, targetName } }, Row(cancelTarget, exit)), top: false), 4);
        Content = new ScrollViewer { Content = panel };
        AddHandler(GotFocusEvent, (_, _) => UpdateButtons(), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        void UpdateQuick()
        {
            quickError.IsVisible = false;
            AutomationProperties.SetHelpText(host, "");
            saveQuick.IsEnabled = Protocol == "local" || !string.IsNullOrWhiteSpace(host.Text);
        }
        host.TextChanged += (_, _) => UpdateQuick();
        host.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Quick(); } };
        list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if ((list.SelectedItem as ListBoxItem)?.Tag is string group)
            {
                if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Enter or Key.Space or Key.Left or Key.Right)
                {
                    e.Handled = true;
                    ToggleGroup(group, e.Key switch { Key.Left => true, Key.Right => false, _ => null });
                }
                return;
            }
            if (e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift && SelectedKey != null)
            {
                e.Handled = true;
                OpenMenu(more, ConnectionMenu());
                return;
            }
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            OpenSelected();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        list.ContextRequested += (_, e) =>
        {
            if (SelectedKey == null) return;
            e.Handled = true;
            OpenMenu(list, ConnectionMenu());
        };
        list.SelectionChanged += (_, _) => UpdateButtons();
        search.TextChanging += (_, _) => { collapsedMatches.Clear(); Refresh(); };
        search.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && clearSearch.IsVisible) { search.Text = ""; e.Handled = true; return; }
            if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Down or Key.Enter)) return;
            var matches = list.Items.OfType<ListBoxItem>().Where(row => row.Tag is SyncedConnection or KubeRow)
                .DistinctBy(row => row.Tag is KubeRow cluster ? "kube:" + cluster.Profile.Id : "ssh:" + ((SyncedConnection)row.Tag!).Id)
                .Take(2).ToArray();
            if (matches.Length == 0 || (e.Key == Key.Enter && matches.Length != 1)) return;
            e.Handled = true;
            list.SelectedItem = matches[0];
            if (e.Key == Key.Enter) OpenSelected();
            else
            {
                list.ScrollIntoView(matches[0]);
                matches[0].Focus(NavigationMethod.Directional);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        protocol.SelectionChanged += (_, _) =>
        {
            host.PlaceholderText = Protocol switch
            {
                "local" => ShellHint, "telnet" => "host or host:port", _ => Strings.Get("user@host or IP address")
            };
            UpdateQuick();
            host.Focus();
        };
        Account.Changed += ReloadAddressBook;
        Closed += (_, _) => Account.Changed -= ReloadAddressBook;
        Opened += (_, _) => host.Focus();
        ReloadAddressBook();
    }

    private void UpdateButtons()
    {
        edit.IsEnabled = more.IsEnabled = SelectedKey != null;
        var active = SelectedKey is { } selected && (list.IsKeyboardFocusWithin || edit.IsFocused || more.IsFocused)
            ? rowButtons.GetValueOrDefault(selected) : null;
        if (active?.IsEnabled != true) active = null;
        if (primaryRow == active) return;
        primaryRow?.Classes.Remove("accent");
        primaryRow = active;
        primaryRow?.Classes.Add("accent");
        connect.Classes.Set("accent", primaryRow == null);
    }

    private HashSet<string> Folded => string.IsNullOrWhiteSpace(search.Text) ? collapsedGroups : collapsedMatches;

    private void ToggleGroup(string id, bool? collapse = null)
    {
        var folded = Folded;
        if (collapse == folded.Contains(id)) return;
        if (!folded.Add(id)) folded.Remove(id);
        if (folded == collapsedGroups) app.Store.Set("collapsedGroups", folded);
        var selected = Selected;
        bool focus = SelectedKey == null || (selected?.GroupId ?? SelectedCluster?.GroupId ?? "ungrouped") == id;
        Refresh();
        var row = list.Items.OfType<ListBoxItem>().FirstOrDefault(item => Equals(item.Tag, id));
        if (row == null) return;
        list.ScrollIntoView(row);
        if (focus)
        {
            list.SelectedItem = row;
            FocusRow(row);
        }
    }

    private void FocusRow(ListBoxItem row)
    {
        // The replacement container is attached during the next layout pass.
        Dispatcher.UIThread.Post(() =>
        {
            if (list.SelectedItem == row) row.Focus(NavigationMethod.Directional);
        }, DispatcherPriority.Loaded);
    }

    private void ReloadAddressBook()
    {
        try { clusterProfiles = clusterStore?.List() ?? []; clusterLoadFailed = false; }
        catch (Exception) { clusterLoadFailed = true; }
        Refresh();
    }

    public void Refresh()
    {
        // A menu always belongs to the row it opened on. Invalidate it with the list.
        more.ContextMenu?.Close();
        list.ContextMenu?.Close();
        string? id = SelectedKey;
        bool restoreFocus = list.IsKeyboardFocusWithin;
        string q = search.Text?.Trim() ?? "";
        list.Items.Clear();
        rowButtons.Clear();
        var groups = Account.State.Groups.ToDictionary(g => g.Id, g => g.Name);
        var blocked = Account.State.BlockedConnections;
        var connections = Account.State.Connections;
        var terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rows = connections.Select(p =>
        {
            string key = p.GroupId != null && groups.ContainsKey(p.GroupId) ? p.GroupId : "ungrouped";
            string address = RouteDetail(p, connections);
            string text = $"{p.DisplayName()} {address} {groups.GetValueOrDefault(key, Strings.Get("Ungrouped"))}";
            return new SavedRow(p, key, address, text);
        }).Concat(clusterProfiles.SelectMany(p => p.GroupIds.Where(groups.ContainsKey)
            .Distinct().DefaultIfEmpty("ungrouped").Select(key =>
            {
                var cluster = new KubeRow(p, key);
                string address = "Kubernetes · " + p.Context + " · " + p.Selected.Server;
                // A display adapter only; cluster credentials and configuration never enter the vault.
                var display = new SyncedConnection(cluster.Key, p.Name, p.Selected.Server, Protocol: "kubernetes");
                return new SavedRow(display, key, address,
                    p.Name + " " + address + " " + groups.GetValueOrDefault(key, Strings.Get("Ungrouped")), cluster);
            }))).ToArray();
        bool grouped = rows.Any(row => row.GroupId != "ungrouped");
        var matches = rows.Where(row => terms.All(term => row.SearchText.Contains(term, StringComparison.OrdinalIgnoreCase)));
        foreach (var group in matches.GroupBy(row => row.GroupId)
            .OrderBy(g => groups.GetValueOrDefault(g.Key, Strings.Get("Ungrouped")), StringComparer.CurrentCultureIgnoreCase))
        {
            var title = groups.GetValueOrDefault(group.Key, Strings.Get("Ungrouped"));
            if (grouped)
            {
                bool folded = Folded.Contains(group.Key);
                list.Items.Add(GroupHeader(group.Key, title, group.Count(), folded));
                if (folded) continue;
            }
            foreach (var row in group.OrderByDescending(row =>
                    sort.SelectedIndex == 1 ? useCounts.GetValueOrDefault(row.Profile.Id) : 0)
                .ThenBy(row => row.Profile.DisplayName(), StringComparer.CurrentCultureIgnoreCase))
            {
                var p = row.Profile;
                var item = ConnectionRow(p, p.DisplayName(), row.Address, blocked.Contains(p.Id),
                    group: grouped ? title : null, cluster: row.Cluster);
                list.Items.Add(item);
                if (id == p.Id) list.SelectedItem = item;
            }
        }
        if (restoreFocus && list.SelectedItem is ListBoxItem selected) FocusRow(selected);
        clearSearch.IsVisible = !string.IsNullOrEmpty(search.Text);
        empty.IsVisible = list.Items.Count == 0;
        empty.Text = q.Length == 0 ? EmptyAddressBook : Strings.Get("No matching connections");
        sync.IsEnabled = !Account.Busy;
        sync.IsVisible = !Account.SigningIn;
        cancelSignIn.IsVisible = Account.SigningIn;
        status.Text = Account.Status;
        if (clusterLoadFailed) status.Text += "\nUnable to load Kubernetes profiles. Reopen Kubernetes from Manage to retry.";
        UpdateTarget();
        UpdateButtons();
    }

    internal static string ShellHint =>
        string.Join(", ", LocalPty.Choices.SkipLast(1)) + " or " + LocalPty.Choices[^1];

    internal static string LocalShell(string? input)
    {
        string name = string.IsNullOrWhiteSpace(input) ? "bash" : input.Trim().ToLowerInvariant();
        if (!LocalPty.IsSupported(name)) throw new FormatException($"Choose {ShellHint}.");
        return name;
    }

    private SyncedConnection CurrentProfile()
    {
        string value = host.Text?.Trim() ?? "";
        string id = Guid.NewGuid().ToString();
        if (Protocol == "local")
        {
            string name = LocalShell(value);
            return new(id, "", name, Protocol: Protocol);
        }
        var ep = Endpoint.Parse(value, Protocol == "telnet" ? 23 : 22);
        return new(id, "", ep.Host, ep.Port, ep.User, Protocol);
    }

    private async void Quick()
    {
        try { await Connect(CurrentProfile(), quick: true); }
        catch (FormatException e) { InvalidHost(e); }
    }

    private void InvalidHost(FormatException error)
    {
        quickError.Text = Protocol == "local" ? error.Message : error.Message + " Try alice@server or host:2222.";
        quickError.IsVisible = true;
        AutomationProperties.SetHelpText(host, quickError.Text);
        host.Focus();
        host.SelectAll();
    }

    private async void OpenSelected()
    {
        if (SelectedCluster is { } cluster && rowButtons.TryGetValue(cluster.Key, out var open) && open.IsEnabled)
        {
            await OpenKubernetes(cluster.Profile.Id);
            return;
        }
        // Keyboard and double-click activation obey the same state as Connect.
        if (Selected is { } p && rowButtons.TryGetValue(p.Id, out var button) && button.IsEnabled)
            await Connect(p);
    }

    private async void EditSelected()
    {
        if (SelectedCluster is { } cluster) await OpenKubernetes(cluster.Profile.Id);
        else Edit(Selected);
    }

    private async Task OpenKubernetes(Guid? selected = null, Window? owner = null)
    {
        try
        {
            var store = clusterStore ?? throw new InvalidOperationException("Reconnect to the credential broker.");
            await KubernetesWindow.OpenAsync(owner ?? this, store,
                id => ConnectionIconPicker.Preview(ConnectionIcon.Read(Account.State, id.ToString(), true), true),
                (owner, id, title, server) => EditIcon(owner, id.ToString(), title, server, true), selected);
        }
        catch (Exception e) { await Warn(this, e.Message); }
        finally { ReloadAddressBook(); }
    }

    internal async Task<Guid?> Connect(SyncedConnection p, bool quick = false,
        BoostSSH.Launching.LaunchRequest? launch = null, string? assistant = null,
        CancellationToken ct = default)
    {
        try
        {
            var source = Account.State;
            var reviewed = p;
            if (assistant != null)
            {
                var route = App.Route(p, source.Connections).Append(p)
                    .Select(c => AgentPrompt.Display(ConnectionAddress.Format(c.Protocol, c.Username, c.Host, c.Port)));
                if (await Choose(this, "Open saved connection?",
                    $"{assistant} wants to open {AgentPrompt.Display(p.DisplayName())}.\n\n{string.Join("\n→ ", route)}\n\n" +
                    "The assistant can see connection status. Terminal output stays private unless you share a selection.",
                    ct, "Connect", "Cancel") != "Connect") return null;
            }
            if (p.Protocol == "local" && !LocalPty.IsSupported(p.Host))
            {
                await Warn(this, $"This shell isn’t available here. Edit the connection and choose {ShellHint}.");
                return null;
            }
            if (p.Protocol == "telnet" && await Choose(this, "Unencrypted Telnet",
                "This session sends your input, including passwords, in plain text.", "Connect", "Cancel") != "Connect") return null;
            if (p.Protocol is "ssh" or "mosh" && string.IsNullOrEmpty(p.Username))
            {
                var name = await Ask(this, Strings.Get("SSH login"), Strings.Get("Username"), ct: ct);
                if (string.IsNullOrWhiteSpace(name)) return null;
                p = p with { Username = name };
            }
            var identity = source.Identities.FirstOrDefault(i => i.Id == p.IdentityId);
            string? snippet = launch?.SnippetId ?? p.SnippetId ?? identity?.SnippetId;
            var startup = source.Snippets.FirstOrDefault(s => s.Id == snippet);
            if (launch?.SnippetId != null && startup == null)
                throw new InvalidOperationException("The selected startup snippet was removed.");
            if (startup != null && await Choose(this, "Startup snippet",
                $"Run “{startup.Name}” on {p.DisplayName()}?\n\n{startup.Content}", ct, "Run", "Cancel") != "Run") return null;
            var forwards = await SavedForwards.Review(this, p, source, ct);
            if (forwards == null) return null;
            ct.ThrowIfCancellationRequested();
            if (launch?.SnippetId != null) new EditGuard(source, Account.State).Snippet(launch.SnippetId);
            if (!quick) new EditGuard(source, Account.State).Launch(reviewed, testingDraft: false);
            // An assistant request must not consume a pending "new tab" target.
            if (assistant != null) return app.Open(p, startup?.Content, forwards: forwards);
            UpdateTarget();
            var id = app.Open(p, startup?.Content,
                group: launch?.NewWindow == true ? Guid.NewGuid() : launch?.Tab == true ? null : targetGroup,
                forwards: forwards, tabs: launch?.Tab == true ? true : null,
                activation: launch?.RequestId ?? default);
            targetGroup = null;
            UpdateTarget();
            // Count explicit saved opens. Quick connect, recovery, and reattaching
            // do not add history. Only the encrypted local profile stores counts.
            if (!quick)
            {
                useCounts[p.Id] = useCounts.GetValueOrDefault(p.Id) + 1;
                app.Store.Set("localOpenCounts", useCounts);
                if (sort.SelectedIndex == 1) Refresh();
            }
            return id;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            if (IsVisible) await Choose(this, "BoostSSH", e.Message, ct, "OK");
            return null;
        }
    }

    private async void SaveQuick()
    {
        try { await Editors.Profile(this, Account, CurrentProfile(), quick: true); }
        catch (FormatException e) { InvalidHost(e); }
        catch (Exception e) { await Warn(this, e.Message); }
    }

    private async void Edit(SyncedConnection? p, bool duplicate = false)
    {
        try { await Editors.Profile(this, Account, p, duplicate); }
        catch (Exception e) { await Warn(this, e.Message); }
    }

    private async void Delete(SyncedConnection p)
    {
        var source = Account.State;
        if (await Choose(this, "Delete connection", $"Remove {p.DisplayName()} from your address book?", "Delete", "Cancel") != "Delete") return;
        try
        {
            Account.Edit(s =>
            {
                if (!s.Connections.Contains(p) || !source.SameConnectionForDeletion(s, p.Id))
                    throw new InvalidOperationException("Saved data changed. Review the connection before deleting it.");
                s.DeleteConnection(p.Id);
            });
            if (useCounts.Remove(p.Id)) app.Store.Set("localOpenCounts", useCounts);
        }
        catch (Exception e) { await Warn(this, e.Message); }
    }

    private async void ExitAll()
    {
        if (app.HasConnections && app.Options.Ask &&
            await Choose(this, "Exit BoostSSH", Strings.Get("Disconnect all sessions and exit?"), "Disconnect", "Cancel") != "Disconnect") return;
        app.Exit();
    }

    private async void Settings()
    {
        var dialog = Panel(Strings.Get("Settings"), out var body).Id("SettingsDialog");
        body.Spacing = 8;
        var general = new StackPanel { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        general.Children.Add(Section(Strings.Get("Terminal")));
        var tabs = Check(Strings.Get("Open connections as tabs"), "Tabs", app.Options.Tabs);
        var compact = Check("Show only icons on inactive tabs when space is tight", "CompactTabs", app.Options.CompactTabs);
        ToolTip.SetTip(compact, "The active tab always keeps its label. Hover over any tab to see its destination.");
        var ask = Check(Strings.Get("Ask before disconnecting"), "AskBeforeClosing", app.Options.Ask);
        var pq = Check("Require post-quantum SSH key exchange", "PQ", app.Options.PqOnly);
        var dark = Check(Strings.Get("Use dark theme"), "Dark", app.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);
        var size = new NumericUpDown { Minimum = 8, Maximum = 42, Value = (decimal)app.Options.Font };
        AutomationProperties.SetName(size, Strings.Get("Terminal font size"));
        var font = Across(Label(Strings.Get("Terminal font size")), size, "*,135");
        foreach (Control c in new Control[] { tabs, compact, ask, pq, dark, font })
            general.Children.Add(c);
        static WrapPanel Options(params Control[] buttons)
        {
            var panel = Actions(buttons);
            panel.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Margin = default;
            return panel;
        }
        var safety = Options(Action(Strings.Get("Security…"), "Security", () => Security(dialog)), Action(Strings.Get("Logs"), "Logs", Logs));
        if (Account.Broker != null && OperatingSystem.IsWindows())
            safety.Children.Add(Action(Strings.Get("SSH agent…"), "SshAgent", async () =>
            {
                try { await AgentWindows.Settings(dialog, Account); }
                catch (Exception ex) { await Warn(dialog, ex.Message); }
            }));
        body.Children.Add(safety);
        var searchConnections = Check("Show saved connections in PowerToys search", "SearchConnections", app.Options.SearchConnections);
        searchConnections.IsVisible = OperatingSystem.IsWindows();
        ToolTip.SetTip(searchConnections, "Publishes connection names, destinations, usernames and groups on this PC. Credentials stay in BoostSSH. Hidden while PIN-locked.");
        general.Children.Add(searchConnections);
        PowerToysSettings(dialog, general, searchConnections);
        general.Children.Add(UiDivider());

        var backup = new StackPanel { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        backup.Children.Add(Section(Strings.Get("Encrypted backup files")));
        backup.Children.Add(Options(Action(Strings.Get("Import…"), "Import", () => Backup(dialog, false)),
            Action(Strings.Get("Export…"), "Export", () => Backup(dialog, true))));
        backup.Children.Add(UiDivider());
        backup.Children.Add(Section("Google Drive"));
        var driveStatus = Label(Account.Status, 13).Id("DriveStatus");
        driveStatus.Classes.Add("muted");
        backup.Children.Add(driveStatus);
        var signOut = Action(Strings.Get("Sign out"), "SignOut", async () =>
        {
            try { Account.SignOut(); dialog.Close(); }
            catch (Exception e) { await Warn(dialog, e.Message); }
        });
        var connectDrive = Action(Strings.Get("Connect Google Drive…"), "ConnectDrive", async () => await SyncFrom(dialog));
        var recover = Action(Strings.Get("Recover…"), "RecoverLinked", async () =>
        {
            var code = await Ask(dialog, "Recover linked vault", "Current recovery code for this Google Drive vault", true);
            if (string.IsNullOrWhiteSpace(code)) return;
            if (await Choose(dialog, "Confirm recovery",
                "Reopen the same vault and merge saved local changes? This will sync those changes to your other devices.",
                "Recover", "Cancel") != "Recover") return;
            try
            {
                await RunDriveSync(dialog, code);
                if (!dialog.IsVisible) return;
                dialog.Close();
                if (Account.State.Conflicts.Count > 0) await Review();
            }
            catch (Exception e) { await Warn(dialog.IsVisible ? dialog : this, Account.Failure(e)); }
        });
        void RefreshDrive()
        {
            driveStatus.Text = Account.Status;
            connectDrive.IsEnabled = Account.SigningIn || !Account.Busy;
            connectDrive.Content = Account.SigningIn ? Strings.Get("Cancel sign-in") :
                Account.State.IsLinked && Account.CanSignOut ? Strings.Get("Sync now") : Strings.Get("Connect Google Drive…");
            signOut.IsEnabled = Account.CanSignOut;
            recover.IsEnabled = Account.State.IsLinked && !Account.Busy;
        }
        RefreshDrive();
        Account.Changed += RefreshDrive;
        dialog.Closed += (_, _) => Account.Changed -= RefreshDrive;
        backup.Children.Add(Options(connectDrive, recover, signOut));

        var assistants = new McpSettingsPage(dialog, app);
        body.Children.Add(new TabControl
        {
            ItemsSource = new[]
            {
                new TabItem { Header = "General", Content = general }.Id("SettingsGeneral"),
                new TabItem { Header = "Sync & backup", Content = backup }.Id("SettingsSync"),
                new TabItem { Header = "AI assistants", Content = assistants.Body }.Id("SettingsAssistants")
            },
            SelectedIndex = 0, MinHeight = 420,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top
        }.Id("SettingsTabs"));
        body.Children.Add(UiDivider());
        var save = Action(Strings.Get("Save"), "SaveSettings", async () =>
        {
            try
            {
                assistants.Save(app);
                app.Configure(new(tabs.IsChecked == true, ask.IsChecked == true, pq.IsChecked == true,
                    (double)(size.Value ?? 15), dark.IsChecked == true, compact.IsChecked == true, searchConnections.IsChecked == true));
                dialog.Close();
            }
            catch (Exception e) { await Warn(dialog, e.Message); }
        }, true);
        var cancel = Action(Strings.Get("Cancel"), "Cancel", dialog.Close);
        cancel.IsCancel = true;
        body.Children.Add(Actions(save, cancel));
        await dialog.ShowDialog(this);
    }

    internal Func<bool,Task<string?>>? SelectBackupPath { get; set; }

    private async void Backup(Window owner, bool export)
    {
        try
        {
            string? file;
            if (SelectBackupPath != null) file = await SelectBackupPath(export);
            else if (export)
            {
                var dest = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    { Title = "Export encrypted backup", SuggestedFileName = "BoostSSH.json", ShowOverwritePrompt = true });
                file = dest?.TryGetLocalPath();
            }
            else
            {
                var pick = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import encrypted backup" });
                file = pick.FirstOrDefault()?.TryGetLocalPath();
            }
            if (file == null) return;
            string? password = await Ask(owner, "Encrypted backup", "File passphrase (separate from your Drive recovery code)", true);
            if (string.IsNullOrEmpty(password)) return;
            if (export)
            {
                if (await Ask(owner, "Encrypted backup", "Repeat file passphrase", true) != password)
                    throw new InvalidDataException("The passphrases do not match.");
                await Account.Backup(file, password, true);
            }
            else
            {
                if (await Choose(owner, "Import", "Merge saved connections and credentials with this profile?", "Import", "Cancel") != "Import") return;
                await Account.Backup(file, password, false);
            }
            await Warn(owner, export ? "Backup saved." : "Backup imported.");
        }
        catch (Exception e) { await Warn(owner, Account.Failure(e)); }
    }

    internal async Task Review(Window? owner = null)
    {
        foreach (var conflict in Account.State.ReviewConflicts())
        {
            var dialog = Panel("Review conflicting changes", out var body);
            body.Children.Add(Label("Choose the version to keep. The selected version will sync to your other devices."));
            var choices = new ListBox
            {
                ItemsSource = conflict.Choices.Select(x => x.Label).ToList(),
                ItemTemplate = new FuncDataTemplate<string>((caption, _) => Label(caption ?? "")),
                SelectedIndex = 0, MaxHeight = 280
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(choices, ScrollBarVisibility.Disabled);
            AutomationProperties.SetName(choices, "Versions");
            var later = Action("Review later", "Later", dialog.Close);
            later.IsCancel = true;
            body.Children.Add(choices);
            body.Children.Add(Actions(Action("Use selected", "Resolve", () => dialog.Close(true), true),
                later));
            if (!await dialog.ShowDialog<bool>(owner ?? this) || choices.SelectedIndex < 0) return;
            var selected = conflict.Choices[choices.SelectedIndex];
            if (await Choose(owner ?? this, "Apply change", selected.Label, "Confirm", "Cancel") != "Confirm") return;
            Account.Edit(s => s.Resolve(conflict, selected.Dot));
        }
    }

    private async void Sync() => await SyncFrom(this);

    private async Task SyncFrom(Window owner)
    {
        try
        {
            if (Account.SigningIn) { Account.CancelSignIn(); return; }
            await RunDriveSync(owner);
            if (owner.IsVisible && Account.State.Conflicts.Count > 0) await Review(owner);
        }
        catch (Exception e) { if (owner.IsVisible) await Warn(owner, Account.Failure(e)); }
    }

    private async Task RunDriveSync(Window owner, string? recoveryCode = null)
    {
        // The launcher may outlive Settings, and a terminal may outlive the
        // launcher. Don't leave a browser listener waiting for a closed window.
        void OwnerClosed(object? sender, EventArgs e) => Account.CancelSignIn();
        owner.Closed += OwnerClosed;
        try
        {
            await Account.Run(true, vaults => owner.IsVisible
                ? SelectVault(owner, vaults)
                : Task.FromResult<(DriveVault?, string)?>(null), recoveryCode);
        }
        finally { owner.Closed -= OwnerClosed; }
    }

    internal static async Task<(DriveVault?, string)?> SelectVault(Window owner, IReadOnlyList<DriveVault> vaults)
    {
        if (vaults.Count == 0)
        {
            var dlg = Panel("Set up Google Drive", out var stack);
            stack.Children.Add(Section("No vault found for this account"));
            stack.Children.Add(Label("Already syncing on another device? Cancel, then choose Settings → Sign out and reconnect with the same Google account."));
            string code = DriveSyncClient.NewRecoveryCode();
            var key = Field("Personal recovery key", "RecoveryCode", code);
            key.FlowDirection = FlowDirection.LeftToRight;
            key.IsReadOnly = true;
            key.TextWrapping = TextWrapping.Wrap;
            key.FontFamily = Ui.Monospace;
            stack.Children.Add(UiDivider());
            stack.Children.Add(Section("Personal recovery key"));
            stack.Children.Add(Label("Save this recovery code in a safe place. You’ll need it to unlock the vault on another device."));
            stack.Children.Add(key);
            var cancel = Action(Strings.Get("Cancel"), "Cancel", dlg.Close);
            cancel.IsCancel = true;
            dlg.Opened += (_, _) => cancel.Focus();
            stack.Children.Add(Actions(Action("I saved the key · Create vault", "CreateVault", () => dlg.Close(true), true), cancel));
            if (await dlg.ShowDialog<bool>(owner)) return (null, code);
            return null;
        }
        var dialog = Panel("Recover configuration", out var body);
        var target = new ComboBox
        {
            ItemsSource = vaults.Select(x => x.Name).ToList(),
            PlaceholderText = "Choose a vault", SelectedIndex = vaults.Count == 1 ? 0 : -1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        }.Id("DriveVault");
        AutomationProperties.SetName(target, "Personal vault");
        var recovery = Field("Personal recovery key", "RecoveryCode", secret: true);
        recovery.FlowDirection = FlowDirection.LeftToRight;
        AutomationProperties.SetName(recovery, "Personal recovery key");
        body.Children.Add(Label("Choose your existing vault. BoostSSH will merge its saved connections with those on this PC."));
        body.Children.Add(Section("Personal vault"));
        body.Children.Add(target);
        body.Children.Add(Section("Personal recovery key"));
        body.Children.Add(Label("On your other device, open Google Drive sync → Recovery → Personal recovery key.", 13));
        body.Children.Add(recovery);
        var recover = Action(Strings.Get("Recover"), "Recover", () => dialog.Close(true), true);
        recover.IsEnabled = false;
        void Update() => recover.IsEnabled = target.SelectedIndex >= 0 && !string.IsNullOrWhiteSpace(recovery.Text);
        recovery.TextChanging += (_, _) => Update();
        target.SelectionChanged += (_, _) => Update();
        var dismiss = Action(Strings.Get("Cancel"), "Cancel", dialog.Close);
        dismiss.IsCancel = true;
        body.Children.Add(Actions(recover, dismiss));
        dialog.Opened += (_, _) =>
        {
            if (target.SelectedIndex < 0) target.Focus();
            else recovery.Focus();
        };
        if (await dialog.ShowDialog<bool>(owner) && target.SelectedIndex >= 0 && !string.IsNullOrWhiteSpace(recovery.Text))
            return (vaults[target.SelectedIndex], recovery.Text);
        return null;
    }
}
