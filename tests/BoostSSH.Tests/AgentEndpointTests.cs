using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using BoostSSH.Sync;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH.Tests;

public sealed class AgentEndpointTests
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;
    private static string Name() => "BoostSSH.AgentTest." + Guid.NewGuid().ToString("N");

    private static AgentCodec NewAgent() =>
        AgentCodec.Create([AgentCodecTests.Identity], _ => AgentCodecTests.Identity);

    private static Task<byte[]> Empty(AgentPeer _, byte[] request, CancellationToken token) =>
        Task.FromResult<byte[]>(request is [11] ? [12, 0, 0, 0, 0] : [5]);

    private async Task<NamedPipeClientStream> Connect(AgentEndpoint endpoint)
    {
        var stream = new NamedPipeClientStream(".", endpoint.Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await stream.ConnectAsync(5000, ct);
        return stream;
    }

    [Fact]
    public async Task ListSignAndRevokeOnTheSamePipe()
    {
        if (!OperatingSystem.IsWindows()) return;
        var key = AgentCodecTests.Identity;
        bool revoke = false;
        var agent = AgentCodec.Create([key], _ => revoke ? null : key);
        using var marker = new MemoryStream();
        AgentPeer? captured = null;
        int count = 0;
        using var endpoint = new AgentEndpoint(false, (peer, request, _) =>
        {
            captured ??= peer;
            Assert.Same(captured, peer);
            Assert.True(peer.IsAlive);
            Assert.Equal(Environment.ProcessId, peer.Pid);
            Assert.True(peer.Created > 0);
            Assert.False(peer.Wsl);
            Assert.Null(peer.WslInfo);
            peer.Cache ??= marker;
            count++;
            return Task.FromResult(agent.Reply(request));
        }, Name());
        Assert.NotEqual(AgentEndpoint.PipeName(true), AgentEndpoint.PipeName(false));
        Assert.Equal(@"\\.\pipe\" + endpoint.Name, endpoint.Path);
        try
        {
            using var client = await Connect(endpoint);
            foreach (var frame in new byte[][] { [27], [11], AgentCodecTests.Request(agent.Keys.Single().Blob, 2) })
            {
                await AgentEndpoint.Write(client, frame, ct);
                byte[] response = await AgentEndpoint.Read(client, AgentCodec.Limit, ct);
                Assert.Equal(frame[0] switch { 27 => 28, 11 => 12, _ => 14 }, response[0]);
            }
            revoke = true;
            await AgentEndpoint.Write(client, AgentCodecTests.Request(agent.Keys.Single().Blob, 2), ct);
            Assert.Equal(new byte[] { 5 }, await AgentEndpoint.Read(client, 1, ct));
        }
        finally
        {
            endpoint.Dispose();
            await endpoint.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        Assert.Equal(4, count);
        Assert.False(marker.CanRead);
        Assert.False(captured!.IsAlive);
    }

    [Fact]
    public async Task RejectMutationAndBadFramingWithoutAffectingOtherClients()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new AgentEndpoint(false, Empty));
            return;
        }
        using var badHandle = new SafeProcessHandle();
        Assert.Throws<UnauthorizedAccessException>(() => AgentPeer.Open(badHandle, 0, false, null));
        foreach (string invalid in new[] { "openssh-ssh-agent", "BoostSSH.bad/path", @"BoostSSH.bad\path" })
            Assert.Throws<ArgumentException>(() => new AgentEndpoint(false, Empty, invalid));
        using var endpoint = new AgentEndpoint(false, Empty, Name());
        Assert.Throws<System.ComponentModel.Win32Exception>(() => new AgentEndpoint(false, Empty, endpoint.Name));
        using (var broken = await Connect(endpoint))
        {
            await broken.WriteAsync(new byte[] { 0, 4, 0, 1 }, ct);
            Assert.Equal(0, await broken.ReadAsync(new byte[1], ct));
        }
        using var client = await Connect(endpoint);
        foreach (byte b in new byte[] { 0, 0, 0, 1, 17 }) await client.WriteAsync(new[] { b }, ct);
        Assert.Equal(new byte[] { 5 }, await AgentEndpoint.Read(client, 1, ct));
        await AgentEndpoint.Write(client, [11], ct);
        Assert.Equal(new byte[] { 12, 0, 0, 0, 0 }, await AgentEndpoint.Read(client, 5, ct));
        endpoint.Dispose();
        await endpoint.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        using var fresh = new AgentEndpoint(false, Empty, endpoint.Name);
    }

    [Fact]
    public async Task StopReleasesConnectionsAndCancelsPendingDecisions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var endpoint = new AgentEndpoint(false, async (peer, bytes, token) =>
        {
            started.SetResult(true);
            await Task.Delay(Timeout.Infinite, token);
            return new byte[] { 5 };
        }, Name());
        using var client = await Connect(endpoint);
        await AgentEndpoint.Write(client, [11], ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        endpoint.Dispose();
        await endpoint.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, await client.ReadAsync(new byte[1], ct));
    }

    [Fact]
    public async Task AdmissionIsBoundedAndTheQueueDrains()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var endpoint = new AgentEndpoint(false, Empty, Name());
        var clients = new List<NamedPipeClientStream>();
        try
        {
            for (int i = 0; i < 17; i++)
            {
                var c = await Connect(endpoint);
                clients.Add(c);
                await AgentEndpoint.Write(c, [11], ct);
                if (i == 16) clients[0].Dispose();
                Assert.Equal(new byte[] { 12, 0, 0, 0, 0 }, await AgentEndpoint.Read(c, 5, ct));
            }
        }
        finally { foreach (var client in clients) client.Dispose(); }
        endpoint.Dispose();
        await endpoint.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task ShortOversizedAndTruncatedMessages()
    {
        foreach (byte[] invalid in new byte[][] { [0, 0, 0, 0], [0, 4, 0, 1], [255, 255, 255, 255] })
            await Assert.ThrowsAsync<InvalidDataException>(() => AgentEndpoint.Read(new MemoryStream(invalid), AgentCodec.Limit, ct));
        await Assert.ThrowsAsync<EndOfStreamException>(() => AgentEndpoint.Read(new MemoryStream([0, 0, 0, 2, 1]), 4, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => AgentEndpoint.Write(Stream.Null, [], ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => AgentEndpoint.Write(Stream.Null, new byte[AgentCodec.Limit + 1], ct));
    }

    [Fact]
    public async Task NativeOpenSshListsOnlyTheExplicitPublicKey()
    {
        if (!OperatingSystem.IsWindows()) return;
        string client = Path.Combine(Environment.SystemDirectory, @"OpenSSH\ssh-add.exe");
        if (!File.Exists(client) || Directory.GetFiles(@"\\.\pipe\", "openssh-ssh-agent").Length != 0) return;
        var agent = NewAgent();
        int pid = 0;
        using var endpoint = new AgentEndpoint(false, (peer, frame, _) =>
        {
            pid = peer.Pid;
            return Task.FromResult(agent.Reply(frame));
        }, Name());
        var start = new ProcessStartInfo(client)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "-L" }
        };
        start.Environment["SSH_AUTH_SOCK"] = endpoint.Path;
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
        Assert.Equal(process.Id, pid);
        Assert.Equal(0, process.ExitCode);
        var body = await process.StandardOutput.ReadToEndAsync(ct);
        Assert.StartsWith("ssh-rsa " + Convert.ToBase64String(agent.Keys[0].Blob), body);
        Assert.DoesNotContain("PRIVATE", body);
    }

    [Fact]
    public void AliasesNeverWritePrivateKeysOrInheritForwarding()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("BoostSSH aliases ");
        try
        {
            var key = AgentCodecTests.Identity;
            var agent = NewAgent();
            var one = new SyncedConnection("build", "Build_host.A", "build.test", 2222, key.Username, IdentityId: key.Id);
            var two = one with { Name = "", Host = "2001:db8::42" };
            foreach (bool wsl in new[] { false, true })
            {
                string path = AgentEndpoint.Export(directory.FullName,
                    [one, two, one with { ViaId = "jump" }, one with { IdentityId = null }, one with { Protocol = "mosh" },
                        one with { IdentityId = "missing" }], agent, wsl);
                var config = File.ReadAllText(path);
                Assert.Contains("Host Build_host.A\n  HostName build.test\n  User test\n  Port 2222\n", config);
                Assert.Contains("Host 2001-db8--42", config);
                Assert.Contains("IdentitiesOnly yes", config);
                Assert.Contains("ForwardAgent no", config);
                Assert.Contains(wsl ? "IdentityAgent SSH_AUTH_SOCK" : AgentEndpoint.PipeName(false), config);
                Assert.DoesNotContain("PRIVATE", config);
                Assert.DoesNotContain(key.Password, config);
                var file = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.pub"));
                Assert.Equal("ssh-rsa " + Convert.ToBase64String(agent.Keys[0].Blob) + "\n", File.ReadAllText(file));
            }
            foreach (var bad in new[] { one with { Host = "" }, one with { Host = "a\nProxyCommand x" },
                         one with { Username = "-a" }, one with { Username = "x%h" }, one with { Port = 0 },
                         one with { Port = 65536 }, one with { Name = "..." + new string('x', 130) }, one with { Name = "!" } })
                Assert.Throws<InvalidOperationException>(() => AgentEndpoint.Export(directory.FullName, [bad], agent));
            Assert.Throws<InvalidOperationException>(() => AgentEndpoint.Export(directory.FullName, [], agent));
            Assert.Throws<InvalidOperationException>(() => AgentEndpoint.Export(directory.FullName, [one, one], agent));
            Assert.Throws<IOException>(() => AgentEndpoint.Export(Path.Combine(directory.FullName, "$danger"), [one], agent));
            Assert.Throws<IOException>(() => AgentEndpoint.Export(Path.Combine(directory.FullName, "unsafe\npath"), [one], agent));
            Assert.Throws<IOException>(() => AgentEndpoint.Export(@"\\example.invalid\not-local", [one], agent));
        }
        finally { directory.Delete(true); }
    }
}
