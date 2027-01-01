using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class WorkspaceTests
{
    private sealed class Cluster : IKubeProfiles
    {
        internal readonly List<WorkspaceMessage> Calls = [];
        internal JsonObject Preferences = new();
        internal KubeProfiles? Local;
        internal Guid Profile = Guid.NewGuid();
        internal Func<WorkspaceMessage, WorkspaceFrame>? Reply;
        internal readonly Queue<WorkspaceFrame> Frames = [];
        public KubeProfileView[] List() => [];
        public KubeProfileView Import(byte[] bytes) => throw new NotSupportedException();
        public KubeProfileView[] Save(KubeEdit edit) => throw new NotSupportedException();
        public KubeProfileView[] Remove(Guid id) => throw new NotSupportedException();
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token) =>
            throw new NotSupportedException();
        public void Close() { }

        public Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage message, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(message with { Args = message.Args.Copy() });
            if (Reply != null) return Task.FromResult(Reply(message));
            if (message.Operation is "watch" or "next") return Task.FromResult(Frames.Dequeue());
            if (message.Operation == "preferences")
            {
                if (Local != null)
                    return Task.FromResult(new WorkspaceFrame("result", Local.WorkspaceSettings(Profile, "qa", "api", message.Args)));
                if (message.Args["save"] is JsonObject prefs) Preferences = prefs.Copy();
                return Task.FromResult(new WorkspaceFrame("result", Preferences.Copy()));
            }
            var json = message.Operation switch
            {
                "overview" => """{"pods":{"items":[]},"nodes":{"items":[]},"namespaces":{"items":[{"metadata":{"name":"qa"}}]},"events":{"items":[{"reason":"Warning","message":"offline"}]},"podMetrics":{"items":[{"containers":[{"name":"web","usage":{"cpu":"2m"}}]}]}}""",
                "discover" => """{"resources":[{"group":"","resource":"pods","version":"v1","kind":"Pod","namespaced":true,"verbs":["list"]},{"group":"apps","resource":"deployments","version":"v1","kind":"Deployment","namespaced":true,"verbs":["list"]}]}""",
                "list" when message.Args.Str("continue") == "" => """{"metadata":{"continue":"next"},"items":[{"kind":"Pod","metadata":{"name":"gateway","namespace":"alpha","uid":"id","resourceVersion":"1"}}]}""",
                "list" => """{"metadata":{"resourceVersion":"22"},"items":[{"kind":"Pod","metadata":{"name":"cache","namespace":"alpha","uid":"id2","resourceVersion":"22"}}]}""",
                "get" => """{"kind":"Pod","apiVersion":"v1","metadata":{"name":"gateway","namespace":"alpha","uid":"id","resourceVersion":"3","ownerReferences":[{"apiVersion":"apps/v1","kind":"Deployment","name":"proxy","uid":"d1"},{"kind":"Invisible"}]},"spec":{"containers":[{"name":"gateway"}]}}""",
                "relations" => """{"items":[{"resource":"pods","name":"child","namespace":"alpha","uid":"p2"}],"warnings":["restricted"]}""",
                "findResources" when message.Args.Str("resource") == "deployments" =>
                    """{"items":[{"name":"gateway-controller","namespace":"alpha","uid":"d1"}]}""",
                "access" => """{"status":{"allowed":true}}""",
                "prometheus" when message.Args.Count == 0 => """{"items":[{"metadata":{"name":"prom","namespace":"metrics"},"spec":{"ports":[{"port":9090}]}}]}""",
                "prometheus" => """{"data":{"result":[{"metric":{"name":"a"},"values":[[1,"1"],[2,"4"],[3,"3"]]}]}}""",
                _ => "{}"
            };
            return Task.FromResult(new WorkspaceFrame("result", JsonNode.Parse(json)));
        }
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == "Workspace." + name);
    private static void Click(Window window, string caption)
    {
        var b = window.GetVisualDescendants().OfType<Button>().First(c => c.Content?.ToString() == caption);
        b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void UserCanNavigatePagedResourcesInspectPermissionsAndBookmark()
    {
        var api = new Cluster();
        var window = new KubeWorkspaceWindow(new(api, Guid.NewGuid()),
            new(Guid.NewGuid(), "Testing", "qa", "alpha", "Auto"), "https://example.invalid", "Direct");
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(api.Calls, m => m.Operation == "overview");
            var scope = Find<ComboBox>(window, "Scope");
            scope.SelectedIndex = 0;
            Assert.Equal("", api.Calls.Last(m => m.Operation == "overview").Args.Str("namespace"));
            scope.SelectedItem = "alpha";
            Click(window, "Resources");
            Assert.Equal("next", api.Calls.Last(m => m.Operation == "list").Args.Str("continue"));
            var list = Find<ListBox>(window, "List");
            Assert.Equal(2, list.ItemCount);
            Find<TextBox>(window, "Filter").Text = "gate";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, list.ItemCount);
            BrowserAction(window, "Pin");
            Assert.Single(api.Preferences["pins"].Items());
            Click(window, "Save view");
            Click(window, "Save view");
            Assert.Equal("gate", Assert.Single(api.Preferences["views"].Items()).Str("filter"));
            Click(window, "Find across kinds…");
            Assert.Equal(2, api.Calls.Count(m => m.Operation == "findResources"));
            Assert.Equal(1, Find<ListBox>(Assert.Single(window.OwnedWindows), "Matches").ItemCount);
            Assert.Single(window.OwnedWindows).Close();
            list.SelectedIndex = 0;
            Click(window, "Details");
            var details = Assert.Single(window.OwnedWindows);
            Assert.Contains("gateway", Find<TextBox>(details, "Object").Text);
            foreach (string button in new[] { "Permissions", "YAML", "Related resources", "Events", "Details", "Bookmark" })
                Click(details, button);
            Assert.Equal(4, api.Calls.Count(m => m.Operation == "access"));
            var related = window.OwnedWindows.Single(w => w.Title!.StartsWith("Related", StringComparison.Ordinal));
            Assert.Contains(related.GetVisualDescendants().OfType<Button>(), b => b.Content?.ToString()?.Contains("proxy") == true);
            related.Close();
            Assert.Equal("3", Assert.Single(api.Preferences["bookmarks"].Items()).Str("resourceVersion"));
            details.Close();
            Click(window, "History");
            Click(window, "Remove");
            Assert.Empty(api.Preferences["bookmarks"].Items());
            Click(window, "alpha · pods · gate");
            Assert.Equal("gate", Find<TextBox>(window, "Filter").Text);
            Click(window, "History");
            Click(window, "Forget view");
            Assert.Empty(api.Preferences["views"].Items());
            Click(window, "Overview");
            Click(window, "Refresh");
            Click(window, "Metrics");
            Click(window, "Run query");
            Assert.Equal("9090", api.Calls.Last(m => m.Operation == "prometheus").Args.Str("port"));
        }
        finally { window.Close(); }
        Assert.Equal("close", api.Calls.Last().Operation);
    }

    [AvaloniaFact]
    public void WatchDrainsSplitFramesAndRequiresReselectionOfAReplacedObject()
    {
        var api = new Cluster();
        var window = new KubeWorkspaceWindow(new(api, Guid.NewGuid()),
            new(Guid.NewGuid(), "Testing", "qa", "alpha", "Auto"), "https://example.invalid", "Direct");
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click(window, "Resources");
            var list = Find<ListBox>(window, "List");
            list.SelectedIndex = 0;
            Click(window, "Details");
            Assert.Contains("replaced", Find<TextBlock>(window, "State").Text);
            Assert.Empty(window.OwnedWindows);
            api.Frames.Enqueue(new("open"));
            var added = """{"type":"ADDED","object":{"metadata":{"name":"new","uid":"new-id"}}}""";
            var removed = """{"type":"DELETED","object":{"metadata":{"uid":"id2"}}}""";
            foreach (var fragment in new[] { "\n" + added[..7], added[7..] + "\n" + removed + "\n" })
                api.Frames.Enqueue(new("data", Data: Encoding.UTF8.GetBytes(fragment)));
            api.Frames.Enqueue(new("result"));
            var watch = window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content?.ToString() == "Watch");
            watch.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(api.Frames);
            Assert.Equal("22", api.Calls.Last(m => m.Operation == "watch").Args.Str("resourceVersion"));
            Assert.Equal(new[] { "id", "new-id" }, list.Items.OfType<JsonNode>().Select(x => x["metadata"].Str("uid")));
            watch.IsChecked = false;
            BrowserAction(window, "Pin");
            BrowserAction(window, "Pin");
            Assert.Empty(api.Preferences["pins"].Items());
            Click(window, "Find across kinds…");
            Assert.Empty(window.OwnedWindows);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void PartialOverviewRestrictedDiscoveryAndMissingMonitoringRemainUsable()
    {
        var api = new Cluster();
        var window = new KubeWorkspaceWindow(new(api, Guid.NewGuid()),
            new(Guid.NewGuid(), "Testing", "qa", "alpha", "Auto"), "api", "Direct");
        static WorkspaceFrame Json(string text) => new("result", JsonNode.Parse(text));
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            api.Reply = m => m.Operation switch
            {
                "overview" => Json("""
                {"pods":{"overview":{"complete":false},"items":[{"status":{"phase":"Failed"}}]},
                 "events":{"items":[]},"nodeMetrics":{"items":[{"metadata":{"name":"worker"},"usage":{"cpu":"5m","memory":"1Gi"}}]}}
                """),
                "prometheus" => Json("""{"items":[{}]}"""),
                _ => Json("{}")
            };
            Click(window, "Refresh");
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.Content?.ToString()?.Contains("1 to review") == true);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("1Gi") == true);
            Click(window, "View events");
            Assert.Contains("discovery", Find<TextBlock>(window, "State").Text);
            Click(window, "Metrics");
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("No Prometheus") == true);
            api.Reply = _ => new("result");
            Click(window, "Overview");
            Assert.Contains("overview unavailable", Find<TextBlock>(window, "State").Text);
            api.Reply = null;
            Click(window, "Metrics");
            foreach (var invalid in new[] { "{}", """{"data":{"result":[{"values":[["time",null],[1,"NaN"]]}]}}""" })
            {
                api.Reply = _ => Json(invalid);
                Click(window, "Run query");
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("No matching") == true);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MetadataSearchHandlesDeniedKindsTruncatedListsAndPaginatedResults()
    {
        var api = new Cluster();
        var window = new KubeWorkspaceWindow(new(api, Guid.NewGuid()),
            new(Guid.NewGuid(), "Testing", "qa", "alpha", "Auto"), "api", "Direct");
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click(window, "Resources");
            var filter = Find<TextBox>(window, "Filter");
            filter.Text = "ed";
            var batch = new JsonArray();
            for (int i = 0; i < 203; i++) batch.Add(new JsonObject { ["name"] = "edge-" + i, ["uid"] = i.ToString() });
            api.Reply = m => m.Operation switch
            {
                "list" => new("result", new JsonObject { ["items"] = new JsonArray(Enumerable.Range(0, 2002)
                    .Select(i => (JsonNode)new JsonObject { ["metadata"] = new JsonObject
                        { ["name"] = "edge-" + i, ["uid"] = i.ToString() }, ["status"] = new JsonObject { ["phase"] = "Running" } }).ToArray()) }),
                "findResources" when m.Args.Str("resource") == "pods" => new("error", Error: "Access denied."),
                "findResources" when m.Args.Str("continue") == "" => new("result", new JsonObject { ["continue"] = "next" }),
                _ => new("result", new JsonObject { ["items"] = batch.DeepClone() })
            };
            BrowserAction(window, "Selectors");
            BrowserAction(window, "Load");
            Assert.Equal(2000, Find<ListBox>(window, "List").ItemCount);
            Assert.Contains("limit", Find<TextBlock>(window, "State").Text);
            Click(window, "Find across kinds…");
            Assert.Equal("next", api.Calls.Last(m => m.Operation == "findResources").Args.Str("continue"));
            var results = Assert.Single(window.OwnedWindows);
            Assert.Equal(200, Find<ListBox>(results, "Matches").ItemCount);
            results.Close();
        }
        finally { window.Close(); }
    }

    [Fact]
    public void DiscoveryFiltersNonListableKindsAndWatchMaintainsUidIdentity()
    {
        var response = JsonNode.Parse("""{"resources":[{"group":"x","resource":"things","version":"v1","kind":"Thing","namespaced":false,"verbs":["list"]},{"verbs":["get"]}]}""");
        var type = Assert.Single(WorkspaceResources.Discover(response));
        Assert.Equal("Thing · x/v1", type.ToString());
        Assert.Equal("x/v1/things", type.Key);
        var items = new Dictionary<string, JsonNode>();
        foreach (var operation in new[] { "ADDED", "MODIFIED", "DELETED" })
        {
            var change = JsonNode.Parse("""{"object":{"metadata":{"uid":"one","name":"a","namespace":"qa"}}}""")!;
            change["type"] = operation;
            Assert.True(WorkspaceResources.Update(items, change));
            if (operation == "DELETED") { Assert.Empty(items); continue; }
            var target = WorkspaceResources.Target(type, Assert.Single(items).Value);
            Assert.Equal("", target.Str("namespace"));
            Assert.Equal("a", target.Str("name"));
        }
        Assert.False(WorkspaceResources.Update(items, null));
        Assert.Throws<InvalidDataException>(() => WorkspaceResources.Target(type, new JsonObject()));
        var secret = JsonNode.Parse("""{"kind":"Secret","data":{"key":"fixture"},"stringData":{"key":"fixture"},"metadata":{"annotations":{"echo":"fixture"}}}""")!.AsObject();
        Assert.DoesNotContain("fixture", WorkspaceResources.Display(secret).ToJsonString());
        Assert.Contains("fixture", secret.ToJsonString());
        var state = new JsonObject();
        foreach (var uid in new[] { "a", "b", "b", "c" }) WorkspaceResources.Remember(state, "recent", new() { ["uid"] = uid }, 2);
        Assert.Equal(new[] { "c", "b" }, state["recent"].Items().Select(row => row.Str("uid")));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"status\":{\"phase\":\"Failed\"}}", true)]
    [InlineData("{\"spec\":{\"replicas\":1}}", true)]
    [InlineData("{\"spec\":{\"replicas\":1},\"status\":{\"readyReplicas\":2}}", false)]
    [InlineData("{\"status\":{\"conditions\":[{\"type\":\"Ready\",\"status\":\"False\"}]}}", true)]
    [InlineData("""{"kind":"Pod","status":{"phase":"Succeeded","conditions":[{"type":"Ready","status":"False"}]}}""", false)]
    [InlineData("""{"kind":"Node","status":{"conditions":[{"type":"Ready","status":"Unknown"}]}}""", true)]
    [InlineData("""{"status":"complete"}""", false)]
    [InlineData("""{"status":[]}""", false)]
    public void OverviewHealth(string raw, bool bad) =>
        Assert.Equal(bad, WorkspaceResources.NeedsAttention(JsonNode.Parse(raw)!));

    [Fact]
    public async Task ResumedTerminalSendsOnlyThePlacementAndItsExistingHandlesToTheBroker()
    {
        var token = TestContext.Current.CancellationToken;
        var workspace = Guid.NewGuid();
        var handle = Guid.NewGuid();
        var api = new Cluster { Reply = _ => new("ok") };
        var client = new WorkspaceClient(api, workspace);
        await using var stream = client.Resume(handle);
        var placement = new KubePlacement(Guid.NewGuid(), 3, -880, 40, 880, 512.5, false);
        await stream.Remember(placement, token);
        var message = Assert.Single(api.Calls);
        Assert.Equal(workspace, message.Session);
        Assert.Equal(handle, message.Request);
        Assert.Equal("layout", message.Operation);
        Assert.Equal(placement, message.Placement);
        Assert.Empty(message.Args);
        Assert.Null(message.Data);
        Assert.Throws<InvalidDataException>(() => ClusterProtocol.Validate(message));
        api.Reply = _ => new("error", Error: "Session ended");
        await Assert.ThrowsAsync<InvalidDataException>(() => stream.Remember(placement, token));
    }

    [Fact]
    public async Task StreamKeepsOneIdForDataResizeAndCancel()
    {
        var token = TestContext.Current.CancellationToken;
        var api = new Cluster();
        var sequence = new Queue<WorkspaceFrame>([new("waiting"), new("open"), new("ok"), new("ok"), new("ok"), new("ok"), new("ok")]);
        api.Reply = _ => sequence.Dequeue();
        var client = new WorkspaceClient(api, Guid.NewGuid());
        await using (var stream = client.Start("exec", new() { ["uid"] = "1" }))
        {
            Assert.Equal("open", (await stream.Next(token)).Event);
            await stream.Resize(80, 24, token);
            await stream.Write(new byte[65537], token);
            await stream.Finish(token);
        }
        Assert.Equal(new[] { "exec", "next", "resize", "write", "write", "eof", "cancel" }, api.Calls.Select(m => m.Operation));
        Assert.Single(api.Calls.Select(m => m.Request).Distinct());
        api.Reply = _ => new("error", Error: "Cancelled");
        await Assert.ThrowsAsync<InvalidDataException>(() => client.Call("test", new(), token));
        api.Reply = _ => new("open");
        await Assert.ThrowsAsync<InvalidDataException>(() => client.Call("test", new(), token));
        await client.DisposeAsync();
    }

    [Fact]
    public void RejectsPrivateCommandsChangedTargetsAndAmbiguousFields()
    {
        void Validate(string action, JsonObject args) => ClusterProtocol.Validate(new(Guid.NewGuid(), Guid.NewGuid(), action, args));
        foreach (var op in new[] { "token", "parse", "open", "delete", "patch", "edit", "operation", "upload", "exec", "helm" })
            Assert.Throws<InvalidDataException>(() => Validate(op, new()));
        foreach (string field in new[] { "", "Token", "seRver", "proxy", "cacheDirectory", "dialAddress", "key" })
            Assert.Throws<InvalidDataException>(() => Validate("list", new() { [field] = "hello" }));
        Assert.Throws<InvalidDataException>(() => Validate("list", new() { ["name"] = "one", ["nAme"] = "two" }));
        Validate("helm", new() { ["action"] = "get" });
        Validate("edit", new() { ["uid"] = "current", ["resourceVersion"] = "123" });
        var deletion = new JsonObject { ["uid"] = "current", ["resourceVersion"] = "123" };
        Assert.Throws<InvalidDataException>(() => Validate("delete", deletion));
        deletion["expectedResourceVersion"] = "123";
        Validate("delete", deletion);
        foreach (var verb in new[] { "discover", "test", "info", "overview", "list", "findResources", "workloadPods",
            "get", "relations", "access", "prometheus", "logs", "watch", "exec", "forward", "command", "files", "download",
            "upload", "operation", "patch", "apply", "debug", "format", "validate" })
            Validate(verb, deletion);
        foreach (var action in new[] { "list", "get", "history", "install", "upgrade", "rollback", "uninstall" })
            Validate("helm", new() { ["action"] = action });
        Assert.Throws<InvalidDataException>(() => ClusterProtocol.Validate(new(Guid.NewGuid(), Guid.Empty, "info", new())));
        Assert.Throws<InvalidDataException>(() => Validate("test", null!));
        Assert.Throws<InvalidDataException>(() => Validate("edit", new() { ["uid"] = "missing-version" }));
        foreach (string message in new[] { "denied", "expired", "stale", "tls", "not found", "deadline", "cancel", "unknown" })
            Assert.DoesNotContain("fixture-private", EngineSession.Describe("fixture-private " + message));
    }

    [AvaloniaFact]
    public void WorkspaceCanForkLoadAndReloadTheDefaultView()
    {
        using var folder = new TestFolder();
        var api = new Cluster { Local = new KubeProfiles(folder.Root) };
        var client = new WorkspaceClient(api, Guid.NewGuid());
        var window = new KubeWorkspaceWindow(client,
            new(api.Profile, "Testing", "qa", "alpha", "Auto"), "api", "Direct");
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click(window, "Resources");
            Click(window, "Save view");
            Click(window, "History");
            Find<TextBox>(window, "Copy").Text = "Investigations";
            Click(window, "Save a copy");
            Assert.Equal("Investigations", client.WorkspaceName);
            Assert.Equal(2, Find<ComboBox>(window, "Workspaces").ItemCount);
            Click(window, "Forget view");
            Find<ComboBox>(window, "Workspaces").SelectedIndex = 0;
            Click(window, "Load / reload");
            Assert.Equal("", client.WorkspaceName);
            Click(window, "alpha · pods");
            Assert.Equal(2, Find<ListBox>(window, "List").ItemCount);
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task StaleCopyCannotOverwriteAnotherWindowOrASecondCluster()
    {
        using var folder = new TestFolder();
        var store = new KubeProfiles(folder.Root);
        var api = new Cluster { Local = store };
        var first = new WorkspaceClient(api, Guid.NewGuid());
        var second = new WorkspaceClient(api, Guid.NewGuid());
        var token = TestContext.Current.CancellationToken;
        var older = await first.Preferences(null, token);
        var current = new JsonObject { ["draft"] = "first operation" };
        await second.Preferences(current, token);
        Assert.Null(store.WorkspaceSettings(api.Profile, "other", "api", new())["draft"]);
        Assert.Null(store.WorkspaceSettings(api.Profile, "qa", "other", new())["draft"]);
        await Assert.ThrowsAsync<InvalidDataException>(() => first.Preferences(older, token));
        foreach (string invalid in new[] { "", " older", "line\nbreak", new string('q', 61) })
            await Assert.ThrowsAsync<InvalidDataException>(() => first.Preferences(older, token, invalid, fork: true));
        await first.Preferences(older, token, "work", fork: true);
        Assert.Equal("work", Assert.Single(first.Copies));
        await Assert.ThrowsAsync<InvalidDataException>(() => second.Preferences(current, token, "work", fork: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => second.Preferences(null, token, "unknown"));
        await Assert.ThrowsAsync<InvalidDataException>(() => second.Preferences(null, token, remove: true));
        await second.Preferences(null, token, "work");
        await second.Preferences(current, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => first.Preferences(null, token, remove: true));
        Assert.Equal("first operation", (await second.Preferences(null, token, remove: true)).Str("draft"));
        Assert.Empty(second.Copies);
        await Assert.ThrowsAsync<InvalidDataException>(() => first.Preferences(older, token));
        for (int i = 1; i < 16; i++)
            await second.Preferences(current, token, $"fork-{i}", fork: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => second.Preferences(current, token, "overflow", fork: true));
    }

    [Fact]
    public void BriefWindowsReaderDoesNotLoseAnAtomicWorkspaceSave()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows file sharing semantics.");
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Root, "view.dat");
        var staged = path + ".tmp";
        File.WriteAllText(path, "old");
        File.WriteAllText(staged, "new");
        using var reader = File.OpenRead(path);
        LocalProfiles.RetryReplace(() =>
        {
            try { File.Move(staged, path, true); }
            finally { reader.Dispose(); }
        });
        Assert.Equal("new", File.ReadAllText(path));
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public void PersistentFailureKeepsThePreviousWorkspaceAndCleansUpStaging()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows file sharing semantics.");
        using var folder = new TestFolder();
        var store = new KubeProfiles(folder.Root);
        var id = Guid.NewGuid();
        store.Preferences(id, new() { ["draft"] = "original" });
        var path = Assert.Single(Directory.GetFiles(store.WorkspaceRoot, "view-*.dat"));
        using (File.OpenRead(path))
        {
            var error = Record.Exception(() => store.Preferences(id, new() { ["draft"] = "changed" }));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal("original", store.Preferences(id).Str("draft"));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(store.WorkspaceRoot, "view-*")));
    }

    [Fact]
    public void WorkspaceSettingsAreProtectedAndScopedToTheLocalProfile()
    {
        using var temp = new TestFolder();
        var profiles = new KubeProfiles(temp.Root);
        var id = Guid.NewGuid();
        Assert.Empty(profiles.Preferences(id));
        profiles.Preferences(id, new() { ["draft"] = "fixture-private" });
        Assert.Equal("fixture-private", profiles.Preferences(id).Str("draft"));
        Assert.DoesNotContain("fixture-private", Encoding.UTF8.GetString(File.ReadAllBytes(
            Directory.GetFiles(profiles.WorkspaceRoot, "view-*.dat").Single())));
        Assert.Empty(profiles.Preferences(Guid.NewGuid()));
        Assert.Throws<InvalidDataException>(() => profiles.Preferences(id, new() { ["x"] = new string('x', 1048576) }));
        profiles.ClearPreferences(id);
        Assert.Empty(profiles.Preferences(id));
    }
}
