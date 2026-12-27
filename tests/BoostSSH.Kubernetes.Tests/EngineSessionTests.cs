using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

// Only the console cases change the process PATH. Keep the entire fixture
// isolated and restore the original value even when a test fails.
[CollectionDefinition(DisableParallelization = true)]
public sealed class EngineSessionCollection;

[Collection(typeof(EngineSessionCollection))]
public sealed class EngineSessionTests
{
    private static readonly string Image = Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "EngineFixture.exe" : "EngineFixture");
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private static WorkspaceMessage Request(string operation, Guid? id = null, JsonObject? args = null) =>
        new(Guid.Empty, id ?? Guid.NewGuid(), operation, args ?? new());
    private static WorkspaceMessage Pod(string operation) => Request(operation, args: new()
    {
        ["namespace"] = "atlas", ["pod"] = "example", ["container"] = "main", ["uid"] = "pod-id"
    });

    private static async Task<EngineSession> Open(TestFolder folder, LocalProfile? profile = null,
        IDisposable? route = null, string? dial = null)
    {
        using var image = File.OpenRead(Image);
        return await EngineSession.Start(image, folder.Root, profile ?? KubeConfigTests.Profile(), dial, route, Stop);
    }

    [Fact]
    public async Task DetachPreservesOnlyInteractiveStreamsAndBoundPort()
    {
        using var folder = new TestFolder();
        using var session = await Open(folder);
        var watch = Request("watch");
        var terminal = Pod("exec");
        terminal.Args["attach"] = true;
        var forward = Request("forward", args: new()
        {
            ["service"] = "api", ["namespace"] = "atlas", ["uid"] = "service-id", ["remotePort"] = 443
        });
        foreach (var item in new[] { terminal, forward, watch })
            Assert.Equal("open", (await session.Exchange(item, Stop)).Event);
        var pending = Request("watch", args: new() { ["resource"] = "pending" });
        var waiting = session.Exchange(pending, Stop);
        var write = Request("write", pending.Request) with { Data = [1] };
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(write, Stop));
        Assert.Equal(2, session.ActiveStreams.Length);
        session.DisconnectWindow();
        Assert.Equal("error", (await waiting).Event);
        var active = session.ActiveStreams;
        Assert.Contains(new LiveClusterStream(terminal.Request, "exec", "atlas", "example", "pod-id", "main", true, 0), active);
        Assert.Contains(new LiveClusterStream(forward.Request, "forward", "atlas", "api", "service-id", "", false, 4321), active);
        var cancelled = (await session.Exchange(Request("info"), Stop)).Result!.AsArray();
        Assert.Equal(2, cancelled.Count);
        Assert.Contains(cancelled, n => n!.ToString() == watch.Request.ToString());
        Assert.Contains(cancelled, n => n!.ToString() == pending.Request.ToString());
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(Request("next", watch.Request), Stop));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(Request("eof", forward.Request), Stop));
        Assert.Equal("ok", (await session.Exchange(Request("cancel", forward.Request), Stop)).Event);
        Assert.Equal("ok", (await session.Exchange(Request("cancel", forward.Request), Stop)).Event);
        Assert.Equal(terminal.Request, Assert.Single(session.ActiveStreams).Id);
        await session.Exchange(Request("eof", terminal.Request), Stop);
        // Receipt of the following reply implies the previous final frame was parsed.
        await session.Exchange(Request("info"), Stop);
        Assert.Empty(session.ActiveStreams);
        Assert.Equal("finished", (await session.Exchange(Request("next", terminal.Request), Stop)).Result!.ToString());
    }

    [Fact]
    public async Task LatestPlacementSurvivesDesktopRestartOnlyForTheMatchingOpenTerminal()
    {
        using var folder = new TestFolder();
        using var session = await Open(folder);
        var exec = Pod("exec");
        var attach = Pod("exec");
        attach.Args["attach"] = true;
        await session.Exchange(exec, Stop);
        await session.Exchange(attach, Stop);
        var original = new KubePlacement(Guid.NewGuid(), 0, -1920, 0, 864, 540, true);
        var moved = original with { Group = Guid.NewGuid(), Index = 2, X = 800, Y = -240, Width = 928.5, Active = false };
        var layout = Request("layout", exec.Request) with { Placement = original };
        var read = session.Exchange(Request("next", exec.Request), Stop);
        Assert.Equal("ok", (await session.Exchange(layout, Stop)).Event);
        Assert.Equal("ok", (await session.Exchange(layout with { Placement = moved }, Stop)).Event);
        // The fixture rejects unknown operations. The waiting reader must receive
        // only the echo, even if the host moved twice while the PTY was idle.
        await session.Exchange(Request("write", exec.Request) with { Data = [42] }, Stop);
        Assert.Equal(new byte[] { 42 }, (await read).Data);
        session.DisconnectWindow();
        var active = session.ActiveStreams;
        Assert.Equal(moved, active.Single(s => s.Id == exec.Request).Placement);
        Assert.Null(active.Single(s => s.Id == attach.Request).Placement);
        await session.Exchange(layout with { Request = attach.Request }, Stop);
        Assert.Equal(original, session.ActiveStreams.Single(s => s.Attach).Placement);
        await session.Exchange(Request("cancel", exec.Request), Stop);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(layout, Stop));
        await session.Exchange(exec, Stop);
        Assert.Null(session.ActiveStreams.Single(s => s.Id == exec.Request).Placement);
    }

    [Fact]
    public async Task LayoutRejectsNonTerminalsAndInvalidGeometryWithoutLosingThePreviousPlacement()
    {
        using var folder = new TestFolder();
        using var session = await Open(folder);
        var exec = Pod("exec");
        var place = new KubePlacement(Guid.NewGuid(), 1, -200, -100, 880, 520, true);
        var layout = Request("layout", exec.Request) with { Placement = place };
        foreach (string operation in new[] { "forward", "watch", "logs", "upload" })
        {
            var stream = Pod(operation);
            await session.Exchange(stream, Stop);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                session.Exchange(layout with { Request = stream.Request }, Stop));
        }
        await session.Exchange(exec, Stop);
        await session.Exchange(layout, Stop);
        foreach (var invalid in new KubePlacement?[]
        {
            null, place with { Group = Guid.Empty }, place with { Index = -1 }, place with { Index = 4096 },
            place with { X = int.MinValue }, place with { X = int.MaxValue },
            place with { Y = int.MinValue }, place with { Y = int.MaxValue },
            place with { Width = double.NaN }, place with { Width = 0 }, place with { Width = 32769 },
            place with { Height = double.PositiveInfinity }, place with { Height = -1 }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                session.Exchange(layout with { Placement = invalid }, Stop));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.Exchange(layout with { Placement = place with { Index = 3 } }, new(true)));
        Assert.Equal(place, session.ActiveStreams.Single(s => s.Id == exec.Request).Placement);
        await session.Exchange(Request("eof", exec.Request), Stop);
        await session.Exchange(Request("info"), Stop);
        // The exit was received, even though the desktop hasn't drained its last frame.
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(layout, Stop));
        Assert.Null(Assert.Single(session.ActiveStreams).Placement);
    }

    [Fact]
    public async Task StreamValidatesInputAndRejectsConcurrentReadersWithoutLosingData()
    {
        using var folder = new TestFolder();
        using var session = await Open(folder);
        var exec = Pod("exec");
        Assert.Equal("open", (await session.Exchange(exec, Stop)).Event);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(exec, Stop));
        var read = Request("next", exec.Request);
        var resize = Request("resize", exec.Request);
        var write = Request("write", exec.Request);
        foreach (var size in new[] { (0, 20), (1, 0), (4097, 20), (80, 4097) })
            await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(
                resize with { Columns = size.Item1, Rows = size.Item2 }, Stop));
        foreach (var bytes in new byte[]?[] { null, [], new byte[ClusterProtocol.ChunkSize + 1] })
            await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(write with { Data = bytes }, Stop));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        var first = session.Exchange(read, cancelled.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(read, Stop));
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await session.Exchange(resize with { Columns = 1, Rows = 4096 }, Stop);
        Assert.Equal("1x4096", Encoding.UTF8.GetString((await session.Exchange(read, Stop)).Data!));
        byte[] contents = new byte[ClusterProtocol.ChunkSize];
        contents[^1] = 255;
        await session.Exchange(write with { Data = contents }, Stop);
        Assert.Equal(contents, (await session.Exchange(read, Stop)).Data);
        var last = session.Exchange(read, Stop);
        await session.Exchange(Request("cancel", exec.Request), Stop);
        Assert.Contains("interrupted", (await last).Error);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(read, Stop));
        var upload = Pod("upload");
        await session.Exchange(upload, Stop);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(
            resize with { Request = upload.Request, Columns = 80, Rows = 24 }, Stop));
        await session.Exchange(write with { Request = upload.Request, Data = [7] }, Stop);
        await session.Exchange(Request("eof", upload.Request), Stop);
        Assert.Equal(new byte[] { 7 }, (await session.Exchange(Request("next", upload.Request), Stop)).Data);
        Assert.True((await session.Exchange(Request("next", upload.Request), Stop)).Complete);
    }

    [Fact]
    public async Task CancelReturnsCapacityAndLosingTheWindowFreesAllObservers()
    {
        using var folder = new TestFolder();
        using var session = await Open(folder);
        var watch = Request("watch");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Exchange(watch, new(true)));
        await session.Exchange(watch, Stop);
        for (int i = 1; i < 32; i++)
            Assert.Equal("open", (await session.Exchange(Request("watch"), Stop)).Event);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(Request("info"), Stop));
        await session.Exchange(Request("cancel", watch.Request), Stop);
        Assert.Single((await session.Exchange(Request("info"), Stop)).Result!.AsArray());
        session.DisconnectWindow();
        Assert.Equal(32, (await session.Exchange(Request("info"), Stop)).Result!.AsArray().Count);
        session.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Exchange(watch, Stop));
    }

    [Fact]
    public async Task ResultsRespectByteLimitsAndNeverExposeAuthenticationData()
    {
        using var folder = new TestFolder();
        using var session = await Open(folder);
        async Task<WorkspaceFrame> Format(string text) =>
            await session.Exchange(Request("format", args: new() { ["text"] = text }), Stop);
        Assert.Contains("suppressed", (await Format("server repeated synthetic-token")).Error);
        Assert.Contains("too large", (await Format("multibyte")).Error);
        Assert.Contains("too large", (await Format("oversized")).Error);
        Assert.Equal("expected", (await Format("expected")).Result!.ToString());
        var denied = await session.Exchange(Request("list"), Stop);
        Assert.Contains("denied", denied.Error);
        Assert.DoesNotContain("synthetic-token", denied.Error);
        Assert.Contains("denied", (await session.Exchange(Request("validate"), Stop)).Error);
    }

    private sealed class Route : IDisposable
    {
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Released.TrySetResult();
    }

    private sealed class ClientPath : IDisposable
    {
        private readonly string? original = Environment.GetEnvironmentVariable("PATH");
        private readonly TestFolder bin = new();
        internal ClientPath() => Environment.SetEnvironmentVariable("PATH", bin.Root);
        internal void Install()
        {
            if (OperatingSystem.IsLinux())
                File.CreateSymbolicLink(Path.Combine(bin.Root, "kubectl"), Image);
            else
            {
                File.Copy(Image, Path.Combine(bin.Root, "kubectl.exe"));
                foreach (string suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
                {
                    string name = "EngineFixture" + suffix;
                    File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(bin.Root, name));
                }
            }
        }
        public void Dispose()
        {
            Environment.SetEnvironmentVariable("PATH", original);
            bin.Dispose();
        }
    }

    private static WorkspaceMessage ConsoleRequest(string line = "get pods") =>
        Request("kubectl", args: new() { ["line"] = line, ["namespace"] = "atlas" });

    [Fact]
    public async Task ConsoleValidatesRequestsAndCleansUpPrivateConfig()
    {
        using var folder = new TestFolder();
        using var client = new ClientPath();
        using var session = await Open(folder);
        var command = ConsoleRequest();
        foreach (var bad in new[]
                 {
                     command with { Request = Guid.Empty }, command with { Args = null! },
                     command with { Args = new() }, ConsoleRequest("delete pods")
                 })
            await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(bad, Stop));
        Assert.Contains("PATH", (await session.Exchange(command, Stop)).Error);
        client.Install();
        string text = (await session.Exchange(command, Stop)).Checked().Result!.ToString();
        Assert.Contains("direct [redacted]", text);
        Assert.DoesNotContain("synthetic-token", text);
        Assert.Empty(Directory.EnumerateFiles(folder.Root, "config", SearchOption.AllDirectories));
        Assert.Single(Directory.EnumerateDirectories(folder.Root));
        var profile = KubeConfigTests.Profile() with { SshConnectionId = "route" };
        using var broken = await Open(folder, profile);
        Assert.Contains("could not complete", (await broken.Exchange(command, Stop)).Error);
        var certificate = profile.Selected with { Token = null, Key = "S0VZ", Certificate = "Q0VSVA==" };
        using var routed = await Open(folder, profile with { Config = new([certificate], certificate.Name) },
            dial: "127.0.0.1:1234");
        var routedOutput = (await routed.Exchange(command, Stop)).Checked().Result!.ToString();
        Assert.Contains("routed", routedOutput);
        Assert.DoesNotContain("CERT", routedOutput);
        Assert.DoesNotContain("KEY", routedOutput);
    }

    [Fact]
    public async Task ConsoleRejectsDuplicatesAndReturnsBothSlotsOnCancellation()
    {
        using var folder = new TestFolder();
        using var client = new ClientPath();
        client.Install();
        using var session = await Open(folder);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var first = ConsoleRequest("get waiting");
        var second = ConsoleRequest("get waiting");
        var running = session.Exchange(first, timeout.Token);
        Assert.Contains("could not complete", (await session.Exchange(first, Stop)).Error);
        var waiting = session.Exchange(second, timeout.Token);
        while (Directory.GetFiles(folder.Root, "started", SearchOption.AllDirectories).Length < 2)
        {
            Assert.False(running.IsCompleted || waiting.IsCompleted);
            await Task.Delay(50, timeout.Token);
        }
        var full = await Assert.ThrowsAsync<InvalidDataException>(() => session.Exchange(ConsoleRequest(), Stop));
        Assert.Contains("Two commands", full.Message);
        Assert.Equal("ok", (await session.Exchange(Request("cancel", first.Request), Stop)).Event);
        Assert.Contains("cancelled", (await running).Error);
        Assert.False(waiting.IsCompleted);
        await timeout.CancelAsync();
        Assert.Contains("cancelled", (await waiting).Error);
        Assert.True((await session.Exchange(ConsoleRequest(), Stop)).Checked().Complete);
        Assert.Single(Directory.EnumerateDirectories(folder.Root));
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("bad-chunk")]
    public async Task InvalidEngineFramesTerminateTheSessionAndReleaseTheRoute(string input)
    {
        using var folder = new TestFolder();
        using var route = new Route();
        using var session = await Open(folder, route: route);
        var response = session.Exchange(Request("format", args: new() { ["text"] = input }), Stop);
        await route.Released.Task.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        try { Assert.Equal("error", (await response).Event); }
        catch (OperationCanceledException) { }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Exchange(Request("info"), Stop));
        // The receiver releases the route immediately before deleting the lease.
        // Wait for it to finish before TestFolder removes the parent directory.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (Directory.EnumerateDirectories(folder.Root).Any()) await Task.Delay(10, deadline.Token);
    }

    [Fact]
    public async Task FailedBootstrapDiscardsPrivateWorkingDirectory()
    {
        using var folder = new TestFolder();
        var profile = KubeConfigTests.Profile();
        using var route = new Route();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Open(folder, profile with { Context = "Other" }, route));
        Assert.Contains("TLS", error.Message);
        Assert.DoesNotContain("synthetic-token", error.Message);
        Assert.True(route.Released.Task.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(folder, profile with { Context = "missing" }));
        var invalid = profile.Selected with { Key = "malformed base64" };
        await Assert.ThrowsAsync<FormatException>(() => Open(folder, profile with { Config = new([invalid], invalid.Name) }));
        Assert.Empty(Directory.GetDirectories(folder.Root));
    }

    [Theory]
    [InlineData("FORBIDDEN", "denied")]
    [InlineData("Unauthorized", "Authentication")]
    [InlineData("conflict", "changed")]
    [InlineData("changed", "changed")]
    [InlineData("certificate", "TLS")]
    [InlineData("timeout", "timed out")]
    [InlineData("not found", "not found")]
    [InlineData("cancelled", "cancelled")]
    [InlineData(null, "Kubernetes operation failed")]
    public void PrivateEngineErrorsAreClassified(string? detail, string expected) =>
        Assert.Contains(expected, EngineSession.Describe(detail));

    [Theory]
    [InlineData("apply")]
    [InlineData("edit")]
    public async Task ManifestReviewIsConsumedOnceAndRevokedWhenTheWindowDisconnects(string operation)
    {
        using var folder = new TestFolder();
        using var session = await Open(folder);
        var draft = new JsonObject
        {
            ["uid"] = "app-id", ["resourceVersion"] = "7", ["manifest"] = "replicas: 3", ["dryRun"] = true
        };
        Task<WorkspaceFrame> Send(JsonObject message) => session.Exchange(Request(operation, args: message), Stop);
        await Assert.ThrowsAsync<InvalidDataException>(() => Send(new() { ["uid"] = "app-id", ["resourceVersion"] = "7" }));
        var preview = await Send(draft);
        var approved = ClusterChanges.Review(operation, draft, preview.Result).Request;
        var altered = approved.Copy();
        altered["manifest"] = "replicas: 8";
        await Assert.ThrowsAsync<InvalidDataException>(() => Send(altered));
        Assert.Equal("result", (await Send(approved)).Event);
        await Assert.ThrowsAsync<InvalidDataException>(() => Send(approved));
        await Send(draft);
        session.DisconnectWindow();
        await Assert.ThrowsAsync<InvalidDataException>(() => Send(approved));
    }

    [Fact]
    public async Task RenewalKeepsBothPreviousAndCurrentTokensOutOfResults()
    {
        using var folder = new TestFolder();
        using var session = await Open(folder);
        var profile = KubeConfigTests.Profile();
        string payload = Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() })).TrimEnd('=');
        string fresh = "fixture." + payload + ".fixture";
        var calls = 0;
        session.Renewal = new WorkspaceRenewal(DateTimeOffset.MinValue, null, (_, _) =>
        {
            calls++;
            return Task.FromResult(profile.Selected with { Token = fresh });
        });
        await session.Exchange(Request("info"), Stop);
        Assert.Equal(0, calls);
        await session.Exchange(Request("list"), Stop);
        await session.Exchange(Request("list"), Stop);
        Assert.Equal(1, calls);
        foreach (var value in new[] { fresh, "synthetic-token" })
            Assert.Contains("suppressed", (await session.Exchange(Request("format", args: new() { ["text"] = value }), Stop)).Error);
        using var rejected = await Open(folder);
        rejected.Renewal = new WorkspaceRenewal(DateTimeOffset.MinValue, null, (_, _) =>
            Task.FromResult(profile.Selected with { Token = "rejected." + payload + ".fixture" }));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => rejected.Exchange(Request("list"), Stop));
        Assert.Contains("refresh OpenID", error.Message);
        rejected.Dispose();
        session.Dispose();
        Assert.Empty(Directory.EnumerateDirectories(folder.Root, "run-*"));
    }

    [Fact]
    public async Task ProxyRejectsAnIncompleteOrTooLongHeaderBeforeOpeningTheRoute()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var backend = new TcpListener(IPAddress.Loopback, 0);
        backend.Start();
        var destination = backend.LocalEndpoint.ToString()!;
        Assert.Throws<InvalidDataException>(() => new KubectlRoute(new Uri("http://example.invalid"), destination, token));
        await using var route = new KubectlRoute(new Uri("https://[::1]:6443"), destination, token);
        foreach (int length in new[] { 32, 4096 })
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, new Uri(route.Url).Port, token);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[length], token);
            client.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], token));
            Assert.False(backend.Pending());
        }
    }
}
