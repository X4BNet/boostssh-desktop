using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private Control OverviewPage(JsonObject sections, CancellationToken token)
    {
        Button Summary(string label, string name, string group = "")
        {
            var health = OverviewHealth.Read(name, sections[name]);
            string description = $"{label} · {health.Count} · {health.Summary}";
            var button = Action(description, () => Browse(group, name));
            Identify(button, "Summary." + name, description);
            ToolTip.SetTip(button, description);
            button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Classes.Add("summary");
            button.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            {
                var heading = ResourceCell(label);
                heading.FontWeight = FontWeight.SemiBold;
                heading.FontSize = 15;
                var number = ResourceCell(health.Count);
                number.FontSize = 21;
                number.FontWeight = FontWeight.SemiBold;
                var note = ResourceCell(health.Summary, health.Review ? "ErrorInk" :
                    health.Complete ? "Muted" : "SelectionMark");
                note.FontSize = 13;
                note.TextWrapping = TextWrapping.Wrap;
                return new StackPanel
                {
                    Spacing = 3, IsHitTestVisible = false,
                    Children = { BrowserRow("*,Auto", heading, number), note }
                };
            });
            return button;
        }

        var groups = new Grid { ColumnDefinitions = new("*,*,*"), RowDefinitions = new("Auto,Auto,Auto"),
            ColumnSpacing = 10, RowSpacing = 9 };
        var workloads = Heading("Workloads");
        Grid.SetColumnSpan(workloads, 2);
        groups.Children.Add(workloads);
        var infrastructure = Heading("Cluster");
        Grid.SetColumn(infrastructure, 2);
        groups.Children.Add(infrastructure);
        Button[] summaries =
        [
            Summary("Pods", "pods"), Summary("Deployments", "deployments", "apps"), Summary("Nodes", "nodes"),
            Summary("StatefulSets", "statefulsets", "apps"), Summary("DaemonSets", "daemonsets", "apps"),
            Summary("Namespaces", "namespaces")
        ];
        for (int i = 0; i < summaries.Length; i++)
        {
            Grid.SetRow(summaries[i], i / 3 + 1);
            Grid.SetColumn(summaries[i], i % 3);
            groups.Children.Add(summaries[i]);
        }

        var warnings = OverviewWarnings(sections["events"], token);
        var usage = OverviewMetrics(sections);
        var panels = new Grid { ColumnDefinitions = new("*,*"), RowDefinitions = new("Auto,Auto"),
            ColumnSpacing = 18, RowSpacing = 18, Children = { warnings, usage } };
        void ArrangePanels(double width)
        {
            bool wide = width >= 890;
            Grid.SetColumnSpan(warnings, wide ? 1 : 2);
            Grid.SetColumnSpan(usage, wide ? 1 : 2);
            Grid.SetColumn(usage, wide ? 1 : 0);
            Grid.SetRow(usage, wide ? 0 : 1);
        }
        ArrangePanels(Bounds.Width);
        panels.SizeChanged += (_, e) => ArrangePanels(e.NewSize.Width);
        var scroll = new ScrollViewer { Content = new StackPanel
        {
            Spacing = 18, Margin = new Thickness(0, 0, 14, 6), Children = { groups, panels }
        }};
        Identify(scroll, "Health", "Cluster health");
        return scroll;
    }

    private static Control SectionTitle(string text, Button action)
    {
        var title = Heading(text);
        title.VerticalAlignment = VerticalAlignment.Center;
        action.Classes.Add("flat");
        return BrowserRow("*,Auto", title, action);
    }

    private static Border SectionBody(Control body) =>
        new() { Classes = { "workspaceSection" }, Child = body, ClipToBounds = true, CornerRadius = new CornerRadius(5) };

    private static TextBlock NoResults(string message) => new()
    {
        Text = message, Margin = new Thickness(14, 18), TextWrapping = TextWrapping.Wrap, Classes = { "muted" }
    };

    private Control OverviewWarnings(JsonNode? events, CancellationToken token)
    {
        var rows = new StackPanel();
        var view = Action("View events", () => Browse("", "events"));
        Identify(view, "ViewEvents", "View events");
        foreach (var item in events.Items().Take(30))
        {
            var subject = item["involvedObject"];
            string reason = item.Str("reason");
            string name = subject.Str("name");
            string ns = subject.Str("namespace");
            if (ns.Length > 0) name = ns + "/" + name;
            var label = ResourceCell(reason.Length > 0 ? reason : "Warning", "ErrorInk");
            label.FontWeight = FontWeight.SemiBold;
            var message = new TextBlock { Text = item.Str("message"), TextWrapping = TextWrapping.Wrap };
            var body = new StackPanel { Spacing = 5, IsHitTestVisible = false, Children =
                { BrowserRow("*,*", label, ResourceCell(name, "Muted")), message } };
            var row = Action($"{label.Text} · {name} · {message.Text}", () => InspectWarning(item, token));
            row.Content = body;
            row.HorizontalAlignment = row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            row.Classes.Add("warningRow");
            ToolTip.SetTip(row, $"Open details · {name}");
            rows.Children.Add(row);
        }
        if (rows.Children.Count == 0)
            rows.Children.Add(NoResults(events?["items"] == null ? "Event access unavailable." :
                OverviewHealth.Partial(events) ? "No warnings in the partial results." : "No warnings in the last hour."));
        else if (OverviewHealth.Partial(events) || events.Items().Skip(30).Any())
            rows.Children.Add(NoResults("Showing recent warnings. Open events to see more."));
        return new StackPanel { Spacing = 6, Children =
            { SectionTitle("Warnings in the last hour", view), SectionBody(rows) } };
    }

    private async Task InspectWarning(JsonNode item, CancellationToken token)
    {
        var subject = item["involvedObject"];
        if (subject.Str("uid").Length > 0 && subject.Str("name").Length > 0)
        {
            var api = subject.Str("apiVersion").Split('/');
            string group = api.Length > 1 ? api[0] : "";
            if (catalog.Length == 0)
            {
                var discovery = await client.Call("discover", new(), token);
                token.ThrowIfCancellationRequested();
                catalog = WorkspaceResources.Discover(discovery);
            }
            token.ThrowIfCancellationRequested();
            if (catalog.FirstOrDefault(t => t.Group == group && t.Kind == subject.Str("kind")) is { } kind)
            {
                var target = kind.Request(subject.Str("namespace"));
                target["name"] = subject.Str("name");
                target["uid"] = subject.Str("uid");
                await Inspect(target, token);
                return;
            }
        }
        if (item["metadata"].Str("uid").Length != 0)
            await Inspect(WorkspaceResources.Target(new("", "v1", "events", "Event", true), item), token);
        else await Browse("", "events");
    }

    private Control OverviewMetrics(JsonObject sections)
    {
        var rows = new StackPanel();
        var metrics = Action("Open metrics", () => Navigate(2));
        Identify(metrics, "OpenMetrics", "Open Prometheus metrics");
        var nodes = sections["nodeMetrics"].Items().ToArray();
        var pods = sections["podMetrics"].Items().ToArray();
        var capacity = sections["nodes"].Items().ToLookup(n => n["metadata"].Str("name"),
            n => n["status"]?["allocatable"]);
        var samples = nodes.Select(n => (Name: n["metadata"].Str("name"), Usage: n["usage"],
            Capacity: capacity[n["metadata"].Str("name")].FirstOrDefault()))
            .Concat(pods.SelectMany(p => p["containers"].Items().Select(c =>
                (Name: $"{p["metadata"].Str("namespace")}/{p["metadata"].Str("name")} / {c.Str("name")}",
                 Usage: c["usage"], Capacity: (JsonNode?)null))));
        Grid Row(string name, TextBlock cpu, TextBlock memory)
        {
            cpu.HorizontalAlignment = memory.HorizontalAlignment = HorizontalAlignment.Right;
            var row = BrowserRow("*,86,100", ResourceCell(name), cpu, memory);
            row.Margin = new Thickness(12, 8);
            return row;
        }
        var heading = Row("Node or container", ResourceCell("CPU"), ResourceCell("Memory"));
        foreach (var cell in heading.Children.Cast<TextBlock>()) cell.FontWeight = FontWeight.SemiBold;
        rows.Children.Add(new Border { Classes = { "workspaceTableHead" }, Child = heading });
        int displayed = 0;
        foreach (var (name, usage, limit) in samples.Take(100))
        {
            rows.Children.Add(Row(name.TrimStart('/'), Reading("cpu"), Reading("memory")));
            displayed++;
            TextBlock Reading(string key)
            {
                string raw = usage.Str(key);
                var cell = ResourceCell(OverviewHealth.Quantity(raw));
                if (raw.Length > 0) ToolTip.SetTip(cell, raw +
                    (limit.Str(key) is { Length: > 0 } value ? $" · {value} allocatable" : ""));
                return cell;
            }
        }
        if (displayed == 0) rows.Children.Add(NoResults("Metrics API unavailable or empty."));
        else
        {
            string Coverage(string key, int count) => sections[key]?["items"] == null ? "unavailable" :
                $"{count:N0}{(OverviewHealth.Partial(sections[key]) ? "+" : "")}";
            string note = $"Nodes reporting {Coverage("nodeMetrics", nodes.Length)}   ·   Pods reporting {Coverage("podMetrics", pods.Length)}";
            if (displayed == 100 && samples.Skip(100).Any()) note += "   ·   First 100 rows";
            rows.Children.Add(new TextBlock { Text = note, Classes = { "muted" }, FontSize = 13,
                Margin = new Thickness(12, 8), TextWrapping = TextWrapping.Wrap });
        }
        return new StackPanel { Spacing = 6, Children =
            { SectionTitle("CPU and memory", metrics), SectionBody(rows) } };
    }
}
