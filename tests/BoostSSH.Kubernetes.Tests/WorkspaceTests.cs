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

public sealed class WorkspaceTests
{
    private sealed class Cluster : IKubeProfiles
    {
        internal readonly List<WorkspaceMessage> Calls = [];
        internal JsonObject Preferences = new();
        internal Func<WorkspaceMessage, WorkspaceFrame>? Reply;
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
            if (message.Operation == "preferences")
            {
                if (message.Args["save"] is JsonObject prefs) Preferences = prefs.Copy();
                return Task.FromResult(new WorkspaceFrame("result", Preferences.Copy()));
            }
            var json = message.Operation switch
            {
                "overview" => """{"pods":{"items":[]},"nodes":{"items":[]},"namespaces":{"items":[{"metadata":{"name":"qa"}}]},"events":{"items":[{"reason":"Warning","message":"offline"}]},"podMetrics":{"items":[{"containers":[{"name":"web","usage":{"cpu":"2m"}}]}]}}""",
                "discover" => """{"resources":[{"group":"","resource":"pods","version":"v1","kind":"Pod","namespaced":true,"verbs":["list"]},{"group":"apps","resource":"deployments","version":"v1","kind":"Deployment","namespaced":true,"verbs":["list"]}]}""",
                "list" when message.Args.Str("continue") == "" => """{"metadata":{"continue":"next"},"items":[{"kind":"Pod","metadata":{"name":"gateway","namespace":"alpha","uid":"id","resourceVersion":"1"}}]}""",
                "list" => """{"metadata":{"resourceVersion":"22"},"items":[{"kind":"Pod","metadata":{"name":"cache","namespace":"alpha","uid":"id2","resourceVersion":"22"}}]}""",
                "get" => """{"kind":"Pod","apiVersion":"v1","metadata":{"name":"gateway","namespace":"alpha","uid":"id","resourceVersion":"3"},"spec":{"containers":[{"name":"gateway"}]}}""",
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
            foreach (int index in new[] { 1, 2, 3, 0 }) Find<ComboBox>(window, "Sort").SelectedIndex = index;
            Click(window, "Pin / unpin");
            Assert.Single(api.Preferences["pins"].Items());
            list.SelectedIndex = 0;
            Click(window, "Details");
            var details = Assert.Single(window.OwnedWindows);
            Assert.Contains("gateway", Find<TextBox>(details, "Object").Text);
            foreach (string button in new[] { "Permissions", "YAML", "Related resources", "Events", "Details", "Bookmark" })
                Click(details, button);
            Assert.Equal(4, api.Calls.Count(m => m.Operation == "access"));
            Assert.Equal("3", Assert.Single(api.Preferences["bookmarks"].Items()).Str("resourceVersion"));
            details.Close();
            Click(window, "History");
            Click(window, "Remove");
            Assert.Empty(api.Preferences["bookmarks"].Items());
            Click(window, "Overview");
            Click(window, "Refresh");
            Click(window, "Metrics");
            Click(window, "Run query");
            Assert.Equal("9090", api.Calls.Last(m => m.Operation == "prometheus").Args.Str("port"));
        }
        finally { window.Close(); }
        Assert.Equal("close", api.Calls.Last().Operation);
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
    public void OverviewHealth(string raw, bool bad) =>
        Assert.Equal(bad, WorkspaceResources.NeedsAttention(JsonNode.Parse(raw)!));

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
        foreach (string message in new[] { "denied", "expired", "stale", "tls", "not found", "deadline", "cancel", "unknown" })
            Assert.DoesNotContain("fixture-private", EngineSession.Describe("fixture-private " + message));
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
