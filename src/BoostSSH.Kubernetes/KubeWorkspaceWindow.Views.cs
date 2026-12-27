using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private JsonObject? savedFilter;

    private void WorkspaceCopies(StackPanel panel)
    {
        var names = new[] { "" }.Concat(client.Copies).ToArray();
        var select = new ComboBox { ItemsSource = names.Select(n => n == "" ? "Default workspace" : "Copy · " + n).ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(names, client.WorkspaceName)), Width = 220 };
        Identify(select, "Workspaces", "Saved workspaces");
        var copy = new TextBox { PlaceholderText = "New workspace name", Width = 210, MaxLength = 60 };
        Identify(copy, "Copy", "New workspace name");
        async Task Switch(string name, bool fork = false, bool remove = false)
        {
            if (OwnedWindows.Any()) throw new InvalidDataException("Close the workspace tools before switching copies.");
            if (remove && !await Confirm("Remove " + name + "?", "This deletes this local copy, including its saved drafts.")) return;
            await preferenceWrite.WaitAsync(lifetime.Token);
            try
            {
                Preferences = await client.Preferences(fork ? Preferences : null, lifetime.Token, name, fork, remove);
                page.Content = History();
                Status(client.WorkspaceName == "" ? "Default workspace" : "Workspace · " + client.WorkspaceName);
            }
            finally { preferenceWrite.Release(); }
        }
        panel.Children.Add(Heading("Local workspace"));
        var actions = new WrapPanel { Children =
        {
            select, Action("Load / reload", () => Switch(names[select.SelectedIndex])),
            copy, Action("Save a copy", () => Switch(copy.Text?.Trim() ?? "", fork: true))
        } };
        if (client.WorkspaceName != "")
            actions.Children.Add(Action("Remove current copy…", () => Switch(client.WorkspaceName, remove: true)));
        foreach (var child in actions.Children) child.Margin = new Thickness(0, 0, 6, 6);
        panel.Children.Add(actions);
    }

    private async Task SaveView(ResourceType kind, string labels, string fields, string filter, int sort)
    {
        var views = Preferences["views"] as JsonArray ?? [];
        if (views.Parent == null) Preferences["views"] = views;
        var entry = kind.Request(Namespace);
        entry["filter"] = filter;
        entry["labels"] = labels;
        entry["fields"] = fields;
        entry["sort"] = sort;
        entry["scope"] = Namespace;
        foreach (var copy in views.OfType<JsonObject>().Where(x => JsonNode.DeepEquals(x, entry)).ToArray())
            views.Remove(copy);
        views.Insert(0, entry);
        while (views.Count > 32) views.RemoveAt(views.Count - 1);
        await SavePreferences();
        Status("Saved to History → Saved views.");
    }

    private void SavedViews(StackPanel panel)
    {
        panel.Children.Add(Heading("Saved views"));
        foreach (var entry in Preferences["views"].Items().OfType<JsonObject>())
        {
            var label = string.Join(" · ", new[] { entry.Str("scope") is { Length: > 0 } s ? s : AllNamespaces,
                entry.Str("resource"), entry.Str("group"), entry.Str("labels"), entry.Str("fields"), entry.Str("filter") }
                .Where(s => s.Length != 0));
            var visit = Action(label, async () =>
            {
                string ns = entry.Str("scope") is { Length: > 0 } n ? n : AllNamespaces;
                initializing = true;
                if (!scope.Items.Contains(ns)) scope.ItemsSource = scope.Items.OfType<string>().Append(ns).ToArray();
                scope.SelectedItem = ns;
                initializing = false;
                savedFilter = entry;
                await Browse(entry.Str("group"), entry.Str("resource"));
            });
            panel.Children.Add(Horizontal(visit, Action("Forget view", async () =>
            {
                Preferences["views"]!.AsArray().Remove(entry);
                await SavePreferences();
                page.Content = History();
            })));
        }
    }

    // Metadata search uses the preferred discovery version once per kind. No Secret payloads.
    private async Task FindAcross(string term, CancellationToken token)
    {
        if (term.Length < 2) throw new InvalidDataException("Type at least two characters in Filter to search across kinds.");
        var ns = Namespace;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var matches = new ListBox();
        Identify(matches, "Matches", "Search results");
        var summary = new TextBlock { Text = "Searching available resources…", TextWrapping = TextWrapping.Wrap };
        var body = new DockPanel();
        var cancel = Action("Stop search", () => stop.CancelAsync());
        var header = Horizontal(cancel, summary);
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        body.Children.Add(matches);
        var dialog = new Window { Title = $"Find resources · {term}", Width = 650, Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new Border { Padding = new Thickness(14), Child = body } };
        dialog.Closed += (_, _) => { if (!stop.IsCancellationRequested) stop.Cancel(); };
        dialog.Show(this);
        int denied = 0, checkedKinds = 0;
        try
        {
            foreach (var kind in catalog.DistinctBy(x => (x.Group, x.Resource)))
            {
                var args = kind.Request(ns);
                for (int i = 0; i < 20; i++)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    JsonNode? results;
                    try { results = await client.Call("findResources", args, stop.Token); }
                    catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
                    { denied++; break; }
                    foreach (var row in results.Items().Where(x => x.Str("name").Contains(term, StringComparison.OrdinalIgnoreCase)))
                    {
                        var target = kind.Request(row.Str("namespace"));
                        target["name"] = row.Str("name");
                        target["uid"] = row.Str("uid");
                        matches.Items.Add(Action(TargetName(target), () => Inspect(target, lifetime.Token)));
                        if (matches.ItemCount >= 200)
                        {
                            summary.Text = "First 200 matches. Narrow the filter to see other results.";
                            return;
                        }
                    }
                    string next = results.Str("continue");
                    if (next.Length == 0) break;
                    args["continue"] = next;
                }
                summary.Text = $"{matches.ItemCount} matches · {++checkedKinds} kinds checked · {denied} unavailable";
            }
        }
        catch (OperationCanceledException) { summary.Text = "Search stopped."; }
        finally
        {
            cancel.IsEnabled = false;
            // The results window can outlive its search.
            if (!stop.IsCancellationRequested) stop.Cancel();
        }
    }

    private async Task Related(JsonObject target, JsonObject resource, CancellationToken token)
    {
        var related = await client.Call("relations", target, token);
        var panel = new StackPanel { Spacing = 8 };
        if (catalog.Length == 0) catalog = WorkspaceResources.Discover(await client.Call("discover", new(), token));
        foreach (var owner in resource["metadata"]?["ownerReferences"].Items() ?? [])
        {
            string api = owner.Str("apiVersion");
            var type = catalog.FirstOrDefault(k => k.Kind == owner.Str("kind") && api ==
                (k.Group.Length == 0 ? k.Version : k.Group + "/" + k.Version));
            if (type == null) continue;
            var parent = type.Request(target.Str("namespace"));
            parent["name"] = owner.Str("name");
            parent["uid"] = owner.Str("uid");
            panel.Children.Add(Action("Owner · " + TargetName(parent), () => Inspect(parent, lifetime.Token)));
        }
        foreach (var row in related.Items().OfType<JsonObject>())
            panel.Children.Add(Action(TargetName(row), () => Inspect(row.Copy(), lifetime.Token)));
        if (panel.Children.Count == 0)
            panel.Children.Add(new TextBlock { Text = "No visible owner or dependent resources." });
        if (related?["warnings"].Items().Any() == true)
            panel.Children.Add(new TextBlock { Text = "Some resource types were unavailable." });
        new Window { Title = "Related resources · " + target.Str("name"), Width = 590, Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = panel, Padding = new Thickness(14) } }.Show(this);
    }
}
