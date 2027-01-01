using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private string requestedGroup = "", requestedKind = "pods";
    private ResourceType[] catalog = [];

    private Task Browse(string group, string resource)
    {
        requestedGroup = group;
        requestedKind = resource;
        return Navigate(1);
    }

    private static string TargetName(JsonObject target) =>
        $"{target.Str("resource")} · {target.Str("namespace")} / {target.Str("name")}";

    private async Task Explorer(CancellationToken ct)
    {
        Status("Discovering Kubernetes APIs…");
        catalog = WorkspaceResources.Discover(await client.Call("discover", new(), ct));
        ct.ThrowIfCancellationRequested();
        if (catalog.Length == 0) throw new InvalidDataException("No listable resources. Check discovery permissions.");
        var pins = Preferences["pins"].Items().Select(x => x.ToString()).ToHashSet();
        var type = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = catalog.OrderByDescending(k => pins.Contains(k.Key))
            .ThenBy(k => k.Kind).ToArray() };
        var saved = savedFilter;
        savedFilter = null;
        var requested = catalog.FirstOrDefault(x => x.Group == requestedGroup && x.Resource == requestedKind
            && (saved == null || x.Version == saved.Str("version")));
        if (saved != null && requested == null)
            throw new InvalidDataException("This saved API version is unavailable. Select the current kind from Resources.");
        type.SelectedItem = requested ?? catalog[0];
        var labels = new TextBox { PlaceholderText = "Label selector · app=web" };
        var fields = new TextBox { PlaceholderText = "Field selector · status.phase=Running" };
        var filter = new TextBox { PlaceholderText = "Filter by name, namespace or labels" };
        var watch = new CheckBox { Content = "Watch", VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(watch, "Follow live updates for this resource type");
        var columns = new BrowserColumns();
        int sort = 0;
        bool reverse = false;
        if (saved != null)
        {
            fields.Text = saved.Str("fields");
            labels.Text = saved.Str("labels");
            filter.Text = saved.Str("filter");
            if (saved["columns"] is JsonArray selected)
            {
                columns.Visible.Clear();
                columns.Visible.Add(0);
                foreach (var column in selected)
                {
                    int index = Array.IndexOf(BrowserColumns.Names, column?.ToString());
                    if (index > 0) columns.Visible.Add(index);
                }
            }
            if (int.TryParse(saved.Str("sort"), out int choice) && columns.Visible.Contains(choice)) sort = choice;
            reverse = saved["reverse"]?.GetValue<bool>() == true;
        }

        var all = new ListBox
        {
            Padding = new Thickness(0), BorderThickness = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<JsonNode>((item, _) => item == null ? null : ResourceLine(item, columns))
        };
        all.PreparingContainer += (_, e) => e.Container.Classes.Add("resource");
        ScrollViewer.SetHorizontalScrollBarVisibility(all, ScrollBarVisibility.Disabled);
        Identify(type, "Kind", "Resource type");
        Identify(all, "List", "Resources");
        Identify(labels, "Labels", "Label selector");
        Identify(fields, "Fields", "Field selector");
        Identify(filter, "Filter", "Filter resources");
        Identify(watch, "Watch", "Watch for changes");
        var items = new Dictionary<string, JsonNode>();
        CancellationTokenSource? query = null;

        var count = new TextBlock { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis };
        var empty = new TextBlock { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        Identify(empty, "Empty", "Resource list message");
        var clearFilter = Action("Clear filter", () =>
        {
            filter.Text = "";
            filter.Focus();
            return Task.CompletedTask;
        });
        Identify(clearFilter, "ClearFilter", "Clear filter");
        clearFilter.HorizontalAlignment = HorizontalAlignment.Center;
        var notice = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 480, Spacing = 10, Children = { empty, clearFilter }
        };
        void Message(string text, bool clear = false, bool error = false)
        {
            empty.Text = text;
            empty.Classes.Set("danger", error);
            clearFilter.IsVisible = clear;
            notice.IsVisible = empty.IsVisible = text.Length != 0;
        }

        // Saved sort indices predate the clickable headings. Keep their original order
        // and default directions, including attention-first health and newest-first age.
        bool loaded = false;
        string[] headings = BrowserColumns.Names;
        string[] ids = ["Name", "Namespace", "Newest", "Health", "Restarts", "Cpu", "Memory", "Ready", "Node", "Labels"];
        var buttons = new Button[headings.Length];
        for (int i = 0; i < headings.Length; i++)
        {
            int column = i;
            var button = buttons[i] = new Button
            {
                Classes = { "flat" }, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left
            };
            button.Click += (_, _) =>
            {
                reverse = sort == column && !reverse;
                sort = column;
                UpdateHeadings();
                Draw();
            };
        }
        var header = new Grid();
        var table = ResourceTable(header, all, notice);
        var viewport = new ScrollViewer
        {
            Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        void FitColumns() => table.Width = Math.Max(columns.MinWidth, viewport.Bounds.Width);
        viewport.SizeChanged += (_, _) => FitColumns();
        void UpdateColumns()
        {
            if (header.Children.FirstOrDefault() is Grid old) old.Children.Clear();
            header.Children.Clear();
            header.Children.Add(columns.Row(index => buttons[index]));
            FitColumns();
        }
        UpdateColumns();
        Identify(header, "Sort", "Sort resources");
        void UpdateHeadings()
        {
            for (int i = 0; i < buttons.Length; i++)
            {
                var button = buttons[i];
                bool selected = i == sort;
                string order = i switch
                {
                    2 => reverse ? "oldest first" : "newest first",
                    3 => reverse ? "attention last" : "attention first",
                    4 or 5 or 6 => reverse ? "lowest first" : "highest first",
                    _ => reverse ? "descending" : "ascending"
                };
                button.Content = headings[i] + (selected ? reverse ? "  ↓" : "  ↑" : "");
                button.FontWeight = selected ? FontWeight.Bold : FontWeight.SemiBold;
                string help = $"Sort by {headings[i]}" + (selected ? $" · {order}" : "");
                ToolTip.SetTip(button, help);
                Identify(button, "Sort" + ids[i], help);
            }
        }
        UpdateHeadings();

        void Draw()
        {
            if (!loaded) return;
            var selected = (all.SelectedItem as JsonNode)?["metadata"].Str("uid");
            string term = filter.Text ?? "";
            var visible = items.Values.Where(item => term.Length == 0 ||
                item["metadata"].Str("name").Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item["metadata"].Str("namespace").Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item["metadata"].Str("labels").Contains(term, StringComparison.OrdinalIgnoreCase));
            IOrderedEnumerable<JsonNode> Order<T>(Func<JsonNode, T> key, bool descending = false) =>
                descending != reverse ? visible.OrderByDescending(key) : visible.OrderBy(key);
            IOrderedEnumerable<JsonNode> OrderOptional<T>(Func<JsonNode, T?> key, bool descending = true) where T : struct =>
                descending != reverse ? visible.OrderByDescending(key) : visible.OrderBy(i =>
                {
                    var value = key(i);
                    return (!value.HasValue, value);
                });
            var ordered = sort switch
            {
                1 => Order(i => i["metadata"].Str("namespace")),
                2 => Order(i => i["metadata"].Str("creationTimestamp"), true),
                3 => Order(WorkspaceResources.NeedsAttention, true),
                4 => OrderOptional(ResourceFacts.Restarts),
                5 or 6 => OrderOptional(i => columns.Usage(i, sort)),
                7 => OrderOptional(ResourceFacts.Readiness, descending: false),
                8 => Order(i => i["spec"].Str("nodeName")),
                9 => Order(i => i["metadata"].Str("labels")),
                _ => Order(i => i["metadata"].Str("name"))
            };
            var shown = ordered.ThenBy(i => i["metadata"].Str("name")).ToArray();
            all.ItemsSource = shown;
            all.SelectedItem = shown.FirstOrDefault(i => i["metadata"].Str("uid") == selected);
            count.Text = term.Length == 0 ? $"{shown.Length:N0} resource{(shown.Length == 1 ? "" : "s")}" :
                $"{shown.Length:N0} of {items.Count:N0} resources";
            Message(items.Count == 0 ? "No resources found. Check the namespace and selectors." :
                shown.Length == 0 ? "No resources match this filter." : "", shown.Length == 0 && term.Length != 0);
            Status($"{shown.Length} shown · {items.Count} loaded" +
                (items.Count == 2000 ? " · limit reached, narrow the selection" : watch.IsChecked == true ? " · Watching" : ""));
        }

        async Task Load()
        {
            if (type.SelectedItem is not ResourceType kind) return;
            query?.Cancel();
            query?.Dispose();
            query = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = query.Token;
            requestedGroup = kind.Group;
            requestedKind = kind.Resource;
            var args = kind.Request(Namespace);
            args["summary"] = true;
            args["selector"] = labels.Text?.Trim() ?? "";
            args["fieldSelector"] = fields.Text?.Trim() ?? "";
            loaded = false;
            count.Text = "Loading…";
            Message($"Loading {kind.Resource}…");
            items.Clear();
            all.ItemsSource = null;
            try { await ReadList(kind, args, token); }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                count.Text = "Unable to load resources";
                if (items.Count == 0) Message(Failure(error), error: true);
                throw;
            }
        }

        async Task ReadList(ResourceType kind, JsonObject args, CancellationToken token)
        {
            for (int attempts = 0; ; attempts++)
            {
                token.ThrowIfCancellationRequested();
                Status($"Loading {kind.Resource}…");
                string next = "", version = "";
                var batch = new Dictionary<string, JsonNode>();
                do
                {
                    args["continue"] = next;
                    var list = await client.Call("list", args, token);
                    token.ThrowIfCancellationRequested();
                    foreach (var row in list.Items())
                        if (batch.Count < 2000 && row["metadata"].Str("uid") is { Length: > 0 } uid) batch[uid] = row;
                    next = list?["metadata"].Str("continue") ?? "";
                    version = list?["metadata"].Str("resourceVersion") ?? "";
                } while (next.Length != 0 && batch.Count < 2000);
                await columns.LoadUsage(client, Namespace, kind, token);
                token.ThrowIfCancellationRequested();
                loaded = true;
                items = batch;
                Draw();
                if (watch.IsChecked != true || batch.Count >= 2000) return;
                args.Remove("continue");
                args["resourceVersion"] = version;
                try { await Follow(args, batch, Draw, token); }
                catch (Exception e) when (e is InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
                { if (attempts >= 4) throw; }
                finally { args.Remove("resourceVersion"); }
                token.ThrowIfCancellationRequested();
                Status("Watch ended. Refreshing the list…");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, 1 << Math.Min(4, attempts))), token);
            }
        }

        Task OpenSelected() => type.SelectedItem is ResourceType selected && all.SelectedItem is JsonNode row
            ? Inspect(WorkspaceResources.Target(selected, row), ct) : Task.CompletedTask;
        var details = new Button { Content = "Details", IsEnabled = false };
        Identify(details, "Details", "Open resource details");
        ToolTip.SetTip(details, "Open the selected resource (Enter or double-click)");
        details.Click += async (_, _) => await Safe(OpenSelected);
        all.SelectionChanged += (_, _) =>
        {
            details.IsEnabled = all.SelectedItem != null;
            details.Classes.Set("accent", details.IsEnabled);
        };
        all.DoubleTapped += async (_, _) => await Safe(OpenSelected);
        all.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter || all.SelectedItem == null) return;
            e.Handled = true;
            await Safe(OpenSelected);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        filter.TextChanged += (_, _) => Draw();

        var pin = new Button();
        pin.Click += async (_, _) => await Safe(TogglePin);
        async Task TogglePin()
        {
            if (type.SelectedItem is not ResourceType selected) return;
            if (!pins.Add(selected.Key)) pins.Remove(selected.Key);
            Preferences["pins"] = new JsonArray(pins.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            UpdatePin();
            await SavePreferences();
            Status(pins.Contains(selected.Key) ? "Pinned. This type will appear first on your next visit." : "Unpinned.");
        }
        void UpdatePin()
        {
            if (type.SelectedItem is not ResourceType kind) return;
            bool pinned = pins.Contains(kind.Key);
            pin.Content = pinned ? "Unpin" : "Pin";
            pin.Classes.Set("chosen", pinned);
            string help = pinned ? "Unpin this resource type" : "Pin this resource type to the top of the list";
            Identify(pin, "Pin", help);
            ToolTip.SetTip(pin, help);
            ToolTip.SetTip(type, kind.ToString());
        }
        UpdatePin();
        type.SelectionChanged += async (_, _) => { UpdatePin(); await Safe(Load); };
        watch.IsCheckedChanged += async (_, _) => await Safe(Load);

        // A watch can run until navigation. Keep Apply available for replacing that query.
        var apply = new Button { Content = "Apply selectors" };
        Identify(apply, "Load", "Apply selectors");
        apply.Click += async (_, _) => await Safe(Load);
        var reset = new Button { Content = "Clear" };
        Identify(reset, "ResetSelectors", "Clear selectors");
        reset.Click += async (_, _) =>
        {
            labels.Text = fields.Text = "";
            await Safe(Load);
        };
        var panel = BrowserRow("*,*,Auto,Auto", labels, fields, apply, reset);
        Identify(panel, "SelectorPanel", "Label and field selectors");
        var selectors = new Button();
        int SelectorCount() => (string.IsNullOrWhiteSpace(labels.Text) ? 0 : 1) +
            (string.IsNullOrWhiteSpace(fields.Text) ? 0 : 1);
        void UpdateSelectors()
        {
            int active = SelectorCount();
            selectors.Content = "Selectors" + (active == 0 ? "" : $" ({active})") + (panel.IsVisible ? "  ▴" : "  ▾");
            string help = (panel.IsVisible ? "Hide" : "Show") + " label and field selectors";
            Identify(selectors, "Selectors", help);
            ToolTip.SetTip(selectors, help);
        }
        panel.IsVisible = SelectorCount() > 0;
        UpdateSelectors();
        selectors.Click += (_, _) =>
        {
            panel.IsVisible = !panel.IsVisible;
            UpdateSelectors();
            if (panel.IsVisible) labels.Focus();
        };
        labels.TextChanged += (_, _) => UpdateSelectors();
        fields.TextChanged += (_, _) => UpdateSelectors();
        panel.KeyDown += async (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter || e.Source is not TextBox) return;
            e.Handled = true;
            await Safe(Load);
        };
        var find = Action("Find across kinds…", () => FindAcross(filter.Text?.Trim() ?? "", ct));
        var save = Action("Save view", () => SaveView((ResourceType)type.SelectedItem!, labels.Text ?? "", fields.Text ?? "",
            filter.Text ?? "", sort, reverse, columns.Shown.Select(i => headings[i])));
        Identify(find, "Find", "Find across resource kinds");
        Identify(save, "SaveView", "Save resource view");
        var choices = new WrapPanel { IsVisible = false };
        Identify(choices, "ColumnOptions", "Visible resource columns");
        var choose = new Button { Content = "Columns  ▾" };
        Identify(choose, "Columns", "Choose resource columns");
        choose.Click += (_, _) =>
        {
            choices.IsVisible = !choices.IsVisible;
            choose.Content = choices.IsVisible ? "Columns  ▴" : "Columns  ▾";
        };
        foreach (int index in BrowserColumns.Order.Skip(1))
        {
            var box = new CheckBox { Content = headings[index], IsChecked = columns.Visible.Contains(index),
                Margin = new Thickness(0, 0, 14, 0) };
            Identify(box, "Show" + ids[index], "Show " + headings[index]);
            choices.Children.Add(box);
            box.IsCheckedChanged += async (_, _) =>
            {
                bool hadUsage = columns.ShowUsage;
                if (box.IsChecked == true) columns.Visible.Add(index);
                else columns.Visible.Remove(index);
                if (!columns.Visible.Contains(sort)) { sort = 0; reverse = false; }
                UpdateHeadings();
                UpdateColumns();
                if (!hadUsage && columns.ShowUsage && loaded && type.SelectedItem is ResourceType kind)
                    await Safe(() => columns.LoadUsage(client, Namespace, kind, query!.Token));
                Draw();
            };
        }
        var toolbar = new StackPanel
        {
            Margin = new Thickness(0, 0, 0, 10), Spacing = 8,
            Children =
            {
                BrowserRow("2*,Auto,3*,Auto", type, pin, filter, find),
                BrowserRow("*,Auto,Auto,Auto,Auto,Auto", count, watch, selectors, choose, save, details),
                panel, choices
            }
        };
        DockPanel.SetDock(toolbar, Dock.Top);
        page.Content = new DockPanel { Children = { toolbar, viewport } };
        _ = Safe(Load);
    }

    private async Task Follow(JsonObject args, Dictionary<string, JsonNode> items, System.Action draw, CancellationToken token)
    {
        await using var stream = client.Start("watch", args);
        using var buffer = new MemoryStream();
        // Keep draining the worker during bursts. Only one redraw can be queued
        // and it must not update the next selection after cancellation.
        IDisposable? redraw = null;
        try
        {
            while (true)
            {
                var frame = await stream.Next(token);
                token.ThrowIfCancellationRequested();
                if (frame.Complete) return;
                if (frame.Data == null) continue;
                foreach (byte b in frame.Data)
                {
                    if (b == 10)
                    {
                        if (buffer.Length == 0) continue;
                        if (!WorkspaceResources.Update(items, JsonNode.Parse(
                            buffer.GetBuffer().AsSpan(0, (int)buffer.Length)))) return;
                        buffer.SetLength(0);
                        redraw ??= Avalonia.Threading.DispatcherTimer.RunOnce(() =>
                        {
                            redraw = null;
                            if (!token.IsCancellationRequested) draw();
                        }, TimeSpan.FromMilliseconds(120));
                    }
                    else if (buffer.Length < 2097152) buffer.WriteByte(b);
                    else return;
                }
            }
        }
        finally
        {
            redraw?.Dispose();
            if (redraw != null && !token.IsCancellationRequested) draw();
        }
    }

    private async Task Inspect(JsonObject target, CancellationToken token)
    {
        var resource = await client.Call("get", target, token) as JsonObject
            ?? throw new InvalidDataException("The object could not be read.");
        token.ThrowIfCancellationRequested();
        if (target.Str("uid") is { Length: > 0 } expected && expected != resource["metadata"].Str("uid"))
            throw new InvalidDataException("This object was replaced. Refresh the list and select the new object.");
        target["resourceVersion"] = resource["metadata"].Str("resourceVersion");
        target["uid"] = resource["metadata"].Str("uid");
        WorkspaceResources.Remember(Preferences, "recent", target, 40);
        await SavePreferences();
        var title = TargetName(target);
        var detail = new Window { Title = title, Width = 910, Height = 700, MinHeight = 430, MinWidth = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var text = Document(Pretty(WorkspaceResources.Display(resource)));
        Identify(text, "Object", "Resource details");
        var info = new TextBlock { Text = $"{title} · version {target.Str("resourceVersion")}", TextWrapping = TextWrapping.Wrap };
        var tools = new WrapPanel();
        void Link(string label, Func<Task> run)
        {
            var button = Action(label, run);
            button.Margin = new Thickness(0, 0, 6, 5);
            tools.Children.Add(button);
        }
        Link("Details", () => { text.Text = Pretty(WorkspaceResources.Display(resource)); return Task.CompletedTask; });
        Link("YAML", async () =>
        {
            var formatted = await client.Call("format", new() { ["text"] = resource.ToJsonString(), ["mask"] = true }, token);
            text.Text = formatted?.ToString();
        });
        Link("Events", async () =>
        {
            var events = await client.Call("list", new() { ["resource"] = "events", ["version"] = "v1",
                ["namespace"] = target.Str("namespace"), ["fieldSelector"] = "involvedObject.uid=" + target.Str("uid") }, token);
            text.Text = Pretty(events);
        });
        Link("Related resources", () => Related(target, resource, lifetime.Token));
        Link("Permissions", async () =>
        {
            var result = new StringBuilder("Permissions for this resource\n");
            foreach (var verb in new[] { "get", "update", "patch", "delete" })
            {
                var check = target.Copy();
                check["action"] = verb;
                var answer = await client.Call("access", check, token);
                result.AppendLine($"{verb}   {(answer?["status"]?["allowed"]?.GetValue<bool>() == true ? "Allowed" : "Denied")}");
            }
            text.Text = result.ToString();
        });
        Link("Bookmark", async () =>
        {
            WorkspaceResources.Remember(Preferences, "bookmarks", target, 128);
            await SavePreferences();
            info.Text = "Bookmarked · " + title;
        });

        var top = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 10), Children = { info, tools } };
        if (target.Str("group") is "" or "apps" or "batch")
            top.Children.Add(PodTools(target, resource));
        top.Children.Add(GitOpsTools(target, resource));
        top.Children.Add(MutationTools(target, resource));
        var scroll = new ScrollViewer { Content = top, MaxHeight = 270 };
        DockPanel.SetDock(scroll, Dock.Top);
        detail.Content = new DockPanel { Margin = new Thickness(14), Children = { scroll, text } };
        detail.Show(this);
    }
}
