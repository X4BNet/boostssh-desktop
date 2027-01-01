using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class WorkspaceTests
{
    private static void RenderBrowser()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void BrowserAction(Window window, string id)
    {
        var button = Find<Button>(window, id);
        Assert.True(button.IsEffectivelyVisible && button.IsEnabled, $"Workspace.{id} was unavailable");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        RenderBrowser();
    }

    private static KubeWorkspaceWindow Browser(Cluster api) =>
        new(new(api, Guid.NewGuid()), new(api.Profile, "Testing", "qa", "alpha", "Auto"), "https://example.invalid", "Direct");

    private static void OpenResources(Window window)
    {
        window.Show();
        RenderBrowser();
        Click(window, "Resources");
        RenderBrowser();
    }

    [AvaloniaTheory]
    [InlineData(780, 530, false)]
    [InlineData(1160, 760, true)]
    public void BrowserActionsFitWithAndWithoutServerSelectors(int width, int height, bool dark)
    {
        var window = Browser(new Cluster());
        try
        {
            window.Width = width;
            window.Height = height;
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            OpenResources(window);
            Assert.Equal(width, window.Bounds.Width);
            Assert.Equal(height, window.Bounds.Height);
            void OnScreen(string id)
            {
                var control = Find<Control>(window, id);
                var start = control.TranslatePoint(new Point(), window)!.Value;
                Assert.True(control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0 &&
                    start.X >= 0 && start.Y >= 0 && start.X + control.Bounds.Width <= width + 1 &&
                    start.Y + control.Bounds.Height <= height + 1, $"{id} at {start} with {control.Bounds.Size} in {window.Bounds.Size}");
            }
            var panel = Find<Grid>(window, "SelectorPanel");
            foreach (bool expanded in new[] { false, true })
            {
                if (expanded) BrowserAction(window, "Selectors");
                Assert.Equal(expanded, panel.IsEffectivelyVisible);
                foreach (var id in new[] { "Kind", "Pin", "Filter", "Selectors", "Watch", "Details", "SortName",
                                            "SortNamespace", "SortHealth", "SortNewest", "List", "State" })
                    OnScreen(id);
                if (expanded)
                    foreach (var id in new[] { "Labels", "Fields", "Load", "ResetSelectors" }) OnScreen(id);
                Assert.True(Find<ListBox>(window, "List").Bounds.Height >= 44);
            }
            BrowserAction(window, "Selectors");
            Assert.False(panel.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void SortingFilteringAndEnterKeepTheOriginalPodIdentityWithoutReloading()
    {
        var api = new Cluster();
        var window = Browser(api);
        try
        {
            OpenResources(window);
            Find<ComboBox>(window, "Scope").SelectedIndex = 0;
            RenderBrowser();
            api.Reply = m => m.Operation == "list" ? new("result", JsonNode.Parse("""
                {"items":[
                    {"metadata":{"name":"gateway","namespace":"alpha","uid":"id","labels":{"app":"edge"},"creationTimestamp":"2025-02-03T15:00:00Z"},"status":{"phase":"Running"}},
                    {"metadata":{"name":"worker","namespace":"beta","uid":"id3","creationTimestamp":"2025-03-03T15:00:00Z"},"status":{"phase":"Failed"}},
                    {"metadata":{"name":"cache","namespace":"zeta","uid":"id2","creationTimestamp":"2025-01-03T15:00:00Z"},"status":{"phase":"Running"}}
                ]}
                """)) : new("result", new JsonObject());
            BrowserAction(window, "Selectors");
            BrowserAction(window, "Load");
            BrowserAction(window, "Selectors");
            api.Reply = null;
            var list = Find<ListBox>(window, "List");
            var details = Find<Button>(window, "Details");
            Assert.False(details.IsEnabled);
            string[] Names() => list.Items.OfType<JsonNode>().Select(row => row["metadata"].Str("name")).ToArray();
            Assert.Equal(["cache", "gateway", "worker"], Names());
            list.SelectedIndex = 1;
            Assert.True(details.IsEnabled);
            int calls = api.Calls.Count;

            void Sort(string by, params string[] expected)
            {
                BrowserAction(window, "Sort" + by);
                Assert.Equal(expected, Names());
                Assert.Equal("id", ((JsonNode)list.SelectedItem!)["metadata"].Str("uid"));
            }
            Sort("Namespace", "gateway", "worker", "cache");
            Sort("Newest", "worker", "gateway", "cache");
            Sort("Newest", "cache", "gateway", "worker");
            Sort("Health", "worker", "cache", "gateway");
            Sort("Name", "cache", "gateway", "worker");
            Sort("Name", "worker", "gateway", "cache");
            foreach (var term in new[] { "EDGE", "Alpha", "gAtE" })
            {
                Find<TextBox>(window, "Filter").Text = term;
                RenderBrowser();
                Assert.Equal("gateway", Assert.Single(Names()));
                Assert.True(details.IsEnabled);
            }
            Find<TextBox>(window, "Filter").Text = "missing";
            RenderBrowser();
            Assert.True(Find<TextBlock>(window, "Empty").IsEffectivelyVisible);
            Assert.False(details.IsEnabled);
            BrowserAction(window, "ClearFilter");
            Assert.False(Find<TextBlock>(window, "Empty").IsEffectivelyVisible);
            Assert.Equal(3, list.ItemCount);
            Assert.Equal(calls, api.Calls.Count);
            list.SelectedIndex = 1;
            RenderBrowser();
            Assert.True(list.ContainerFromIndex(1)!.Focus());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            RenderBrowser();
            var selected = Assert.Single(api.Calls, c => c.Operation == "get");
            Assert.Equal("id", selected.Args.Str("uid"));
            Assert.Equal("alpha", selected.Args.Str("namespace"));
            Assert.Contains("gateway", Find<TextBox>(Assert.Single(window.OwnedWindows), "Object").Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void RowsDescribeScopeReadinessAndAgeWithoutDependingOnColour()
    {
        var api = new Cluster();
        var window = Browser(api);
        try
        {
            OpenResources(window);
            var now = DateTimeOffset.UtcNow;
            JsonObject Resource(string name, TimeSpan age, JsonObject status, int? replicas = null) => new()
            {
                ["metadata"] = new JsonObject { ["name"] = name, ["uid"] = name,
                    ["creationTimestamp"] = (now - age).ToString("O") },
                ["spec"] = replicas.HasValue ? new JsonObject { ["replicas"] = replicas.Value } : null,
                ["status"] = status
            };
            var resources = new JsonArray
            {
                Resource("app", TimeSpan.FromHours(73), new() { ["readyReplicas"] = 1 }, 2),
                Resource("db", TimeSpan.FromMinutes(125), new() { ["readyReplicas"] = 2 }, 2),
                Resource("node", TimeSpan.FromMinutes(7), new()
                    { ["conditions"] = new JsonArray(new JsonObject { ["type"] = "Ready", ["status"] = "True" }) }),
                Resource("unknown", TimeSpan.Zero, new() { ["conditions"] =
                    new JsonArray(new JsonObject { ["type"] = "Ready", ["status"] = "False" }) })
            };
            api.Reply = _ => new("result", new JsonObject { ["items"] = resources.DeepClone() });
            BrowserAction(window, "Selectors");
            BrowserAction(window, "Load");
            BrowserAction(window, "Selectors");
            api.Reply = null;
            var list = Find<ListBox>(window, "List");
            void Row(int index, string name, string state, string age)
            {
                var cells = list.ContainerFromIndex(index)!.GetVisualDescendants().OfType<TextBlock>()
                    .Select(cell => cell.Text).ToArray();
                Assert.Contains(name, cells);
                Assert.Contains("Cluster-wide", cells);
                Assert.Contains(state, cells);
                Assert.Contains(age, cells);
            }
            Row(0, "app", "Review · 1/2 ready", "3d");
            Row(1, "db", "2/2 ready", "2h");
            Row(2, "node", "Ready", "7m");
            Row(3, "unknown", "Review", "<1m");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void OptionalColumnsLoadUsageOnlyWhenRequestedAndKeepMissingSamplesLast()
    {
        var api = new Cluster();
        var window = Browser(api);
        try
        {
            OpenResources(window);
            var list = Find<ListBox>(window, "List");
            BrowserAction(window, "Columns");
            foreach (var field in new[] { "Ready", "Restarts", "Node", "Labels" })
                Find<CheckBox>(window, "Show" + field).IsChecked = true;
            Assert.DoesNotContain(api.Calls, c => c.Args.Str("resource") == "podMetrics");
            api.Reply = m => new("result", JsonNode.Parse("""
                {"podMetrics":{"items":[{"metadata":{"name":"gateway","namespace":"alpha"},
                  "containers":[{"usage":{"cpu":"53m","memory":"8Mi"}}]}]}}
                """));
            Find<CheckBox>(window, "ShowCpu").IsChecked = true;
            Find<CheckBox>(window, "ShowMemory").IsChecked = true;
            RenderBrowser();
            api.Reply = null;
            Assert.Single(api.Calls, c => c.Args.Str("resource") == "podMetrics" && c.Args.Str("namespace") == "alpha");
            var cells = list.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains("53m", cells);
            Assert.Contains(cells, text => text?.EndsWith(" MiB") == true);
            foreach (var name in new[] { "Ready", "Node", "Labels", "Restarts", "Memory", "Cpu", "Cpu" })
            {
                BrowserAction(window, "Sort" + name);
                if (name is "Memory" or "Cpu")
                    Assert.Equal("gateway", ((JsonNode)list.Items[0]!)["metadata"].Str("name"));
            }
            Click(window, "Save view");
            var view = Assert.Single(api.Preferences["views"].Items());
            Assert.Equal("5", view.Str("sort"));
            Assert.Contains("Memory", view["columns"].Items().Select(n => n.ToString()));
            Find<CheckBox>(window, "ShowCpu").IsChecked = false;
            RenderBrowser();
            Assert.Contains("↑", Find<Button>(window, "SortName").Content?.ToString());
            Click(window, "History");
            Click(window, "alpha · pods");
            RenderBrowser();
            Assert.True(Find<CheckBox>(window, "ShowCpu").IsChecked);
            Assert.Contains("↓", Find<Button>(window, "SortCpu").Content?.ToString());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AdvancedSelectorsFollowTheWatchAndRoundTripAnOrderedView()
    {
        var api = new Cluster();
        var window = Browser(api);
        try
        {
            OpenResources(window);
            BrowserAction(window, "Selectors");
            Find<TextBox>(window, "Labels").Text = "app=web";
            Find<TextBox>(window, "Fields").Text = "status.phase=Running";
            Find<TextBox>(window, "Filter").Text = "gate";
            RenderBrowser();
            Assert.Equal(2, api.Calls.Count(m => m.Operation == "list"));
            BrowserAction(window, "Load");

            void CheckSelectors(string op)
            {
                var args = api.Calls.Last(m => m.Operation == op).Args;
                Assert.Equal("app=web", args.Str("selector"));
                Assert.Equal("status.phase=Running", args.Str("fieldSelector"));
                Assert.Equal("alpha", args.Str("namespace"));
                Assert.False(args.ContainsKey("filter"));
            }
            CheckSelectors("list");
            var watch = Find<CheckBox>(window, "Watch");
            api.Frames.Enqueue(new("open"));
            api.Frames.Enqueue(new("result"));
            watch.IsChecked = true;
            RenderBrowser();
            CheckSelectors("watch");
            watch.IsChecked = false;
            RenderBrowser();

            BrowserAction(window, "SortNewest");
            BrowserAction(window, "SortNewest");
            Click(window, "Save view");
            var view = Assert.Single(api.Preferences["views"].Items());
            Assert.Equal("2", view.Str("sort"));
            Assert.True(view["reverse"]!.GetValue<bool>());
            Click(window, "History");
            Click(window, "alpha · pods · app=web · status.phase=Running · gate");
            RenderBrowser();
            Assert.True(Find<Grid>(window, "SelectorPanel").IsEffectivelyVisible);
            Assert.Equal("gate", Find<TextBox>(window, "Filter").Text);
            Assert.Equal("app=web", Find<TextBox>(window, "Labels").Text);
            Assert.Equal("status.phase=Running", Find<TextBox>(window, "Fields").Text);
            CheckSelectors("list");
            Click(window, "Save view");
            Assert.Single(api.Preferences["views"].Items());

            var kind = Find<ComboBox>(window, "Kind");
            kind.SelectedItem = kind.Items.OfType<ResourceType>().Single(t => t.Resource == "deployments");
            RenderBrowser();
            CheckSelectors("list");
            Assert.Equal("deployments", api.Calls.Last(m => m.Operation == "list").Args.Str("resource"));
            BrowserAction(window, "ResetSelectors");
            var reset = api.Calls.Last(m => m.Operation == "list").Args;
            Assert.Equal("", reset.Str("selector"));
            Assert.Equal("", reset.Str("fieldSelector"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Ready", "small", "large")]
    [InlineData("Restarts", "large", "small")]
    public void ResourceCountsSortNumericallyWithMissingValuesLast(string column, string first, string second)
    {
        var api = new Cluster();
        var window = Browser(api);
        try
        {
            OpenResources(window);
            api.Reply = _ => new("result", JsonNode.Parse("""
                {"items":[
                  {"metadata":{"name":"large","uid":"a"},"spec":{"replicas":10},
                   "status":{"readyReplicas":10,"containerStatuses":[{"restartCount":10}]}},
                  {"metadata":{"name":"small","uid":"b"},"spec":{"replicas":10},
                   "status":{"readyReplicas":2,"containerStatuses":[{"restartCount":0}]}},
                  {"metadata":{"name":"unknown","uid":"c"},"status":"custom"}
                ]}
                """));
            BrowserAction(window, "Selectors");
            BrowserAction(window, "Load");
            BrowserAction(window, "Columns");
            Find<CheckBox>(window, "Show" + column).IsChecked = true;
            RenderBrowser();
            var list = Find<ListBox>(window, "List");
            string[] Names() => list.Items.Cast<JsonNode>().Select(row => row["metadata"].Str("name")).ToArray();
            BrowserAction(window, "Sort" + column);
            Assert.Equal([first, second, "unknown"], Names());
            BrowserAction(window, "Sort" + column);
            Assert.Equal([second, first, "unknown"], Names());
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void MetadataSearchReportsOnlyUnfinishedKindsAtThePageLimit(bool more)
    {
        var api = new Cluster();
        var window = Browser(api);
        try
        {
            OpenResources(window);
            Find<TextBox>(window, "Filter").Text = "xyz";
            int pages = 0;
            api.Reply = m => m.Operation == "findResources" && m.Args.Str("resource") == "pods" && (++pages < 20 || more)
                ? new("result", new JsonObject { ["continue"] = "page-" + pages })
                : new("result", new JsonObject());
            Click(window, "Find across kinds…");
            var results = Assert.Single(window.OwnedWindows);
            var summary = results.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text?.Contains("kinds checked") == true);
            Assert.Equal(20, pages);
            Assert.Equal(more, summary.Text!.Contains("partial", StringComparison.OrdinalIgnoreCase));
            results.Close();
        }
        finally { window.Close(); }
    }
}
