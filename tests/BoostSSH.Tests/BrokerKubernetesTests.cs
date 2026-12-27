using System.Text;
using System.Text.Json;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class BrokerKubernetesTests
{
    private static QueryProgress Progress(Action<string>? report = null) =>
        new(report ?? (_ => { }), (_, _) => throw new InvalidOperationException("Unexpected download."));

    private const string Yaml = """
        clusters:
        - name: cluster
          cluster: {server: 'https://cluster.example.invalid', certificate-authority-data: Q0E=}
        users:
        - name: test
          user: {token: fixture-token, client-key-data: S0VZ, client-certificate-data: Q0VSVA==}
        contexts:
        - name: dev
          context: {cluster: cluster, user: test, namespace: testing}
        """;

    private sealed class Fixture : IDisposable
    {
        private readonly ProfileFixture profile = new();
        private readonly PipePair pair = new();
        private readonly CredentialBroker broker;
        internal readonly BrokerChannel Channel;
        internal readonly BrokerKubernetes Window;
        internal Account Account => broker.Account;
        internal Fixture(RunQuery execute)
        {
            broker = new(profile.Store) { OpenKubernetes = () => new(profile.Folder, execute) };
            broker.Attach(new(pair.A));
            Channel = new(pair.B);
            Channel.Listen((_, _) => throw new InvalidOperationException());
            Window = new(Channel);
        }

        internal KubeEdit Import()
        {
            var view = Window.Import(Encoding.UTF8.GetBytes(Yaml));
            Assert.Equal("https://cluster.example.invalid", view.Selected.Server);
            return new(view.Id, "Test", view.Context, view.Namespace, view.Pin);
        }

        public void Dispose()
        {
            Channel.Dispose();
            broker.Dispose();
            pair.Dispose();
            profile.Dispose();
        }
    }

    [Fact]
    public void KubernetesUsesThePersonalGroupCatalogAndDoesNotPublishClusterConfiguration()
    {
        using var contract = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ConnectionGroups.json")));
        using var f = new Fixture((_, _, _, _, _) => Task.FromResult("unused"));
        foreach (var group in contract.RootElement.GetProperty("groups").EnumerateArray())
            f.Account.Edit(s => s.Upsert(new SyncedGroup(group.GetProperty("id").GetString()!, group.GetProperty("name").GetString()!)));
        foreach (var row in contract.RootElement.GetProperty("names").EnumerateArray())
            Assert.Equal(row.GetProperty("key").GetString(), ConnectionGroupNames.Key(row.GetProperty("input").GetString()!));
        var available = f.Window.Groups();
        string production = available.Single(g => g.Name == "Production").Id;
        string observability = available.Single(g => g.Name == "Observability").Id;
        var edit = f.Import() with { GroupIds = [production], NewGroupNames = [" production ", "Observability"] };
        var saved = Assert.Single(f.Window.Save(edit));
        Assert.Equal(new[] { production, observability }.Order(), saved.GroupIds.Order());
        Assert.Equal(2, f.Account.State.Groups.Count);
        Assert.Empty(f.Account.State.Connections);
        Assert.DoesNotContain("fixture-token", Encoding.UTF8.GetString(f.Account.State.Export()));
        var missing = edit with { GroupIds = [Guid.NewGuid().ToString()], NewGroupNames = [] };
        Assert.Throws<InvalidOperationException>(() => f.Window.Save(missing));
        Assert.Equal(saved.GroupIds, Assert.Single(f.Window.List()).GroupIds);
        f.Account.Edit(s => s.Upsert(new SyncedGroup(production, "Renamed")));
        Assert.Equal("Renamed", f.Window.Groups().Single(g => g.Id == production).Name);
        Assert.Contains(production, Assert.Single(f.Window.List()).GroupIds);
        // Apply a remote group tombstone through the production snapshot writer.
        f.Account.Edit(s => s.Snapshot.Write("ConnectionGroup:" + production, null, Guid.NewGuid().ToString()));
        Assert.DoesNotContain(production, Assert.Single(f.Window.List()).GroupIds);
        f.Account.Edit(s => s.Upsert(new SyncedGroup(production, "Recreated")));
        Assert.DoesNotContain(production, Assert.Single(f.Window.List()).GroupIds);
    }

    [Fact]
    public async Task NamedPipeReturnsOnlyProfileMetadataAndRedactsEchoedSecrets()
    {
        using var f = new Fixture((_, profile, _, _, _) =>
        {
            Assert.Equal("fixture-token", profile.Selected.Token);
            Assert.Equal("S0VZ", profile.Selected.Key);
            return Task.FromResult("pod-1 fixture-token S0VZ KEY Q0VSVA== Q0E=");
        });
        var edit = f.Import();
        Assert.Empty(f.Window.List());
        Assert.Equal(edit.Id, Assert.Single(f.Window.Save(edit)).Id);
        f.Window.Close();
        var raw = JsonSerializer.Serialize(f.Channel.Call<JsonElement>("kube.list"));
        Assert.Contains("cluster.example.invalid", raw);
        foreach (string value in new[] { "fixture-token", "S0VZ", "Q0VSVA==", "Q0E=", "Config", "Key", "Token" })
            Assert.DoesNotContain(value, raw);
        var saved = Assert.Single(f.Window.Save(edit with { Name = "Renamed" }));
        Assert.Equal("Renamed", saved.Name);
        Assert.Throws<InvalidOperationException>(() => f.Window.Save(edit with { Context = "other" }));
        var output = await f.Window.RunAsync(edit, new(Operation.Pods, "testing"), Progress(),
            TestContext.Current.CancellationToken);
        Assert.Equal("pod-1 [redacted] [redacted] [redacted] [redacted] [redacted]", output);
        Assert.Empty(f.Window.Remove(edit.Id));
        Assert.Throws<InvalidOperationException>(() => f.Window.Save(edit));
        var draft = f.Import();
        f.Window.Close();
        Assert.Throws<InvalidOperationException>(() => f.Window.Save(draft));
        Assert.Throws<InvalidOperationException>(() => f.Channel.Call<bool>("kube.unknown"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheActiveQueryCanAcceptTheDisplayedTool(bool allow)
    {
        var tool = new ToolDownload("kubectl", "1.38.0", "dl.k8s.io");
        using var f = new Fixture(async (_, _, _, progress, token) =>
        {
            if (!await progress.ConfirmDownload(tool, token)) throw new OperationCanceledException(token);
            return "ok";
        });
        var edit = f.Import();
        var prompts = 0;
        var progress = new QueryProgress(_ => { }, (pending, _) =>
        {
            Assert.Equal(tool, pending);
            Assert.False(f.Channel.Call<bool>("kube.download", new KubeDecision(Guid.NewGuid(), true)));
            prompts++;
            return Task.FromResult(allow);
        });
        var running = f.Window.RunAsync(edit, new(Operation.Pods, "testing"), progress, TestContext.Current.CancellationToken);
        if (allow) Assert.Equal("ok", await running);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(1, prompts);
        Assert.False(f.Channel.Call<bool>("kube.download", new KubeDecision(Guid.NewGuid(), true)));
    }

    [Fact]
    public async Task BrokerCancellationDismissesPendingConsentWithoutDownloading()
    {
        var prompted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var f = new Fixture(async (_, _, _, progress, token) =>
        {
            await progress.ConfirmDownload(new("Helm", "4.3.3", "get.helm.sh"), token);
            throw new InvalidOperationException("Unexpected approval.");
        });
        var edit = f.Import();
        var test = TestContext.Current.CancellationToken;
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new QueryProgress(_ => { }, async (_, token) =>
        {
            prompted.SetResult();
            using var registration = token.Register(() => dismissed.TrySetResult());
            await dismissed.Task.WaitAsync(test);
            return false;
        });
        var running = f.Window.RunAsync(edit, new(Operation.HelmReleases, "testing"), progress, test);
        await prompted.Task.WaitAsync(TimeSpan.FromSeconds(4), test);
        f.Window.Close();
        await dismissed.Task.WaitAsync(TimeSpan.FromSeconds(4), test);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task DevicePolicyFailureCrossesThePipeWithoutNativeErrorText()
    {
        using var f = new Fixture((_, _, _, _, _) => throw new ToolUnavailableException());
        var edit = f.Import();
        var error = await Assert.ThrowsAsync<ToolUnavailableException>(() => f.Window.RunAsync(edit,
            new(Operation.Pods, "testing"), Progress(), TestContext.Current.CancellationToken));
        Assert.Contains("device restrictions", error.Message);
    }

    [Fact]
    public async Task CancellationAndProgressFollowOnlyTheActiveQuery()
    {
        using var f = new Fixture(async (_, _, _, progress, token) =>
        {
            progress.Report("working");
            await Task.Delay(Timeout.Infinite, token);
            return "";
        });
        var edit = f.Import();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var status = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = f.Window.RunAsync(edit, new(Operation.Pods, "testing"),
            Progress(message => status.TrySetResult(message)), stop.Token);
        Assert.Equal("working", await status.Task.WaitAsync(stop.Token));
        Assert.Throws<InvalidOperationException>(() => f.Window.Save(edit));
        Assert.True(f.Channel.Call<bool>("kube.cancel", Guid.NewGuid()));
        Assert.False(running.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            running.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        Assert.Single(f.Window.Save(edit));
    }

    [Fact]
    public async Task LosingTheWindowCancelsRequestsAndDropsTheDraft()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var f = new Fixture(async (_, _, _, _, token) =>
        {
            started.SetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return "";
        });
        var edit = f.Import();
        var test = TestContext.Current.CancellationToken;
        var running = f.Window.RunAsync(edit, new(Operation.Pods, "testing"), Progress(), test);
        var stop = await started.Task.WaitAsync(TimeSpan.FromSeconds(3), test);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = stop.Register(() => cancelled.TrySetResult());
        f.Channel.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(3), test));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), test);
    }

    [Fact]
    public async Task InvalidTargetsAndToolErrorsCannotRevealCredentials()
    {
        int runs = 0;
        using var f = new Fixture((_, _, _, _, _) =>
        {
            runs++;
            throw new InvalidOperationException("fixture-token");
        });
        var edit = f.Import();
        var invalid = Assert.Throws<InvalidDataException>(() =>
            f.Window.Import(Encoding.UTF8.GetBytes("fixture-token: [")));
        Assert.DoesNotContain("fixture-token", invalid.Message);
        Assert.Throws<InvalidOperationException>(() => f.Window.Save(edit with { Name = " " }));
        Assert.Throws<InvalidOperationException>(() => f.Window.Save(edit with { Pin = "invalid" }));
        Task<string> Run(Query command) => f.Window.RunAsync(edit, command, Progress(),
            TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new(Operation.Nodes, "wrong")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new(Operation.Logs, "testing", "--bad")));
        Assert.Equal(0, runs);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new(Operation.Pods, "testing")));
        Assert.Equal(1, runs);
        Assert.DoesNotContain("fixture-token", error.Message);
    }
}
