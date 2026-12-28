using System.Text.Json.Nodes;
using Xunit;
using static BoostSSH.Kubernetes.KubernetesApplications;

namespace BoostSSH.Kubernetes.Tests;

public sealed class KubernetesApplicationsTests
{
    private static JsonObject Release() => new()
    {
        ["name"] = "widget", ["namespace"] = "atlas", ["version"] = 3,
        ["reviewedRelease"] = new JsonObject
        {
            ["name"] = "sh.helm.release.v1.widget.v3", ["uid"] = "fixture", ["resourceVersion"] = "51"
        }
    };

    [Theory]
    [InlineData("widget", "https://charts.example.test", true)]
    [InlineData("widget", "http://charts.example.test", false)]
    [InlineData("widget", "oci://registry.example.test", false)]
    [InlineData("https://charts.example.test/chart.tgz", "", true)]
    [InlineData("oci://registry.example.test/widget", "", true)]
    [InlineData("https://user@charts.example.test/chart.tgz", "", false)]
    [InlineData("http://charts.example.test/chart.tgz", "", false)]
    [InlineData("file:///home/example/chart.tgz", "", false)]
    [InlineData("", "https://charts.example.test", false)]
    public void ChartSourcesAreExplicitAndDoNotUseLocalPaths(string chart, string repo, bool valid)
    {
        var request = Helm("install", "atlas", "widget");
        request["chart"] = chart;
        request["repository"] = repo;
        if (valid) ValidateChart(request);
        else Assert.Throws<InvalidDataException>(() => ValidateChart(request));
    }

    [Fact]
    public void LocalArchiveStillRequiresAValidTarget()
    {
        var request = Helm("install", "atlas", "widget");
        request["archive"] = "ZGVtbw==";
        ValidateChart(request);
        request["name"] = "-invalid";
        Assert.Throws<InvalidDataException>(() => ValidateChart(request));
        request["name"] = "widget";
        request["namespace"] = "";
        Assert.Throws<InvalidDataException>(() => ValidateChart(request));
    }

    [Fact]
    public void UpgradeFreezesExactPreviewIncludingChartAndTarget()
    {
        var original = Release();
        var request = Helm("upgrade", "atlas", "widget");
        request["dryRun"] = true;
        request["values"] = "replicas: 3";
        var preview = original.Copy();
        preview["reviewedRevision"] = 3;
        preview["chartDigest"] = new string('a', 64);
        var change = ReviewedChart(request, preview, original);
        Assert.False(change["dryRun"]!.GetValue<bool>());
        Assert.True(request["dryRun"]!.GetValue<bool>());
        Assert.Equal(3, change["expectedRevision"]!.GetValue<int>());
        Assert.Equal(preview.Str("chartDigest"), change.Str("expectedChartDigest"));
        original["reviewedRelease"]!["uid"] = "replacement";
        Assert.Equal("fixture", change["expectedRelease"].Str("uid"));
        Assert.Throws<InvalidDataException>(() => ReviewedChart(request, preview, original));
        original = Release();
        preview["reviewedRevision"] = 4;
        Assert.Throws<InvalidDataException>(() => ReviewedChart(request, preview, original));
        request["namespace"] = "other";
        Assert.Throws<InvalidDataException>(() => ReviewedChart(request, preview, original));
    }

    [Fact]
    public void InstallCannotProceedOnMissingReviewOrMissingDigest()
    {
        var request = Helm("install", "atlas", "widget");
        var preview = new JsonObject { ["chartDigest"] = new string('a', 64) };
        Assert.Throws<InvalidDataException>(() => ReviewedChart(request, preview, null));
        request["dryRun"] = true;
        Assert.Null(ReviewedChart(request, preview, null)["expectedRelease"]);
        Assert.Throws<InvalidDataException>(() => ReviewedChart(request, preview, Release()));
        request["dryRun"] = false;
        Assert.Throws<InvalidDataException>(() => ReviewedChart(request, preview, null));
        request["dryRun"] = true;
        preview["chartDigest"] = "invalid";
        Assert.Throws<InvalidDataException>(() => ReviewedChart(request, preview, null));
        preview["chartDigest"] = new string('z', 64);
        Assert.Throws<InvalidDataException>(() => ReviewedChart(request, preview, null));
    }

    [Fact]
    public void RevisionAndStorageIdentityCannotBeSubstituted()
    {
        var original = Release();
        original["version"] = "unavailable";
        Assert.Throws<InvalidDataException>(() => Change(original, "uninstall"));
        original["version"] = 0;
        Assert.Throws<InvalidDataException>(() => Change(original, "uninstall"));
        original["version"] = 3;
        original["reviewedRelease"] = null;
        Assert.Throws<InvalidDataException>(() => Change(original, "uninstall"));
        original = Release();
        original["name"] = "sibling";
        var frozen = Helm("upgrade", "atlas", "widget");
        frozen["dryRun"] = true;
        var preview = new JsonObject { ["chartDigest"] = new string('a', 64) };
        Assert.Contains("Refresh", Assert.Throws<InvalidDataException>(() => ReviewedChart(frozen, preview, original)).Message);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("uid")]
    [InlineData("resourceVersion")]
    public void RollbackAndUninstallRequireReviewedStorageIdentity(string field)
    {
        var original = Release();
        Assert.Equal("1", Change(original, "rollback", 1).Str("revision"));
        Assert.Equal("3", Change(original, "uninstall").Str("expectedRevision"));
        Assert.Throws<InvalidDataException>(() => Change(original, "rollback", 0));
        Assert.Throws<InvalidDataException>(() => Change(original, "install"));
        original["reviewedRelease"]![field] = "";
        Assert.Throws<InvalidDataException>(() => Change(original, "uninstall"));
    }

    [Fact]
    public void RenderedDiffReportsChangesWithoutLeakingValues()
    {
        JsonObject Doc(string kind, string name, string value) => new()
        {
            ["apiVersion"] = "v1", ["kind"] = kind, ["metadata"] = new JsonObject { ["name"] = name },
            ["data"] = new JsonObject { ["test"] = value }
        };
        var before = new JsonArray(Doc("Secret", "a", "old-value"), Doc("Service", "b", ""));
        var after = new JsonArray(Doc("Secret", "a", "new-value"), Doc("ConfigMap", "c", ""));
        string diff = Changes(before, after, "atlas");
        Assert.Contains("Change   core / Secret / atlas / a", diff);
        Assert.Contains("Remove   core / Service / atlas / b", diff);
        Assert.Contains("Create   core / ConfigMap / atlas / c", diff);
        Assert.DoesNotContain("old-value", diff);
        Assert.DoesNotContain("new-value", diff);
        Assert.Equal("No rendered resource changes.", Changes(before, before, "atlas"));
        after.Add(Doc("Secret", "a", "duplicate"));
        Assert.Throws<InvalidDataException>(() => Changes(before, after, "atlas"));
    }

    [Fact]
    public void GroupedResourcesRetainExplicitNamespaceAndOverlongReviewsStop()
    {
        var rendered = new JsonArray();
        for (var i = 0; i < 2000; i++)
        {
            rendered.Add(new JsonObject
            {
                ["apiVersion"] = "apps/v1", ["kind"] = "Deployment",
                ["metadata"] = new JsonObject { ["name"] = $"widget-{i}", ["namespace"] = "target" }
            });
            if (i == 0) Assert.Contains("apps / Deployment / target / widget-0", Changes([], rendered, "default"));
        }
        Assert.Throws<InvalidDataException>(() => Changes([], rendered, "default"));
    }

    [Fact]
    public void ControllersUseDifferentInventoryFormats()
    {
        var resource = JsonNode.Parse("""
          {"status":{"resources":[{},{"name":"api","kind":"Service"}],
            "inventory":{"entries":[{"id":"invalid"},{"id":"atlas_worker_apps_Deployment","v":"v1"}]}}}
          """)!.AsObject();
        Assert.Equal("api", Assert.Single(Inventory(resource, true)).Str("name"));
        var flux = Assert.Single(Inventory(resource, false));
        Assert.Equal("Deployment", flux.Str("kind"));
        Assert.Equal("atlas", flux.Str("namespace"));
        Assert.Equal("apps", flux.Str("group"));
        Assert.Equal("worker", flux.Str("name"));
        Assert.Equal("v1", flux.Str("version"));
        Assert.Empty(Inventory(new(), true));
        Assert.Empty(Inventory(new(), false));
    }

    [Fact]
    public void ControllerActionsCannotCrossGroupsOrLoseReviewBinding()
    {
        var target = new JsonObject
        {
            ["group"] = "argoproj.io", ["resource"] = "applications", ["uid"] = "a", ["resourceVersion"] = "2"
        };
        var change = GitChange(target, "sync", "r4");
        Assert.Equal("r4", change.Str("targetRevision"));
        Assert.Null(target["targetRevision"]);
        Assert.Equal("a", change.Str("uid"));
        Assert.Throws<InvalidDataException>(() => GitChange(target, "suspend"));
        Assert.Throws<InvalidDataException>(() => GitChange(target, "refresh", "r4"));
        target["group"] = "source.toolkit.fluxcd.io";
        target["resource"] = "gitrepositories";
        Assert.Equal("2", GitChange(target, "reconcile").Str("resourceVersion"));
        Assert.Equal("unsuspend", GitChange(target, "unsuspend").Str("action"));
        Assert.Throws<InvalidDataException>(() => GitChange(target, "sync"));
        target["uid"] = "";
        Assert.Throws<InvalidDataException>(() => GitChange(target, "suspend"));
    }

    [Theory]
    [InlineData("helm.toolkit.fluxcd.io", "helmreleases")]
    [InlineData("kustomize.toolkit.fluxcd.io", "kustomizations")]
    [InlineData("source.toolkit.fluxcd.io", "buckets")]
    [InlineData("source.toolkit.fluxcd.io", "ocirepositories")]
    public void FluxOnlyOperatesOnVersionedResourcesOfTheExpectedKind(string group, string resource)
    {
        var target = new JsonObject { ["group"] = group, ["resource"] = resource, ["uid"] = "a" };
        Assert.Throws<InvalidDataException>(() => GitChange(target, "reconcile"));
        target["resourceVersion"] = "7";
        Assert.Equal("7", GitChange(target, "reconcile").Str("resourceVersion"));
        target["resource"] = "unknown";
        Assert.Throws<InvalidDataException>(() => GitChange(target, "reconcile"));
    }
}
