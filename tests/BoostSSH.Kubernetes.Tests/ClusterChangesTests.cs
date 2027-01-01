using System.Text.Json.Nodes;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class ClusterChangesTests
{
    private static JsonObject Resource => new()
    {
        ["metadata"] = new JsonObject { ["namespace"] = "default", ["name"] = "demo", ["uid"] = "id", ["resourceVersion"] = "42" },
        ["kind"] = "Deployment", ["spec"] = new JsonObject { ["replicas"] = 2 }
    };
    private static JsonObject Target => WorkspaceResources.Target(new("apps", "v1", "deployments", "Deployment", true), Resource);
    private static JsonObject Preview()
    {
        var after = Resource;
        after["spec"]!["replicas"] = 4;
        return new JsonObject { ["name"] = "demo", ["kind"] = "Deployment", ["target"] = "unique", ["reference"] = Target,
            ["before"] = Resource, ["object"] = after };
    }

    [Theory]
    [InlineData("apps", "deployments", "scale,restart,pause,rollback")]
    [InlineData("apps", "statefulsets", "scale,restart")]
    [InlineData("apps", "daemonsets", "restart")]
    [InlineData("apps", "replicasets", "scale")]
    [InlineData("batch", "cronjobs", "trigger,suspend")]
    [InlineData("", "nodes", "cordon,drain")]
    [InlineData("custom", "deployments", "")]
    public void ActionSetUsesDiscoveredGroupAndType(string group, string resource, string commands)
    {
        var target = Target;
        target["group"] = group;
        target["resource"] = resource;
        var planned = ClusterChanges.Actions(target, Resource).ToArray();
        Assert.Equal(commands, string.Join(',', planned.Select(p => p.Command)));
        foreach (var item in planned)
        {
            var args = ClusterChanges.Operation(target, Resource, item.Command, 3);
            Assert.Equal("42", args.Str("resourceVersion"));
            Assert.Equal("id", args.Str("uid"));
            Assert.Equal(item.Command, args.Str("action"));
        }
    }

    [Fact]
    public void DebugProfilesDescribeTheEngineAccessAndRequireExplicitElevatedReview()
    {
        string[] expected = ["sysadmin", "general", "netadmin", "baseline", "restricted"];
        for (var index = 0; index < expected.Length; index++)
        {
            var node = ClusterChanges.DebugProfile(index, true);
            var pod = ClusterChanges.DebugProfile(index, false);
            Assert.Equal(expected[index], node.Id);
            Assert.Equal(node.Id, pod.Id);
            Assert.Equal(index < 3, node.Elevated);
            Assert.Equal(node.Elevated, pod.Elevated);
            if (node.Elevated)
            {
                Assert.Contains("Warning", node.Help);
                Assert.Contains("Warning", pod.Help);
                Assert.Contains("host namespaces", node.Help);
            }
        }
        Assert.Throws<InvalidDataException>(() => ClusterChanges.DebugProfile(-1, false));
    }

    [Fact]
    public void OutlineUsesOriginalLineOffsetsAndOmitsValuesAndNestedKeys()
    {
        const string yaml = "# 🟡\r\nkind: ConfigMap\r\nmetadata: {name: one}\r\ndata:\r\n  password: never-display\r\n---\r\n" +
            "kind: Pod\r\nspec:\r\n  containers: []\r\n";
        var entries = ManifestOutline.Read(yaml);
        Assert.Equal(5, entries.Count);
        Assert.Equal(2, entries[0].Line);
        Assert.Equal(7, entries[3].Line);
        Assert.Equal(yaml.IndexOf("kind: Pod", StringComparison.Ordinal), entries[3].Offset);
        Assert.Equal(yaml.IndexOf("spec:", StringComparison.Ordinal), entries[4].Offset);
        Assert.DoesNotContain(entries, e => e.Label.Contains("password") || e.Label.Contains("never-display"));
        Assert.Empty(ManifestOutline.Read(""));
        Assert.Single(ManifestOutline.Read("- item\n- another"));
        Assert.Single(ManifestOutline.Read("kind: \"invalid label\"\n"));
        Assert.Throws<InvalidDataException>(() => ManifestOutline.Read(new string('x', 2 * 1024 * 1024 + 1)));
        Assert.Throws<InvalidDataException>(() => ManifestOutline.Read(string.Concat(Enumerable.Repeat("---\nkind: Pod\n", 4097))));
    }

    [Fact]
    public void DebugSelectionAvoidsInjectedSidecarsAndRefusesAmbiguousOrReplacedContainers()
    {
        var request = new JsonObject { ["namespace"] = "default", ["node"] = "worker" };
        var node = JsonNode.Parse("""
            {"metadata":{"namespace":"default","name":"diagnostic","uid":"x",
              "labels":{"app.kubernetes.io/managed-by":"boostssh"}},
             "spec":{"nodeName":"worker","containers":[{"name":"debugger"},{"name":"sidecar"}],
               "initContainers":[{"name":"init"}]}}
            """)!.AsObject();
        Assert.Equal("debugger", ClusterChanges.DebugContainer(request, Resource, node)!.Name);
        node["spec"]!["nodeName"] = "replacement";
        Assert.Null(ClusterChanges.DebugContainer(request, Resource, node));
        node["metadata"]!["labels"] = null;
        Assert.Null(ClusterChanges.DebugContainer(request, Resource, node));
        request.Remove("node");
        request["uid"] = "id";
        request["pod"] = "demo";
        var before = Resource;
        before["spec"]!["ephemeralContainers"] = new JsonArray(new JsonObject { ["name"] = "boostssh-debug-123" });
        var after = before.Copy();
        Assert.Null(ClusterChanges.DebugContainer(request, Resource, Resource));
        Assert.Null(ClusterChanges.DebugContainer(request, before, after));
        var added = after["spec"]!["ephemeralContainers"]!.AsArray();
        added.Add(new JsonObject { ["name"] = "boostssh-debug-456" });
        added.Add(new JsonObject { ["name"] = "unrelated" });
        Assert.Equal("boostssh-debug-456", ClusterChanges.DebugContainer(request, before, after)!.Name);
        added.Add(new JsonObject { ["name"] = "boostssh-debug-789" });
        Assert.Null(ClusterChanges.DebugContainer(request, before, after));
        foreach (var field in new[] { "namespace", "name", "uid" })
        {
            var changed = after.Copy();
            changed["metadata"]![field] = "different";
            Assert.Null(ClusterChanges.DebugContainer(request, before, changed));
        }
    }

    [Fact]
    public void RolloutKeepsPollingPastAnEarlierGenerationsDeadline()
    {
        var item = Resource;
        item["metadata"]!["generation"] = 8;
        item["status"] = JsonNode.Parse("""
            {"observedGeneration":7,"conditions":[{"type":"Progressing","status":"False","reason":"ProgressDeadlineExceeded"}]}
            """);
        var previous = ClusterChanges.Rollout(item);
        Assert.False(previous.Complete);
        Assert.Contains("Waiting", previous.Text);
        item["status"]!["observedGeneration"] = 8;
        var current = ClusterChanges.Rollout(item);
        Assert.True(current.Complete);
        Assert.Contains("failed", current.Text);
    }

    [Fact]
    public void RolloutsWaitForObservedGenerationAndNewReadyReplicas()
    {
        var item = Resource;
        item["metadata"]!["generation"] = 7;
        Assert.False(ClusterChanges.Rollout(item).Complete);
        item["status"] = JsonNode.Parse("""{"observedGeneration":7,"readyReplicas":2,"replicas":2,"updatedReplicas":1}""");
        Assert.False(ClusterChanges.Rollout(item).Complete);
        item["status"]!["updatedReplicas"] = 2;
        Assert.True(ClusterChanges.Rollout(item).Complete);
        item["kind"] = "DaemonSet";
        Assert.False(ClusterChanges.Rollout(item).Complete);
        item["status"] = JsonNode.Parse("""{"observedGeneration":7,"numberReady":3,"desiredNumberScheduled":3,"updatedNumberScheduled":3}""");
        Assert.True(ClusterChanges.Rollout(item).Complete);
        item["status"]!["conditions"] = JsonNode.Parse("""[{"reason":"ProgressDeadlineExceeded"}]""");
        Assert.Contains("failed", ClusterChanges.Rollout(item).Text);
    }

    [Fact]
    public void ContainerEditorProducesAnIndependentDraftAndValidatesTypedFields()
    {
        var resource = Resource;
        resource["spec"]!["template"] = JsonNode.Parse("""{"spec":{"containers":[{"name":"app","image":"before","args":["old"]}]}}""");
        var copy = ClusterChanges.UpdateContainer(resource, "app", "after", "", """[{"name":"PORT","value":"90"}]""",
            """{"requests":{"cpu":"100m"}}""");
        var changed = ClusterChanges.Template(copy)!["containers"]![0]!;
        Assert.Equal("after", changed.Str("image"));
        Assert.Null(changed["args"]);
        Assert.Equal("PORT", changed["env"]![0].Str("name"));
        Assert.Equal("before", ClusterChanges.Template(resource)!["containers"]![0].Str("image"));
        foreach (var bad in new[] { "not JSON", "[1]", "true", "{}" })
            Assert.Throws<InvalidDataException>(() => ClusterChanges.UpdateContainer(resource, "app", "after", bad, "", ""));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.UpdateContainer(resource, "missing", "after", "", "", ""));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.UpdateContainer(resource, "app", "", "", "", ""));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.UpdateContainer(resource, "app", "after", "[]", "[{}]", "{}"));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.UpdateContainer(resource, "app", "after", "[]", "[]", "[]"));
        resource["kind"] = "Pod";
        Assert.Null(ClusterChanges.Template(resource));
    }

    [Fact]
    public void CronJobAndNodeActionsAreBasedOnTheLiveStateAndCurrentTemplate()
    {
        var job = Resource;
        var target = Target;
        job["kind"] = "CronJob";
        job["spec"] = JsonNode.Parse("""
            {"suspend":true,"jobTemplate":{"spec":{"template":{"spec":{"containers":[{"name":"task","image":"v1"}]}}}}}
            """);
        target["group"] = "batch";
        target["resource"] = "cronjobs";
        Assert.Contains(ClusterChanges.Actions(target, job), a => a.Command == "unsuspend");
        var draft = ClusterChanges.UpdateContainer(job, "task", "v2", """["--audit"]""", "", "");
        Assert.Equal("v2", ClusterChanges.Template(draft)!["containers"]![0].Str("image"));
        Assert.Equal("v1", ClusterChanges.Template(job)!["containers"]![0].Str("image"));
        var node = ClusterChanges.Template(job);
        while (node?.Parent is JsonObject parent)
        {
            parent.Remove(node.GetPropertyName());
            Assert.Null(ClusterChanges.Template(job));
            node = parent;
        }
        target["group"] = "";
        target["resource"] = "nodes";
        job["spec"] = new JsonObject { ["unschedulable"] = true };
        Assert.Contains(ClusterChanges.Actions(target, job), a => a.Command == "uncordon");
        job.Remove("spec");
        Assert.Contains(ClusterChanges.Actions(target, job), a => a.Command == "cordon");
    }

    [Fact]
    public void ActionsCheckVersionAndDeletionBindsBothPreconditions()
    {
        var target = Target;
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Operation(target, Resource, "scale", -1));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Operation(target, Resource, "rollback", 0));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Operation(target, Resource, "trigger"));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Delete(target, Resource, true));
        var resource = Resource;
        resource["spec"]!["paused"] = true;
        Assert.Contains(ClusterChanges.Actions(target, resource), a => a.Command == "resume");
        target["group"] = "";
        target["resource"] = "pods";
        var deletion = ClusterChanges.Delete(target, Resource, true);
        Assert.True(deletion["forceDelete"]!.GetValue<bool>());
        Assert.True(deletion["dryRun"]!.GetValue<bool>());
        Assert.Equal("42", deletion.Str("expectedResourceVersion"));
        Assert.Equal("id", deletion.Str("uid"));
        foreach (var key in new[] { "name", "namespace", "uid", "resourceVersion" })
        {
            var stale = target.Copy();
            stale[key] = "replaced";
            Assert.Throws<InvalidDataException>(() => ClusterChanges.Delete(stale, Resource, false));
        }
    }

    [Fact]
    public void ServerReviewBindsEveryObjectAndRetainsDryRunSnapshot()
    {
        var draft = new JsonObject { ["dryRun"] = true, ["manifest"] = "unchanged" };
        var old = Preview();
        var added = Preview();
        added.Remove("before");
        added["target"] = "created";
        var preview = new JsonArray(old, added);
        var review = ClusterChanges.Review("apply", draft, preview);
        Assert.True(draft["dryRun"]!.GetValue<bool>());
        Assert.False(review.Request["dryRun"]!.GetValue<bool>());
        Assert.Contains("spec.replicas", review.Summary);
        Assert.Contains("Create default/deployments/demo", review.Summary);
        Assert.Equal("42", review.Request["expected"]!["unique"].Str("resourceVersion"));
        Assert.Equal("id", review.Request["expected"]!["unique"].Str("uid"));
        Assert.False(review.Request["expected"]!["created"]!["exists"]!.GetValue<bool>());
        draft["manifest"] = "different";
        Assert.Equal("unchanged", review.Request.Str("manifest"));
        Assert.Empty(review.Conflicts);
        draft["uid"] = "id";
        var edit = ClusterChanges.Review("edit", draft, new JsonArray(Preview()));
        Assert.Equal("42", edit.Request.Str("resourceVersion"));
        Assert.Null(edit.Request["expected"]);
    }

    [Fact]
    public void ReviewsSuppressSecretBodiesAndNeverForwardServerDiagnostics()
    {
        var draft = new JsonObject { ["dryRun"] = true };
        var p = Preview();
        p["object"] = new JsonObject { ["kind"] = "Secret", ["data"] = "private" };
        var review = ClusterChanges.Review("apply", draft, new JsonArray(p));
        Assert.DoesNotContain("private", review.Summary);
        Assert.Contains("hidden", review.Summary);
        var changed = Preview();
        changed["object"]!["items"] = new JsonArray(1, "container", new JsonObject { ["kind"] = "Secret", ["data"] = "private" });
        changed["object"]!["metadata"]!["kubectl.kubernetes.io/last-applied-configuration"] = "private";
        Assert.DoesNotContain("private", ClusterChanges.Review("apply", draft, new JsonArray(changed)).Summary);
        foreach (var field in new[] { "error", "stale", "comparisonUnavailable" })
        {
            var row = Preview();
            row[field] = "server supplied private text";
            var error = Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("apply", draft, new JsonArray(row)));
            Assert.DoesNotContain("private", error.Message);
        }
    }

    [Fact]
    public void FailedOrAmbiguousPreviewsCannotTurnIntoCommits()
    {
        var draft = new JsonObject { ["dryRun"] = true, ["uid"] = "id" };
        void Reject(JsonNode? row) =>
            Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("apply", draft, new JsonArray(row)));
        Reject(null);
        foreach (var field in new[] { "reference", "target", "object", "name" })
        {
            var row = Preview();
            row.Remove(field);
            Reject(row);
        }
        foreach (var field in new[] { "name", "uid" })
        {
            var row = Preview();
            row["reference"]![field] = "other";
            Reject(row);
        }
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("other", draft, new JsonArray(Preview())));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("edit", draft, new JsonArray(Preview(), Preview())));
        var missing = Preview();
        missing.Remove("before");
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("edit", draft, new JsonArray(missing)));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("edit", new JsonObject(), new JsonArray(Preview())));
        draft["dryRun"] = false;
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("apply", draft, new JsonArray(Preview())));
    }

    [Fact]
    public void ReviewExplainsRemovedFieldsAndArrayChangesWithoutExposingOldSecrets()
    {
        var draft = new JsonObject { ["dryRun"] = true };
        var row = Preview();
        row["before"]!["items"] = JsonNode.Parse("""[1,2,{"kind":"Secret","data":{"token":"never-visible"}},3]""");
        row["object"]!["items"] = JsonNode.Parse("""[1,4]""");
        row["before"]!["metadata"]!["managedFields"] = "never-visible";
        row["before"]!["spec"]!["removed"] = new JsonObject { ["old"] = "value", ["empty"] = null };
        var review = ClusterChanges.Review("apply", draft, new JsonArray(row));
        Assert.DoesNotContain("never-visible", review.Summary);
        Assert.Contains("items[1]", review.Summary);
        Assert.Contains("items[3]", review.Summary);
        Assert.Contains("spec.removed.old", review.Summary);
        Assert.DoesNotContain("spec.removed.empty", review.Summary);
        var oversized = Preview();
        oversized["object"]!["payload"] = new string('x', 100_000);
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("apply", draft, new JsonArray(oversized)));
    }

    [Fact]
    public void MissingIdentityDuplicateTargetsConflictsAndReplacementsBlockCommit()
    {
        var draft = new JsonObject { ["dryRun"] = true };
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("apply", draft, new JsonArray()));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("apply", draft, new JsonArray(Preview(), Preview())));
        Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("edit", draft, new JsonArray(Preview())));
        foreach (var field in new[] { "uid", "resourceVersion" })
        {
            var row = Preview();
            row["before"]!["metadata"]![field] = "";
            Assert.Throws<InvalidDataException>(() => ClusterChanges.Review("apply", draft, new JsonArray(row)));
        }
        var conflict = Preview();
        conflict["ownershipConflicts"] = new JsonArray("test");
        conflict["error"] = "conflict";
        var review = ClusterChanges.Review("apply", draft, new JsonArray(conflict));
        Assert.True(review.Conflicts["unique"]!.GetValue<bool>());
        Assert.Null(review.Request["forceTargets"]);
    }
}
