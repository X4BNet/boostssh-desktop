using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private static Grid BrowserRow(string columns, params Control[] controls)
    {
        var grid = new Grid { ColumnDefinitions = new(columns), ColumnSpacing = 8 };
        for (int i = 0; i < controls.Length; i++)
        {
            Grid.SetColumn(controls[i], i);
            grid.Children.Add(controls[i]);
        }
        return grid;
    }

    // Sort IDs 0..3 are the original saved-view order. Column order is independent.
    private sealed class BrowserColumns
    {
        internal static readonly string[] Names = ["Name", "Namespace", "Age", "Status", "Restarts", "CPU", "Memory", "Ready", "Node", "Labels"];
        internal static readonly int[] Order = [0, 1, 3, 7, 4, 2, 5, 6, 8, 9];
        private static readonly string[] Widths = ["5*", "3*", "65", "3*", "80", "70", "95", "64", "3*", "4*"];
        internal readonly HashSet<int> Visible = [0, 1, 2, 3];
        internal IEnumerable<int> Shown => Order.Where(Visible.Contains);
        internal bool ShowUsage => Visible.Contains(5) || Visible.Contains(6);
        private readonly Dictionary<(string, string), (double? Cpu, double? Memory)> metrics = [];
        internal double MinWidth => 200 + Shown.Skip(1).Sum(index => index switch
        {
            1 or 3 or 8 or 9 => 128, 2 or 7 or 5 => 80, _ => 108
        });

        private static (string, string) Key(JsonNode item) =>
            (item["metadata"].Str("namespace"), item["metadata"].Str("name"));

        internal async Task LoadUsage(WorkspaceClient client, string ns, ResourceType type, CancellationToken token)
        {
            metrics.Clear();
            if (!ShowUsage || type.Group != "" || type.Resource is not ("pods" or "nodes")) return;
            var field = type.Resource == "pods" ? "podMetrics" : "nodeMetrics";
            try
            {
                var reply = await client.Call("overview", new() { ["resource"] = field, ["namespace"] = ns }, token);
                token.ThrowIfCancellationRequested();
                foreach (var sample in (reply?[field]).Items())
                    metrics[Key(sample)] = (ResourceFacts.Usage(sample, "cpu"), ResourceFacts.Usage(sample, "memory"));
            }
            catch (InvalidDataException) { /* Metrics RBAC is independent of resource access. */ }
        }

        internal double? Usage(JsonNode item, int index)
        {
            var sample = metrics.GetValueOrDefault(Key(item));
            return index == 5 ? sample.Cpu : sample.Memory;
        }

        internal Grid Row(Func<int, Control> cell)
        {
            var grid = BrowserRow(string.Join(",", Shown.Select(i => Widths[i])), Shown.Select(cell).ToArray());
            grid.Margin = new Thickness(14, 0, 24, 0);
            grid.ColumnSpacing = 12;
            return grid;
        }
    }

    private static TextBlock ResourceCell(string value, string color = "Ink")
    {
        var label = new TextBlock
        {
            Text = value, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(color)
        };
        ToolTip.SetTip(label, value);
        return label;
    }

    private static Control ResourceLine(JsonNode item, BrowserColumns columns)
    {
        var meta = item["metadata"];
        var status = item["status"] as JsonObject;
        var name = ResourceCell(meta.Str("name"));
        name.FontWeight = FontWeight.SemiBold;
        var ns = ResourceCell(meta.Str("namespace") is { Length: > 0 } scopeName ? scopeName : "Cluster-wide");
        bool review = WorkspaceResources.NeedsAttention(item);
        string phase = status.Str("phase");
        if (phase.Length == 0)
        {
            if (int.TryParse(item["spec"].Str("replicas"), out int target))
            {
                int.TryParse(status.Str("readyReplicas"), out int ready);
                phase = $"{ready}/{target} ready";
            }
            else if (status?["conditions"].Items().Any(c => c.Str("type") == "Ready" && c.Str("status") == "True") == true)
                phase = "Ready";
        }
        string state = review ? phase.Length == 0 ? "Review" : $"Review · {phase}" : phase.Length == 0 ? "—" : phase;
        var health = ResourceCell(state, review ? "ErrorInk" :
            phase is "Running" or "Ready" or "Succeeded" ? "SuccessInk" : "Ink");
        if (review) health.FontWeight = FontWeight.SemiBold;
        var age = ResourceCell("—", "Muted");
        if (DateTimeOffset.TryParse(meta.Str("creationTimestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var created))
        {
            var elapsed = DateTimeOffset.UtcNow - created;
            age.Text = elapsed.TotalDays >= 1 ? $"{(int)elapsed.TotalDays}d" :
                elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours}h" :
                elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes}m" : "<1m";
            ToolTip.SetTip(age, created.ToLocalTime().ToString("g"));
        }
        return new Border
        {
            Child = columns.Row(index => index switch
            {
                0 => name, 1 => ns, 2 => age, 3 => health,
                4 => ResourceCell(ResourceFacts.Restarts(item)?.ToString("N0") ?? "—"),
                5 => ResourceCell(columns.Usage(item, 5) is double cpu ? $"{cpu * 1000:0.#}m" : "—"),
                6 => ResourceCell(columns.Usage(item, 6) is double bytes ? $"{bytes / 1048576d:N1} MiB" : "—"),
                7 => ResourceCell(ResourceFacts.Ready(item)),
                8 => ResourceCell(item["spec"].Str("nodeName") is { Length: > 0 } node ? node : "—"),
                _ => ResourceCell(meta?["labels"] is JsonObject labels && labels.Count > 0 ?
                    string.Join(", ", labels.Select(p => p.Key + "=" + p.Value)) : "—")
            }),
            MinHeight = 42,
            BorderThickness = new Thickness(0, 0, 0, 1),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Rule")
        };
    }

    private static Border ResourceTable(Control header, Control list, Control empty)
    {
        var title = new Border
        {
            Child = header, MinHeight = 36, BorderThickness = new Thickness(0, 0, 0, 1),
            [!Border.BackgroundProperty] = new DynamicResourceExtension("Surface"),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Rule")
        };
        DockPanel.SetDock(title, Dock.Top);
        return new Border
        {
            CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), ClipToBounds = true,
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Rule"),
            Child = new DockPanel { Children = { title, new Grid { Children = { list, empty } } } }
        };
    }
}
