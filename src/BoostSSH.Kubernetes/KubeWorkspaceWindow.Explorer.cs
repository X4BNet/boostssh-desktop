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
        var type = new ComboBox { Width = 300, ItemsSource = catalog.OrderByDescending(k => pins.Contains(k.Key))
            .ThenBy(k => k.Kind).ToArray() };
        var saved = savedFilter;
        savedFilter = null;
        var requested = catalog.FirstOrDefault(x => x.Group == requestedGroup && x.Resource == requestedKind
            && (saved == null || x.Version == saved.Str("version")));
        if (saved != null && requested == null)
            throw new InvalidDataException("This saved API version is unavailable. Select the current kind from Resources.");
        type.SelectedItem = requested ?? catalog[0];
        var labels = new TextBox { PlaceholderText = "Label selector · app=web", Width = 215 };
        var fields = new TextBox { PlaceholderText = "Field selector", Width = 245 };
        ToolTip.SetTip(fields, "For example, status.phase=Running");
        var filter = new TextBox { PlaceholderText = "Filter by name, namespace or labels", Width = 265 };
        var sort = new ComboBox { ItemsSource = new[] { "Name", "Namespace", "Newest", "Health" }, SelectedIndex = 0 };
        var watch = new CheckBox { Content = "Watch" };
        if (saved != null)
        {
            fields.Text = saved.Str("fields");
            labels.Text = saved.Str("labels");
            filter.Text = saved.Str("filter");
            if (int.TryParse(saved.Str("sort"), out int choice) && choice is >= 0 and <= 3) sort.SelectedIndex = choice;
        }
        var all = new ListBox();
        Identify(type, "Kind", "Resource type");
        Identify(all, "List", "Resources");
        Identify(labels, "Labels", "Label selector");
        Identify(fields, "Fields", "Field selector");
        Identify(filter, "Filter", "Filter resources");
        Identify(sort, "Sort", "Sort resources");
        var items = new Dictionary<string, JsonNode>();
        CancellationTokenSource? query = null;
        all.ItemTemplate = new FuncDataTemplate<JsonNode>((item, _) =>
        {
            if (item == null) return null;
            var line = new Grid { ColumnDefinitions = new("2*,*,*,Auto"), ColumnSpacing = 12, MinHeight = 32 };
            var meta = item["metadata"];
            var status = item["status"];
            string[] values = [meta.Str("name"), meta.Str("namespace"), status.Str("phase") is { Length: > 0 } phase
                ? phase : item.Str("kind"), WorkspaceResources.NeedsAttention(item) ? "Review" : "Details  ›"];
            for (int i = 0; i < values.Length; i++)
            {
                var label = new TextBlock { Text = values[i], VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(label, values[i]);
                Grid.SetColumn(label, i);
                line.Children.Add(label);
            }
            return line;
        });

        void Draw()
        {
            var selected = (all.SelectedItem as JsonNode)?["metadata"].Str("uid");
            var visible = items.Values.Where(item => new[] { "name", "namespace", "labels" }
                .Any(field => item["metadata"].Str(field).Contains(filter.Text ?? "", StringComparison.OrdinalIgnoreCase)));
            var ordered = sort.SelectedIndex switch
            {
                1 => visible.OrderBy(i => i["metadata"].Str("namespace")),
                2 => visible.OrderByDescending(i => i["metadata"].Str("creationTimestamp")),
                3 => visible.OrderByDescending(WorkspaceResources.NeedsAttention),
                _ => visible.OrderBy(i => i["metadata"].Str("name"))
            };
            var shown = ordered.ThenBy(i => i["metadata"].Str("name")).ToArray();
            all.ItemsSource = shown;
            all.SelectedItem = shown.FirstOrDefault(i => i["metadata"].Str("uid") == selected);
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
            items.Clear();
            all.ItemsSource = null;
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
        all.DoubleTapped += async (_, _) => await Safe(OpenSelected);
        all.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) await Safe(OpenSelected); };
        sort.SelectionChanged += (_, _) => Draw();
        filter.TextChanged += (_, _) => Draw();
        var pin = Action("Pin / unpin", async () =>
        {
            if (type.SelectedItem is not ResourceType selected) return;
            if (!pins.Add(selected.Key)) pins.Remove(selected.Key);
            Preferences["pins"] = new JsonArray(pins.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            await SavePreferences();
            Status(pins.Contains(selected.Key) ? "Pinned. This type will appear first on your next visit." : "Unpinned.");
        });
        type.SelectionChanged += async (_, _) => await Safe(Load);
        watch.IsCheckedChanged += async (_, _) => await Safe(Load);
        var top = new WrapPanel { Children = { type, pin, labels, fields, Action("Load", Load) } };
        foreach (var child in top.Children) child.Margin = new Thickness(0, 0, 6, 6);
        var actions = new WrapPanel { Children = { filter, sort, watch, Action("Details", OpenSelected),
            Action("Find across kinds…", () => FindAcross(filter.Text?.Trim() ?? "", ct)),
            Action("Save view", () => SaveView((ResourceType)type.SelectedItem!, labels.Text ?? "", fields.Text ?? "",
                filter.Text ?? "", sort.SelectedIndex)) } };
        foreach (var child in actions.Children) child.Margin = new Thickness(0, 0, 6, 4);
        var toolbar = new StackPanel { Margin = new Thickness(0, 0, 0, 8), Children = { top, actions } };
        DockPanel.SetDock(toolbar, Dock.Top);
        page.Content = new DockPanel { Children = { toolbar, all } };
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
