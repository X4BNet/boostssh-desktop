using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow : Window
{
    private readonly WorkspaceClient client;
    private readonly CancellationTokenSource lifetime = new();
    private readonly KubeEdit profile;
    private readonly TextBlock footer = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ContentControl page = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ComboBox scope = new() { MinWidth = 152, MaxWidth = 260 };
    private readonly StackPanel navigation = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly List<Button> links = [];
    private readonly SemaphoreSlim preferenceWrite = new(1);
    private CancellationTokenSource view = new();
    private JsonObject Preferences { get; set; } = new();
    private string Namespace => scope.SelectedItem is string ns && ns != AllNamespaces ? ns : "";
    private const string AllNamespaces = "All namespaces";
    private int tab;
    private bool initializing = true;

    internal KubeWorkspaceWindow(WorkspaceClient client, KubeEdit profile, string server, string route,
        LiveClusterStream[]? resumed = null)
    {
        this.client = client;
        this.server = server;
        this.route = route;
        FlowDirection = System.Globalization.CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft
            ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        this.profile = profile;
        Title = $"{profile.Name} · Kubernetes — BoostSSH";
        Width = 1160;
        Height = 760;
        MinWidth = 780;
        MinHeight = 530;
        var address = Heading(profile.Name);
        var endpoint = new TextBlock { Text = $"{profile.Context}  ·  {server}  ·  {route}",
            TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(endpoint, endpoint.Text);
        var header = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 16 };
        header.Children.Add(new StackPanel { Spacing = 2, Children = { address, endpoint } });
        var namespaces = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = "Namespace" }, scope } };
        Grid.SetColumn(namespaces, 1);
        header.Children.Add(namespaces);
        var console = Action("kubectl…", KubectlConsole);
        console.VerticalAlignment = VerticalAlignment.Bottom;
        Identify(console, "Kubectl", "Local kubectl console");
        var sessions = Action("Sessions…", ShowSessions);
        Identify(sessions, "Sessions", "Active sessions and file transfers");
        var actions = Horizontal(sessions, console);
        actions.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(actions, 2);
        header.Children.Add(actions);
        Identify(scope, "Scope", "Namespace");
        scope.ItemsSource = new[] { AllNamespaces, profile.Namespace };
        scope.SelectedIndex = 1;
        scope.SelectionChanged += async (_, _) =>
        {
            if (!initializing) await Safe(() => Navigate(tab));
        };
        foreach (var name in new[] { "Overview", "Resources", "Metrics", "Applications", "History" })
        {
            int index = links.Count;
            var button = Action(name, () => Navigate(index));
            Identify(button, name, name);
            links.Add(button);
            navigation.Children.Add(button);
        }
        var refresh = Action("Refresh", () => Navigate(tab));
        var apply = Action("Apply YAML…", ApplyManifest);
        var tools = Horizontal(refresh, apply);
        var bar = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(tools, Dock.Right);
        bar.Children.Add(tools);
        bar.Children.Add(navigation);
        var top = new StackPanel { Spacing = 14, Margin = new Thickness(18, 14, 18, 12), Children = { header, bar } };
        var foot = new Border { Classes = { "footer" }, Padding = new Thickness(18, 10), Child = footer };
        Identify(footer, "State", "Status");
        page.Margin = new Thickness(18, 0, 18, 12);
        var panel = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(foot, Dock.Bottom);
        panel.Children.Add(top);
        panel.Children.Add(foot);
        panel.Children.Add(page);
        Content = panel;
        bool opened = false;
        Opened += async (_, _) =>
        {
            if (opened) return;
            opened = true;
            foreach (var stream in resumed ?? []) _ = Safe(() => RestoreStream(stream));
            await Safe(LoadWorkspace);
        };
        Closing += (_, e) =>
        {
            if (hosted.Count == 0 || e.CloseReason != WindowCloseReason.WindowClosing) return;
            // The workspace client also serves independent terminal tabs.
            e.Cancel = true;
            foreach (var child in OwnedWindows.ToArray()) child.Close();
            view.Cancel();
            Hide();
        };
        Closed += async (_, _) =>
        {
            lifetime.Cancel();
            foreach (var tool in hosted.ToArray()) tool.Close();
            view.Cancel();
            await client.DisposeAsync();
        };
    }

    private async Task RestoreStream(LiveClusterStream state)
    {
        if (state.Kind == "exec")
        {
            await OpenTerminal(new(state.Namespace, state.Name, state.Uid, state.Container, ""), state.Attach, resume: state);
            return;
        }
        var tool = new PodTool(this, "Port forward · " + state.Name);
        tool.Display(new TextBlock { Text = $"127.0.0.1:{state.Port} · Close to stop forwarding." });
        using var active = TrackSession(tool, "Port forward", $"{state.Namespace}/{state.Name} · 127.0.0.1:{state.Port}", tool.Close);
        await using var forward = client.Resume(state.Id);
        while (!(await forward.Next(tool.Stop)).Complete) { }
        tool.Report("Forward ended");
    }

    private async Task LoadWorkspace()
    {
        Status("Opening workspace…");
        Preferences = await client.Preferences(null, lifetime.Token);
        initializing = false;
        await Navigate(0);
    }

    private static void Identify(Control c, string id, string name)
    {
        AutomationProperties.SetAutomationId(c, "Workspace." + id);
        AutomationProperties.SetName(c, name);
    }

    private static Button Action(string label, Func<Task> run)
    {
        var button = new Button { Content = label, MinHeight = 32 };
        AutomationProperties.SetName(button, label);
        button.Click += async (_, _) =>
        {
            if (!button.IsEnabled) return;
            // Navigation can remove this button before discovery or the next
            // API call fails. Keep the originating window for error reporting.
            var origin = TopLevel.GetTopLevel(button);
            button.IsEnabled = false;
            try { await run(); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (origin is KubeWorkspaceWindow { IsVisible: true } owner) owner.Status(Failure(ex), true);
                else if (origin is Window { IsVisible: true } dialog)
                    await Alert(dialog, "Kubernetes", Failure(ex), false);
            }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    private static string Failure(Exception ex) => ex is InvalidDataException or InvalidOperationException ? ex.Message :
        "Unable to complete this operation. Check the connection and the selected target.";

    private async Task Safe(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status(Failure(ex), true); }
    }

    private void Status(string text, bool error = false)
    {
        footer.Text = text;
        footer.Classes.Set("danger", error);
    }

    private static TextBlock Heading(string text) => new()
        { Text = text, FontSize = 17, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private static StackPanel Horizontal(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var c in controls) row.Children.Add(c);
        return row;
    }
    private static TextBox Document(string value) => new()
    {
        Text = value, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalContentAlignment = VerticalAlignment.Top, FontFamily = FontFamily.Parse("Cascadia Mono, Consolas, DejaVu Sans Mono")
    };
    private static string Pretty(JsonNode? node) => node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "";

    private Task<bool> Confirm(string title, string details) =>
        Alert(this, title, $"{profile.Name}  ·  {profile.Context}\n\n{details}", true);

    private static async Task<bool> Alert(Window owner, string title, string details, bool ask)
    {
        var dialog = new Window { Title = title, Width = 550, Height = 370, MinWidth = 380, MinHeight = 225,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var cancel = new Button { Content = ask ? "Cancel" : "Close", IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        var row = Horizontal(cancel);
        if (ask)
        {
            var accept = new Button { Content = "Confirm", Classes = { "accent" } };
            accept.Click += (_, _) => dialog.Close(true);
            row.Children.Add(accept);
        }
        row.Margin = new Thickness(0, 12, 0, 0);
        row.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(row, Dock.Bottom);
        dialog.Content = new DockPanel { Margin = new Thickness(16), Children = { row, Document(details) } };
        dialog.Opened += (_, _) => cancel.Focus();
        return await dialog.ShowDialog<bool>(owner);
    }

    private async Task SavePreferences()
    {
        await preferenceWrite.WaitAsync(lifetime.Token);
        try { await client.Preferences(Preferences, lifetime.Token); }
        finally { preferenceWrite.Release(); }
    }

    private async Task Record(string action, string target, string outcome)
    {
        var events = Preferences["history"] as JsonArray ?? new();
        if (events.Parent == null) Preferences["history"] = events;
        events.Insert(0, new JsonObject { ["time"] = DateTimeOffset.UtcNow.ToString("u"),
            ["action"] = action, ["target"] = target, ["outcome"] = outcome });
        while (events.Count > 150) events.RemoveAt(events.Count - 1);
        await SavePreferences();
        SessionsChanged?.Invoke();
    }

    private async Task Navigate(int index)
    {
        view.Cancel();
        view.Dispose();
        view = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        tab = index;
        for (int i = 0; i < links.Count; i++)
        {
            links[i].Classes.Set("accent", i == index);
            links[i].Classes.Set("flat", i != index);
        }
        var ct = view.Token;
        page.Content = new TextBlock { Text = "Loading…" };
        Status($"{profile.Context} · {scope.SelectedItem}");
        switch (index)
        {
            case 0: await Overview(ct); break;
            case 1: await Explorer(ct); break;
            case 2: await Metrics(ct); break;
            case 3: page.Content = Applications(); break;
            case 4: page.Content = History(); break;
        }
    }

    private Control History()
    {
        var panel = new StackPanel { Spacing = 10 };
        WorkspaceCopies(panel);
        SavedViews(panel);
        foreach (var (key, label) in new[] { ("bookmarks", "Bookmarks"), ("recent", "Recent resources") })
        {
            panel.Children.Add(Heading(label));
            foreach (var entry in Preferences[key].Items().OfType<JsonObject>().ToArray())
            {
                var link = Action(TargetName(entry), () => Inspect(entry.Copy(), lifetime.Token));
                if (key != "bookmarks") panel.Children.Add(link);
                else panel.Children.Add(Horizontal(link, Action("Remove", async () =>
                {
                    Preferences[key]!.AsArray().Remove(entry);
                    await SavePreferences();
                    page.Content = History();
                })));
            }
        }
        panel.Children.Add(Heading("Operation history"));
        foreach (var entry in Preferences["history"].Items())
            panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = $"{entry.Str("time")}   {entry.Str("action")}   {entry.Str("target")}   {entry.Str("outcome")}" });
        panel.Children.Add(new TextBlock { Text = "History stays on this device. Interrupted operations are never replayed." });
        return new ScrollViewer { Content = panel };
    }

    private async Task Overview(CancellationToken ct)
    {
        var data = await client.Call("overview", new() { ["namespace"] = Namespace }, ct);
        ct.ThrowIfCancellationRequested();
        if (data is not JsonObject sections) throw new InvalidDataException("Cluster overview unavailable.");
        var names = new[] { AllNamespaces, profile.Namespace, Namespace }.Concat(sections["namespaces"].Items()
            .Select(item => item["metadata"].Str("name"))).Where(s => s.Length > 0).Distinct().ToArray();
        var current = scope.SelectedItem;
        initializing = true;
        scope.ItemsSource = names;
        scope.SelectedItem = current;
        initializing = false;
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Heading("Cluster health"));
        var buttons = new WrapPanel();
        foreach (var (name, group) in new[] { ("pods",""), ("deployments","apps"), ("statefulsets","apps"),
                     ("daemonsets","apps"), ("nodes",""), ("namespaces","") })
        {
            var section = sections[name];
            var rows = section.Items().ToList();
            var unavailable = section?["overview"]?["complete"]?.ToString() == "false" || section?["items"] == null;
            var issue = rows.Count(WorkspaceResources.NeedsAttention);
            var count = unavailable && rows.Count == 0 ? "Unavailable" :
                $"{rows.Count}{(unavailable ? "+" : "")} total" + (issue == 0 ? "" : $" · {issue} to review");
            var button = Action($"{char.ToUpperInvariant(name[0])}{name[1..]} · {count}", () => Browse(group, name));
            button.MinWidth = 195;
            button.MinHeight = 74;
            button.Margin = new Thickness(0, 0, 8, 8);
            buttons.Children.Add(button);
        }
        panel.Children.Add(buttons);
        panel.Children.Add(Heading("Warnings in the last hour"));
        var events = sections["events"].Items().ToArray();
        if (events.Length == 0)
            panel.Children.Add(new TextBlock { Text = sections["events"]?["items"] == null ? "Event access unavailable." : "No warnings returned." });
        foreach (var e in events.Take(30))
            panel.Children.Add(new TextBlock { Text = $"{e["involvedObject"].Str("name")}   {e.Str("reason")}   {e.Str("message")}",
                TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(Action("View events", () => Browse("", "events")));
        panel.Children.Add(Heading("CPU and memory"));
        var metrics = sections["nodeMetrics"].Items().Select(n => $"{n["metadata"].Str("name")}   CPU {n["usage"].Str("cpu")}   Memory {n["usage"].Str("memory")}")
            .Concat(sections["podMetrics"].Items().SelectMany(p => p["containers"].Items().Select(c =>
                $"{p["metadata"].Str("name")} / {c.Str("name")}   CPU {c["usage"].Str("cpu")}   Memory {c["usage"].Str("memory")}")));
        panel.Children.Add(new TextBlock { Text = string.Join("\n", metrics.Take(100).DefaultIfEmpty("Metrics API unavailable or empty.")) });
        page.Content = new ScrollViewer { Content = panel };
        Status($"Overview · {scope.SelectedItem} · {DateTime.Now:t}");
    }

    private async Task Metrics(CancellationToken ct)
    {
        var candidates = await client.Call("prometheus", new(), ct);
        ct.ThrowIfCancellationRequested();
        var sources = candidates.Items().SelectMany(s => s["spec"]?["ports"].Items().Select(p =>
            (Namespace: s["metadata"].Str("namespace"), Name: s["metadata"].Str("name"), Port: p.Str("port"))) ?? []).ToArray();
        if (sources.Length == 0)
        {
            page.Content = new TextBlock { Text = "No Prometheus service found. Check service discovery permissions or use Overview for the metrics API." };
            return;
        }
        var source = new ComboBox { ItemsSource = sources.Select(s => $"{s.Namespace}/{s.Name}:{s.Port}").ToArray(), SelectedIndex = 0 };
        var range = new ComboBox { ItemsSource = new[] { "1 hour", "6 hours", "24 hours" }, SelectedIndex = 0 };
        var query = new TextBox { Text = "up", PlaceholderText = "PromQL query" };
        var display = new ScrollViewer();
        var run = Action("Run query", async () =>
        {
            var service = sources[source.SelectedIndex];
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var span = new[] { 3600, 21600, 86400 }[range.SelectedIndex];
            var result = await client.Call("prometheus", new()
            {
                ["namespace"] = service.Namespace, ["service"] = service.Name, ["port"] = service.Port, ["query"] = query.Text,
                ["start"] = (now - span).ToString(), ["end"] = now.ToString(), ["step"] = (span / 100).ToString()
            }, ct);
            var rows = new StackPanel { Spacing = 10 };
            foreach (var series in result?["data"]?["result"].Items().Take(100) ?? [])
            {
                var points = series["values"].Items().OfType<JsonArray>().Where(a => a.Count == 2).Select(a =>
                    double.TryParse(a[1]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var x) ? x : double.NaN)
                    .Where(double.IsFinite).ToArray();
                if (points.Length == 0) continue;
                rows.Children.Add(new TextBlock { Text = series.Str("metric"), TextWrapping = TextWrapping.Wrap });
                double lo = points.Min(), hi = points.Max();
                var plot = new Avalonia.Controls.Shapes.Polyline { Height = 88, Width = 600, HorizontalAlignment = HorizontalAlignment.Left,
                    StrokeThickness = 2, Stroke = Brushes.SteelBlue, Points = points.Select((x,i) =>
                        new Point(i * 596.0 / Math.Max(1, points.Length - 1), 85 - (x - lo) / Math.Max(1e-14, hi-lo) * 82)).ToList() };
                rows.Children.Add(plot);
                rows.Children.Add(new TextBlock { Text = $"Min {lo:g4}    Max {hi:g4}    Latest {points[^1]:g4}" });
            }
            display.Content = rows.Children.Count > 0 ? rows : new TextBlock { Text = "No matching time series." };
        });
        var tools = new StackPanel { Spacing = 10, Children = { Heading("Prometheus"), Horizontal(source, range, run), query } };
        DockPanel.SetDock(tools, Dock.Top);
        page.Content = new DockPanel { Children = { tools, display } };
    }
}
