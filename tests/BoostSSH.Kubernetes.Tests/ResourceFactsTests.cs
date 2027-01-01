using System.Text.Json.Nodes;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class ResourceFactsTests
{
    [Fact]
    public void PodReadinessCountsApplicationContainersButRestartsIncludeEveryGroup()
    {
        var pod = JsonNode.Parse("""
            {"kind":"Pod","spec":{"containers":[{},{}]},"status":{
              "containerStatuses":[{"ready":true,"restartCount":2},{"ready":false,"restartCount":1}],
              "initContainerStatuses":[{"ready":true,"restartCount":3}],
              "ephemeralContainerStatuses":[{"restartCount":4}]}}
            """)!;
        Assert.Equal("1/2", ResourceFacts.Ready(pod));
        Assert.Equal(10, ResourceFacts.Restarts(pod));
        pod["status"] = new JsonObject();
        Assert.Equal("0/2", ResourceFacts.Ready(pod));
        Assert.Null(ResourceFacts.Restarts(pod));
    }

    [Theory]
    [InlineData("""{"kind":"Pod"}""", "—")]
    [InlineData("""{"kind":"DaemonSet","status":{"numberReady":2,"desiredNumberScheduled":5}}""", "2/5")]
    [InlineData("""{"spec":{"replicas":3},"status":{"readyReplicas":1}}""", "1/3")]
    [InlineData("""{"spec":{"replicas":0}}""", "0/0")]
    [InlineData("""{"spec":{"replicas":null}}""", "0/1")]
    [InlineData("""{"spec":{"containers":[{}]}}""", "0/1")]
    [InlineData("[]", "—")]
    public void ReadinessUsesTheResourceSpecificDenominator(string input, string expected) =>
        Assert.Equal(expected, ResourceFacts.Ready(JsonNode.Parse(input)!));

    [Fact]
    public void RestartCountDistinguishesZeroFromMissingAndOverflow()
    {
        Assert.Null(ResourceFacts.Restarts(new JsonObject()));
        Assert.Equal(0, ResourceFacts.Restarts(JsonNode.Parse("""
            {"status":{"containerStatuses":[{"restartCount":0}]}}
            """)!));
        Assert.Null(ResourceFacts.Restarts(JsonNode.Parse("""
            {"status":{"containerStatuses":[{"restartCount":2147483647},{"restartCount":1}]}}
            """)!));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"restartCount":-1}""")]
    [InlineData("""{"restartCount":2147483648}""")]
    public void IncompleteRestartTotalsAreUnavailable(string missing)
    {
        var pod = JsonNode.Parse("""{"status":{"containerStatuses":[{"restartCount":2}]}}""")!;
        pod["status"]!["containerStatuses"]!.AsArray().Add(JsonNode.Parse(missing));
        Assert.Null(ResourceFacts.Restarts(pod));
    }

    [Fact]
    public void MetricsSumEachPodResourceIndependentlyWithoutMutatingTheResponse()
    {
        var pod = JsonNode.Parse("""
            {"containers":[{"usage":{"cpu":"125m","memory":"1Gi"}},{"usage":{"cpu":"375000000n","memory":"512Mi"}}]}
            """)!;
        var original = pod.DeepClone();
        Assert.Equal(.5, ResourceFacts.Usage(pod, "cpu"));
        Assert.Equal(1536d * 1024 * 1024, ResourceFacts.Usage(pod, "memory"));
        Assert.True(JsonNode.DeepEquals(original, pod));
        Assert.Null(ResourceFacts.Usage(pod, "unsupported"));
        pod["containers"]![1]!["usage"]!["cpu"] = null;
        Assert.Null(ResourceFacts.Usage(pod, "cpu"));
        Assert.NotNull(ResourceFacts.Usage(pod, "memory"));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1n", 1e-9)]
    [InlineData("1u", 1e-6)]
    [InlineData("1m", 1e-3)]
    [InlineData("+.25", .25)]
    [InlineData("1e-3", .001)]
    [InlineData("1k", 1e3)]
    [InlineData("1K", 1e3)]
    [InlineData("1M", 1e6)]
    [InlineData("1G", 1e9)]
    [InlineData("1T", 1e12)]
    [InlineData("1P", 1e15)]
    [InlineData("1E", 1e18)]
    [InlineData("1Ki", 1024)]
    [InlineData("1Mi", 1048576)]
    [InlineData("1Gi", 1073741824)]
    [InlineData("1Ti", 1099511627776d)]
    [InlineData("1Pi", 1125899906842624d)]
    [InlineData("1Ei", 1152921504606846976d)]
    public void NodeQuantitiesUseKubernetesDecimalAndBinaryUnits(string input, double expected)
    {
        var sample = new JsonObject { ["usage"] = new JsonObject { ["memory"] = input } };
        Assert.Equal(expected, ResourceFacts.Usage(sample, "memory"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"containers":[]}""")]
    [InlineData("""{"containers":[null]}""")]
    [InlineData("""{"containers":[{"usage":{"cpu":"1e308"}},{"usage":{"cpu":"1e308"}}]}""")]
    [InlineData("""{"usage":{"cpu":"1e308Ki"}}""")]
    [InlineData("""{"usage":{"cpu":"-1"}}""")]
    [InlineData("""{"usage":{"cpu":"NaN"}}""")]
    [InlineData("""{"usage":{"cpu":"3.0cores"}}""")]
    [InlineData("""{"usage":{"cpu":"1,3"}}""")]
    [InlineData("""{"usage":{"cpu":" 1"}}""")]
    public void InvalidSamplesNeverProduceANumericResult(string input) =>
        Assert.Null(ResourceFacts.Usage(JsonNode.Parse(input), "cpu"));
}
