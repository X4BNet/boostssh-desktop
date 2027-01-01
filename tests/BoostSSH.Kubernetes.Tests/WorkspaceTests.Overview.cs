using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Health = BoostSSH.Kubernetes.OverviewHealth;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class WorkspaceTests
{
    [Fact]
    public void CountsSeparatePodReadinessFromCompletedAndFailedJobs()
    {
        var section = JsonNode.Parse("""
            {"metadata":{"continue":"next"},"items":[
              {"status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}]}},
              {"status":{"phase":"Running","conditions":[{"type":"Ready","status":"False"}]}},
              {"status":{"phase":"Succeeded"}},{"status":{"phase":"Failed"}}]}
            """);
        var pods = Health.Read("pods", section);
        Assert.Equal("4+", pods.Count);
        Assert.Contains("1 of 2 active pods ready", pods.Summary);
        Assert.Contains("2 to review", pods.Summary);
        Assert.True(pods.Review);
        Assert.False(pods.Complete);
        Assert.Equal("Unavailable", Health.Read("nodes", null).Summary);
        Assert.False(Health.Read("pods", JsonNode.Parse("""{"unavailable":"denied","items":[]}""")).Complete);
        Assert.Equal("No results yet · Partial",
            Health.Read("pods", JsonNode.Parse("""{"overview":{"complete":false},"items":[]}""")).Summary);
    }

    [Theory]
    [InlineData("daemonsets", """{"status":{"desiredNumberScheduled":0,"numberMisscheduled":1}}""", "1 to review")]
    [InlineData("daemonsets", """{"status":{"desiredNumberScheduled":0,"numberMisscheduled":0}}""", "1 inactive")]
    [InlineData("daemonsets", """{"status":{}}""", "1 to review")]
    [InlineData("deployments", """{"metadata":{"generation":6},"spec":{"replicas":0},"status":{"observedGeneration":5}}""", "1 to review")]
    [InlineData("deployments", """{"metadata":{"generation":2147483648},"status":{"observedGeneration":1,"availableReplicas":1}}""", "1 to review")]
    [InlineData("deployments", """{"spec":{"replicas":0}}""", "1 inactive")]
    [InlineData("deployments", """{"metadata":{"generation":5},"status":{"observedGeneration":4,"availableReplicas":1}}""", "1 to review")]
    [InlineData("deployments", """{"spec":{"replicas":2},"status":{"availableReplicas":2}}""", "1 ready")]
    [InlineData("statefulsets", """{"spec":{"replicas":3},"status":{"readyReplicas":3}}""", "1 ready")]
    [InlineData("daemonsets", """{"status":{"desiredNumberScheduled":2,"numberAvailable":2,"numberMisscheduled":1}}""", "1 to review")]
    [InlineData("daemonsets", """{"status":{"desiredNumberScheduled":1,"numberAvailable":1}}""", "1 ready")]
    [InlineData("nodes", """{"status":{"conditions":[{"type":"DiskPressure","status":"True"}]}}""", "1 to review")]
    public void ReadinessFollowsTheResourceKind(string kind, string json, string expected)
    {
        var health = Health.Read(kind, new JsonObject { ["items"] = new JsonArray(JsonNode.Parse(json)) });
        Assert.True(health.Complete);
        Assert.Contains(expected, health.Summary);
    }

    [Fact]
    public void MetricsKeepUnknownUnitsAndConvertRawSamplesForDisplay()
    {
        Assert.Equal("—", Health.Quantity(""));
        Assert.Equal("512Ki", Health.Quantity("512Ki"));
        Assert.EndsWith(" MiB", Health.Quantity("2048Ki"));
        Assert.Equal("5m", Health.Quantity("5000u"));
        Assert.Equal("3m", Health.Quantity("3000000n"));
        Assert.Equal("<0.1m", Health.Quantity("1234n"));
        Assert.Equal("unknown", Health.Quantity("unknown"));
        Assert.Equal("0m", Health.Quantity("0u"));
    }

    [AvaloniaFact]
    public void WarningsOpenTheOriginalUidAndSummariesRespectScope()
    {
        var api = new Cluster();
        var window = new KubeWorkspaceWindow(new(api, Guid.NewGuid()),
            new(Guid.NewGuid(), "Testing", "qa", "alpha", "Auto"), "api", "Direct", artwork: new Border { Width = 30 });
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            api.Reply = m => m.Operation == "overview" ? new("result", JsonNode.Parse("""
                {"events":{"items":[{"reason":"FailedScheduling","message":"Pending","involvedObject":{
                    "apiVersion":"v1","kind":"Pod","namespace":"alpha","name":"gateway","uid":"id"}}]},
                 "nodes":{"items":[{"metadata":{"name":"node1"},"status":{"allocatable":{"cpu":"2","memory":"4Gi"}}}]},
                 "nodeMetrics":{"items":[{"metadata":{"name":"node1"},"usage":{"cpu":"1m","memory":"4096Ki"}}]}}
                """)) : new("result");
            Click(window, "Refresh");
            api.Reply = null;
            var warning = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("warningRow"));
            Assert.Contains("FailedScheduling", AutomationProperties.GetName(warning));
            warning.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var get = Assert.Single(api.Calls, c => c.Operation == "get");
            Assert.Equal("id", get.Args.Str("uid"));
            Assert.Equal("alpha", get.Args.Str("namespace"));
            Assert.Single(window.OwnedWindows).Close();
            var pods = Find<Button>(window, "Summary.pods");
            pods.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var list = api.Calls.First(c => c.Operation == "list");
            Assert.Equal("pods", list.Args.Str("resource"));
            Assert.Equal("alpha", list.Args.Str("namespace"));
            Click(window, "Overview");
            Click(window, "Open metrics");
            Assert.Contains(api.Calls, c => c.Operation == "prometheus");
        }
        finally { window.Close(); }
    }
}
