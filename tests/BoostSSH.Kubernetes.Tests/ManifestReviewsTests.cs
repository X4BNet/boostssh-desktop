using System.Text.Json.Nodes;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public class ManifestReviewsTests
{
    [Theory]
    [InlineData("apply")]
    [InlineData("edit")]
    public void EachSuccessfulPreviewAuthorizesOnlyTheExactReviewedWriteOnce(string operation)
    {
        var reviews = new ManifestReviews();
        var draft = new JsonObject { ["uid"] = "a", ["resourceVersion"] = "1", ["dryRun"] = true, ["manifest"] = "kind: Pod" };
        var response = JsonNode.Parse("""
            [{"name":"demo","target":"pods/demo","reference":{"name":"demo","uid":"a","resource":"pods"},
              "before":{"metadata":{"uid":"a","resourceVersion":"2"}},"object":{"spec":{}}}]
            """)!;
        var request = ClusterChanges.Review(operation, draft, response).Request;
        Assert.Throws<InvalidDataException>(() => reviews.Consume(operation, request));
        reviews.Record(operation, draft, response);
        foreach (var field in new[] { "manifest", "namespace", "uid", "expected", "forceTargets", "resourceVersion" })
        {
            var changed = request.Copy();
            changed[field] = "other";
            Assert.Throws<InvalidDataException>(() => reviews.Consume(operation, changed));
        }
        reviews.Consume(operation, JsonNode.Parse(request.ToJsonString())!.AsObject());
        Assert.Throws<InvalidDataException>(() => reviews.Consume(operation, request));
        reviews.Record(operation, draft, response);
        reviews.Clear();
        Assert.Throws<InvalidDataException>(() => reviews.Consume(operation, request));
        if (operation != "apply") return;
        response[0]!["ownershipConflicts"] = new JsonArray("spec");
        reviews.Record(operation, draft, response);
        Assert.Throws<InvalidDataException>(() => reviews.Consume(operation, request));
    }
}
