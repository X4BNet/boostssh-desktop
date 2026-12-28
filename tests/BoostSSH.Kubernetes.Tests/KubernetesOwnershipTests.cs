using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class KubernetesOwnershipTests
{
    private static JsonObject Owner(string name, string kind = "Deployment", string api = "apps/v1") =>
        new() { ["apiVersion"] = api, ["kind"] = kind, ["name"] = name, ["uid"] = name };

    private static JsonObject Pod(string name, string ns = "alpha") => new()
    {
        ["group"] = "", ["version"] = "v1", ["resource"] = "pods",
        ["namespace"] = ns, ["name"] = name, ["uid"] = name
    };

    private static JsonObject Links(JsonArray? owners = null, JsonArray? dependents = null) =>
        new() { ["owners"] = owners, ["items"] = dependents };

    private static WorkspaceFrame Error => new("error", Error: "private fixture details");
    private static WorkspaceFrame Ok(JsonObject value) => new("result", value);

    private sealed class Fixture : IKubeProfiles, IDisposable
    {
        internal readonly List<WorkspaceMessage> Calls = [];
        internal readonly KubeWorkspaceWindow Main;
        internal Window Dialog = null!;
        internal Func<string, WorkspaceFrame>? Review;
        internal Func<string, CancellationToken, Task<WorkspaceFrame>>? Scan;
        internal bool DenyRediscovery;

        private readonly Func<string, JsonObject> links;

        internal Fixture(Func<string, JsonObject> links)
        {
            this.links = links;
            Main = new(new(this, Guid.NewGuid()), new(Guid.NewGuid(), "Fixture", "ctx", "alpha", "Auto"),
                "https://example.invalid", "Direct");
        }

        internal TreeViewItem Open()
        {
            Main.Show();
            Pump();
            Click(Main, "Resources");
            Main.GetVisualDescendants().OfType<ListBox>()
                .Single(c => AutomationProperties.GetAutomationId(c) == "Workspace.List").SelectedIndex = 0;
            Click(Main, "Details");
            Click(Assert.Single(Main.OwnedWindows), "Related resources");
            Dialog = Main.OwnedWindows.Single(w => w.Title!.StartsWith("Related", StringComparison.Ordinal));
            var tree = Dialog.GetVisualDescendants().OfType<TreeView>().Single();
            Assert.Equal("Workspace.Ownership", AutomationProperties.GetAutomationId(tree));
            var root = Assert.IsType<TreeViewItem>(Assert.Single(tree.Items));
            Assert.True(root.IsExpanded);
            return root;
        }

        public Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage message, CancellationToken token)
        {
            Calls.Add(message);
            var id = message.Args.Str("uid");
            if (message.Operation == "relations" && Scan != null) return Scan(id, token);
            var result = message.Operation switch
            {
                "discover" when DenyRediscovery && Calls.Count(m => m.Operation == "discover") > 1 => Error,
                "discover" => Ok(JsonNode.Parse("""
                    {"resources":[{"resource":"pods","kind":"Pod","version":"v1","namespaced":true,"verbs":["list","get"]},
                      {"group":"apps","resource":"deployments","kind":"Deployment","version":"v1","namespaced":true,"verbs":["list","get"]},
                      {"resource":"nodes/status","kind":"Node","version":"v1","verbs":["get"]},
                      {"resource":"events","kind":"Event","version":"v1","verbs":["create"]},
                      {"resource":"nodes","kind":"Node","version":"v1","namespaced":false,"verbs":["get"]}]}
                    """)!.AsObject()),
                "list" => Ok(new() { ["items"] = new JsonArray(new JsonObject { ["metadata"] = Pod("root") }) }),
                "get" => Ok(new() { ["metadata"] = new JsonObject { ["uid"] = id, ["resourceVersion"] = "1",
                    ["ownerReferences"] = new JsonArray(Owner("cached")) } }),
                "relations" => Ok(links(id)),
                "access" => Review?.Invoke(id) ?? Ok(new() { ["status"] = new JsonObject { ["allowed"] = true } }),
                _ => Ok(new())
            };
            return Task.FromResult(result);
        }

        internal string[] Scans => Calls.Where(m => m.Operation == "relations").Select(m => m.Args.Str("uid")).ToArray();

        public void Dispose() => Main.Close();
        public void Close() { }
        public KubeProfileView[] List() => [];
        public KubeProfileView Import(byte[] bytes) => throw new NotSupportedException();
        public KubeProfileView[] Save(KubeEdit edit) => throw new NotSupportedException();
        public KubeProfileView[] Remove(Guid id) => throw new NotSupportedException();
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token) =>
            throw new NotSupportedException();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window dialog, string label)
    {
        dialog.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, label))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static TreeViewItem Expand(TreeViewItem parent, string id)
    {
        var branch = parent.Items.OfType<TreeViewItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == "Workspace.Relation." + id);
        branch.IsExpanded = true;
        Pump();
        return branch;
    }

    private static string Notes(TreeViewItem parent) => string.Join("\n", parent.Items.OfType<TreeViewItem>()
        .Select(item => item.Header).OfType<TextBlock>().Select(t => t.Text));

    [AvaloniaFact]
    public void ScansOnlyExpandedBranchesAndOpensDetailsByUid()
    {
        using var api = new Fixture(id => id switch
        {
            "root" => Links([Owner("controller")], [Pod("worker"), Pod("worker")]),
            "controller" => Links([Owner("node", "Node", "v1")], [Pod("root")]),
            "node" => Links(null, [Pod("sibling", "beta")]),
            "worker" => Links([Owner("root", "Pod", "v1")], [Pod("leaf")]),
            "leaf" => Links(null, [Pod("worker"), Pod("leaf")]),
            _ => Links()
        });
        var root = api.Open();
        Assert.Equal(2, root.ItemCount);
        Assert.Equal(["root"], api.Scans);
        var owner = Expand(root, "controller");
        Assert.Single(owner.Items);
        Assert.Equal("Owner · deployments · alpha / controller", Assert.IsType<Button>(owner.Header).Content);
        var node = Expand(owner, "node");
        Assert.Equal("", api.Calls.Last(m => m.Operation == "relations").Args.Str("namespace"));
        Assert.Equal("nodes", api.Calls.Last(m => m.Operation == "relations").Args.Str("resource"));
        Assert.Contains("No visible", Notes(Expand(node, "sibling")));
        Assert.Equal("beta", api.Calls.Last(m => m.Operation == "relations").Args.Str("namespace"));
        var child = Expand(root, "worker");
        Assert.Single(child.Items);
        var leaf = Expand(child, "leaf");
        Assert.Equal(2, leaf.ItemCount);
        Assert.Contains("Already shown above", Notes(leaf));
        Assert.All(leaf.Items.OfType<TreeViewItem>(), item => Assert.False(item.IsEnabled));
        child.IsExpanded = false;
        Expand(root, "worker");
        Assert.Equal(["root", "controller", "node", "sibling", "worker", "leaf"], api.Scans);
        Assert.Single(api.Calls, m => m.Operation == "get");
        Click(api.Dialog, "pods · alpha / worker");
        Assert.Equal("worker", api.Calls.Last(m => m.Operation == "get").Args.Str("uid"));
        Assert.All(api.Calls.Where(m => m.Operation == "access"), m => Assert.Equal("get", m.Args.Str("action")));
        api.Dialog.Close();
        var detail = api.Main.OwnedWindows.Single(w => w.Title == "pods · alpha / worker");
        Click(detail, "Events");
        Assert.Equal("involvedObject.uid=worker", api.Calls.Last(m => m.Operation == "list").Args.Str("fieldSelector"));
    }

    [AvaloniaFact]
    public void DeniedReadsAndPartialDiscoveryKeepAccessibleBranchesAndHideErrors()
    {
        using var api = new Fixture(id => id == "root" ? new JsonObject
        {
            ["owners"] = new JsonArray(Owner("removed", "Unknown"), Owner("controller"), new JsonObject()),
            ["items"] = new JsonArray(Pod("denied"), Pod("visible"), Pod("outsider", "beta"), Pod("")),
            ["warnings"] = new JsonArray("private fixture details")
        } : Links())
        {
            DenyRediscovery = true,
            Review = id => id switch
            {
                "controller" => Ok(new() { ["status"] = new JsonObject { ["denied"] = true } }),
                "denied" => Ok(new() { ["status"] = new JsonObject { ["allowed"] = false } }),
                _ => Error
            }
        };
        var root = api.Open();
        Assert.Contains("Permissions", Notes(root));
        Assert.Contains("API unavailable", Notes(root));
        Assert.DoesNotContain("private", Notes(root));
        Assert.Equal(3, root.Items.OfType<TreeViewItem>().Count(b => b.Header is Button));
        foreach (var id in new[] { "controller", "denied" })
        {
            var blocked = Expand(root, id);
            Assert.Contains("Read access denied", Notes(blocked));
            Assert.False(Assert.IsType<Button>(blocked.Header).IsEnabled);
        }
        Assert.Contains("No visible", Notes(Expand(root, "visible")));
        Assert.Equal(["root", "visible"], api.Scans);
        Assert.Single(api.Calls, m => m.Operation == "get");
    }

    [AvaloniaFact]
    public void SelectingAnUnexpandedNameChecksItsCurrentReadAccess()
    {
        using var api = new Fixture(_ => Links(null, [Pod("restricted"), Pod("visible")]))
        {
            Review = id => id == "restricted"
                ? Ok(new() { ["status"] = new JsonObject { ["allowed"] = false } })
                : new WorkspaceFrame("result")
        };
        api.Open();
        Click(api.Dialog, "pods · alpha / restricted");
        var alert = Assert.Single(api.Dialog.OwnedWindows);
        Assert.Contains(alert.GetVisualDescendants().OfType<TextBox>(), t => t.Text?.Contains("Read access denied") == true);
        Click(alert, "Close");
        Assert.Single(api.Calls, m => m.Operation == "get");
        Click(api.Dialog, "pods · alpha / visible");
        Assert.Equal("visible", api.Calls.Last(m => m.Operation == "get").Args.Str("uid"));
        Assert.Equal(["root"], api.Scans);
    }

    [AvaloniaFact]
    public void AsynchronousMetadataUpdatesTheBranchWithoutReopeningIt()
    {
        var reply = new TaskCompletionSource<WorkspaceFrame>();
        using var api = new Fixture(_ => Links())
        {
            Scan = (id, _) => id == "root" ? Task.FromResult(Ok(Links(null, [Pod("child")]))) : reply.Task
        };
        var child = Expand(api.Open(), "child");
        Assert.Contains("Loading", Notes(child));
        reply.SetResult(Ok(Links(null, [Pod("grandchild")])));
        Pump();
        Assert.True(child.IsExpanded);
        Assert.Equal("pods · alpha / grandchild",
            Assert.IsType<Button>(Assert.IsType<TreeViewItem>(Assert.Single(child.Items)).Header).Content);
    }

    [AvaloniaFact]
    public void FailedScanRetainsKnownOwnersAndExplainsUnavailableDescendants()
    {
        using var api = new Fixture(_ => Links()) { Scan = (_, _) => Task.FromResult(Error) };
        var root = api.Open();
        Assert.Contains("Permissions", Notes(root));
        var owner = Expand(root, "cached");
        Assert.Contains("Permissions", Notes(owner));
        Assert.DoesNotContain("private", Notes(owner));
        Assert.Equal(["root", "cached"], api.Scans);
    }

    [AvaloniaFact]
    public void StopsExpansionAtDepthAndPerDialogScanLimits()
    {
        using var api = new Fixture(id => id == "root"
            ? Links(null, new JsonArray(Enumerable.Range(0, 40).Select(i => Pod($"{i}")).ToArray()))
            : Links(null, [Pod(id + "a")]));
        var root = api.Open();
        var next = root;
        for (int level = 0; level < 7; level++) next = Expand(next, "0" + new string('a', level));
        Assert.Contains("Tree limit", Notes(next));
        for (var i = 1; i <= 26; i++) next = Expand(root, i.ToString());
        Assert.Equal(32, api.Scans.Length);
        Assert.Contains("Tree limit", Notes(next));
    }

    [AvaloniaFact]
    public void TruncatesLargeListsAndBoundsFurtherLoading()
    {
        using var api = new Fixture(_ => Links(null, new JsonArray(Enumerable.Range(0, 500).Select(i => Pod($"{i}")).ToArray())));
        var root = api.Open();
        Assert.Equal(241, root.ItemCount);
        Assert.Contains("Tree limit", Notes(root));
        Assert.Contains("Tree limit", Notes(Expand(root, "1")));
        Assert.Equal(["root"], api.Scans);
    }

    [AvaloniaFact]
    public async Task ClosingDialogCancelsCurrentAndQueuedBranches()
    {
        var waiting = new TaskCompletionSource<WorkspaceFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = new Fixture(_ => Links())
        {
            Scan = (id, token) =>
            {
                if (id == "root") return Task.FromResult(Ok(Links(null, [Pod("one"), Pod("two")])));
                token.Register(() => cancelled.TrySetResult());
                return waiting.Task.WaitAsync(token);
            }
        };
        var root = api.Open();
        Expand(root, "one");
        Expand(root, "two");
        Assert.Equal(["root", "one"], api.Scans);
        api.Dialog.Close();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Pump();
        Assert.Equal(["root", "one"], api.Scans);
        Assert.True(api.Main.IsVisible);
    }
}
