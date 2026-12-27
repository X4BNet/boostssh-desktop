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
