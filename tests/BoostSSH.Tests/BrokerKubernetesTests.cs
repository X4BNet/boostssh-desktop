using System.Text;
using System.Text.Json;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class BrokerKubernetesTests
{
    internal static string PackagedEngine()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo != null && !File.Exists(Path.Combine(repo.FullName, "BoostSSH.sln"))) repo = repo.Parent;
        var engine = Environment.GetEnvironmentVariable("BOOSTSSH_TEST_KUBE_HOST") ??
            Path.Combine(repo?.FullName ?? AppContext.BaseDirectory, "artifacts/kubernetes",
                System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
                "boostssh-kube-engine-1.37" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        Assert.SkipUnless(File.Exists(engine), "Publish the Kubernetes engine to exercise the workspace broker.");
        return engine;
    }

    private static QueryProgress Progress(Action<string>? report = null) =>
        new(report ?? (_ => { }));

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
        internal Fixture(RunQuery execute, string? engine = null, Func<string, CancellationToken, Task>? verify = null)
        {
            broker = engine == null
                ? new(profile.Store) { OpenKubernetes = () => new(profile.Folder, execute),
                    CheckWorkspaceClient = verify ?? InstalledTools.VerifyKubectlAsync }
                : new(profile.Store) { OpenKubernetes = () => new(profile.Folder, execute),
                    CheckWorkspaceClient = verify ?? ((_, _) => Task.CompletedTask),
                    WorkspaceImage = release => release.Minor == 37 ? File.OpenRead(engine) : throw new FileNotFoundException() };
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
    public void BrokerManagesLocalProtectionAndClearsAllProfileInputs()
    {
        using var f = new Fixture((_, _, _, _, _) => throw new Exception());
        var setup = new ClusterSetup(new ClusterContext("demo", "dev", "https://cluster.example", null,
            "synthetic-private", null, null));
        var request = JsonSerializer.SerializeToUtf8Bytes(setup);
        var view = f.Window.Create(request);
        Assert.All(request, b => Assert.Equal(0, b));
        Assert.DoesNotContain("synthetic-private", JsonSerializer.Serialize(view));
        var invalid = JsonSerializer.SerializeToUtf8Bytes(setup with { Replace = Guid.NewGuid() });
        Assert.Throws<InvalidDataException>(() => f.Window.Create(invalid));
        Assert.All(invalid, b => Assert.Equal(0, b));
        var next = f.Window.Create(JsonSerializer.SerializeToUtf8Bytes(setup with { Replace = view.Id, Generation = view.Generation }));
        Assert.NotEqual(view.Generation, next.Generation);
        var phrase = "synthetic sample phrase"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => f.Window.Protect(next.Id, view.Generation, phrase));
        Assert.All(phrase, b => Assert.Equal(0, b));
        var correct = "synthetic sample phrase"u8.ToArray();
        f.Window.Protect(next.Id, next.Generation, correct);
        Assert.All(correct, b => Assert.Equal(0, b));
        f.Window.Close();
        Assert.True(Assert.Single(f.Window.List()).Locked);
        var wrong = "different phrase"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => f.Window.Unlock(next.Id, wrong));
        Assert.All(wrong, b => Assert.Equal(0, b));
        var unlock = "synthetic sample phrase"u8.ToArray();
        var active = f.Window.Unlock(next.Id, unlock);
        Assert.False(active.Locked);
        Assert.All(unlock, b => Assert.Equal(0, b));
        f.Window.Protect(active.Id, active.Generation, []);
        f.Window.Close();
        Assert.False(Assert.Single(f.Window.List()).Locked);
    }

    [Fact]
    public async Task WorkspaceSessionChecksClientBeforeIssuingPrivateHandle()
    {
        using var f = new Fixture((_, _, _, _, _) => throw new Exception(), "unused",
            (_, _) => throw new ToolUnavailableException("Please install kubectl on PATH.",
                new(InstalledTool.Kubectl, ToolFailureReason.NotFound)));
        var edit = f.Import();
        var error = await Assert.ThrowsAsync<ToolUnavailableException>(() => f.Window.ConnectAsync(edit, TestContext.Current.CancellationToken));
        Assert.Equal(new(InstalledTool.Kubectl, ToolFailureReason.NotFound), error.Failure);
        Assert.Contains("kubectl", error.Message);
        Assert.DoesNotContain("fixture-token", error.Message);
    }

    [Theory]
    [InlineData((int)ToolFailureReason.NotFound)]
    [InlineData((int)ToolFailureReason.CannotStart)]
    [InlineData((int)ToolFailureReason.InvalidClient)]
    [InlineData((int)ToolFailureReason.TimedOut)]
    public async Task ClientOnlyCheckPreservesFailureClassificationWithoutAProfileOrCluster(int reason)
    {
        var failure = new ToolFailure(InstalledTool.Kubectl, (ToolFailureReason)reason);
        int checks = 0;
        using var f = new Fixture((_, _, _, _, _) => throw new Exception("Must not query a cluster"), "unused",
            (root, _) =>
            {
                checks++;
                Assert.False(File.Exists(Path.Combine(root, "config")));
                throw new ToolUnavailableException("Check the kubectl installation.", failure);
            });
        var error = await Assert.ThrowsAsync<ToolUnavailableException>(() =>
            f.Window.CheckKubectlAsync(TestContext.Current.CancellationToken));
        Assert.Equal(failure, error.Failure);
        Assert.Equal("Check the kubectl installation.", error.Message);
        Assert.Equal(1, checks);
        Assert.Empty(f.Window.List());
    }

    [Fact]
    public async Task ClientOnlyCheckCanSucceedAfterInstallationAndSanitizesUnexpectedErrors()
    {
        int checks = 0;
        using var f = new Fixture((_, _, _, _, _) => throw new Exception("Must not query a cluster"), "unused",
            (_, _) => ++checks switch
            {
                1 => throw new ToolUnavailableException("Install kubectl.", new(InstalledTool.Kubectl, ToolFailureReason.NotFound)),
                2 => Task.CompletedTask,
                _ => throw new IOException("private local path")
            });
        await Assert.ThrowsAsync<ToolUnavailableException>(() => f.Window.CheckKubectlAsync(TestContext.Current.CancellationToken));
        await f.Window.CheckKubectlAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Window.CheckKubectlAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain("private local path", error.Message);
    }

    [Fact]
    public async Task ClientOnlyCheckCancellationReachesTheBrokerAndReleasesTheNextCheck()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        using var f = new Fixture((_, _, _, _, _) => throw new Exception(), "unused", async (_, token) =>
        {
            if (++checks > 1) return;
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var check = f.Window.CheckKubectlAsync(stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        await f.Window.CheckKubectlAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, checks);
    }

    [Fact]
    public async Task WorkspaceBrokerOwnsEngineRevokesHandleOnProfileRemovalAndRejectsControlInjection()
    {
        var engine = PackagedEngine();
        using var f = new Fixture((_, _, _, _, _) => throw new Exception(), engine);
        const string yaml = """
            clusters:
            - name: fixture
              cluster: {server: 'https://127.0.0.1:1'}
            contexts:
            - name: offline
              context: {cluster: fixture, user: tester}
            users:
            - name: tester
              user: {token: synthetic-private}
            """;
        var profile = f.Window.Import(Encoding.UTF8.GetBytes(yaml));
        var edit = new KubeEdit(profile.Id, "Test", profile.Context, "alpha", "1.37");
        var token = TestContext.Current.CancellationToken;
        f.Window.Save(edit);
        Assert.Empty(f.Window.Routes());
        var bad = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Window.ConnectAsync(edit with { SshConnectionId = "removed" }, token));
        Assert.Contains("SSH", bad.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Window.ConnectAsync(edit with { Pin = "1.35" }, token));
        var session = await f.Window.ConnectAsync(edit, token);
        Assert.NotEqual(Guid.Empty, session);
        var client = new WorkspaceClient(f.Window, session);
        f.Window.Close();
        var details = await client.Call("info", new(), token);
        Assert.Equal("v0.37.4", details.Str("k8s.io/client-go"));
        Assert.DoesNotContain("synthetic-private", details!.ToJsonString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.Call("open", new(), token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.Call("parse", new(), token));
        await client.Preferences(new() { ["pinned"] = "pods" }, token);
        Assert.Equal("pods", (await client.Preferences(null, token)).Str("pinned"));
        await client.DisposeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.Call("info", new(), token));
        await using var next = new WorkspaceClient(f.Window, await f.Window.ConnectAsync(edit, token));
        Assert.Equal("pods", (await next.Preferences(null, token)).Str("pinned"));
        f.Window.Remove(edit.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.Call("info", new(), token));
    }

    [Fact]
    public void KubernetesUsesThePersonalGroupCatalogAndSyncsPrivately()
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
        var duplicate = f.Window.Duplicate(saved.Id, saved.Generation);
        Assert.NotEqual(saved.Id, duplicate.Id);
        Assert.Equal(saved.GroupIds, duplicate.GroupIds);
        Assert.DoesNotContain("fixture-token", JsonSerializer.Serialize(duplicate));
        Assert.Single(f.Window.List());
        Assert.Equal(new[] { production, observability }.Order(), saved.GroupIds.Order());
        Assert.Equal(2, f.Account.State.Groups.Count);
        Assert.Empty(f.Account.State.Connections);
        Assert.Contains("fixture-token", Encoding.UTF8.GetString(f.Account.State.Export()));
        Assert.DoesNotContain("fixture-token", Encoding.UTF8.GetString(f.Account.State.WindowProjection().Export()));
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
        var beforeRename = Assert.Single(f.Window.List());
        var saved = Assert.Single(f.Window.Save(edit with { Name = "Renamed" }));
        Assert.Throws<InvalidOperationException>(() => f.Window.Remove(beforeRename));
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

    [Fact]
    public async Task MissingClientInstructionsCrossTheControlPipeAndFormerDownloadRequestIsRejected()
    {
        using var f = new Fixture((_, _, _, _, _) =>
            throw new ToolUnavailableException("Install kubectl on PATH and restart BoostSSH."));
        var edit = f.Import();
        var error = await Assert.ThrowsAsync<ToolUnavailableException>(() => f.Window.RunAsync(edit,
            new(Operation.Pods, "testing"), Progress(), TestContext.Current.CancellationToken));
        Assert.Contains("kubectl on PATH", error.Message);
        Assert.Throws<InvalidOperationException>(() => f.Channel.Call<bool>("kube.download"));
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
