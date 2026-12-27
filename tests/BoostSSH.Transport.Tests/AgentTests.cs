using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BoostSSH.Transport.Tests;

public sealed partial class SshShellTests
{
    private sealed class SyntheticSigner : IForwardedAgent, IDisposable
    {
        private readonly RSA key = RSA.Create();
        public readonly byte[] PublicKey;
        public int Lists, Signatures;

        public SyntheticSigner(string pem)
        {
            key.ImportFromPem(pem);
            var rsa = key.ExportParameters(false);
            PublicKey = [..Field("ssh-rsa"u8), ..Field(rsa.Exponent), ..Field([0, ..rsa.Modulus!])];
        }

        public void Dispose() => key.Dispose();

        public Task<byte[]> ReplyAsync(byte[] request, CancellationToken token)
        {
            if (request is [11])
            {
                Lists++;
                return Task.FromResult<byte[]>([12, 0, 0, 0, 1, ..Field(PublicKey), ..Field("test"u8)]);
            }
            Signatures++;
            SshShell.ValidateLoginRequest(request, "test", PublicKey);
            int offset = 1 + 4 + PublicKey.Length;
            var payload = request.AsSpan(offset + 4, BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(offset)));
            int flags = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(request.Length - 4));
            Assert.True(flags is 2 or 4);
            var signature = key.SignData(payload, flags == 4 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            byte[] signed = [..Field(flags == 4 ? "rsa-sha2-512"u8 : "rsa-sha2-256"u8), ..Field(signature)];
            return Task.FromResult<byte[]>([14, ..Field(signed)]);
        }
    }

    private static byte[] Field(ReadOnlySpan<byte> value)
    {
        byte[] result = new byte[value.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(result, value.Length);
        value.CopyTo(result.AsSpan(4));
        return result;
    }

    private sealed class DelegateAgent(Func<byte[], CancellationToken, Task<byte[]>> reply) : IForwardedAgent
    {
        public Task<byte[]> ReplyAsync(byte[] packet, CancellationToken token) => reply(packet, token);
    }

    private static SshOptions WithAgents(LoopbackServer server, IForwardedAgent? login = null,
        IForwardedAgent? forward = null) => new("127.0.0.1", server.Peer.Port, "test")
    {
        LoginAgent = login, ForwardedAgent = forward, Timeout = TimeSpan.FromSeconds(7)
    };

    [Fact]
    public void StockLibsshRequiresTheClientChannelDispatcherAndAgentEntryPoints()
    {
        Assert.True(SshShell.SupportsAgentForwarding);
        Assert.True(LibSsh.HasAgentCallbacks(_ => true));
        foreach (string missing in new[] { "ssh_execute_message_callbacks", "ssh_channel_request_auth_agent",
                     "ssh_set_callbacks", "ssh_set_channel_callbacks", "ssh_event_new", "ssh_event_add_session",
                     "ssh_event_dopoll", "ssh_event_free" })
            Assert.False(LibSsh.HasAgentCallbacks(symbol => symbol != missing));
    }

    [Fact]
    public async Task ForwardedAgentIsOnlyAvailableOnTheFinalTerminalBehindAJump()
    {
        using var jump = await LoopbackServer.StartAsync("jump-agent");
        var unexpected = new DelegateAgent((_, _) => throw new InvalidOperationException("Jump used agent."));
        using var signer = new SyntheticSigner(jump.Peer.PrivateKey);
        var options = new SshOptions("fixture.local", 9001, "test")
        {
            JumpHosts = [new(WithAgents(jump, forward: unexpected), new Prompts())],
            ForwardedAgent = signer, Timeout = TimeSpan.FromSeconds(7)
        };
        await using var shell = await SshShell.ConnectAsync(options, new Prompts());
        await ExpectAsync(shell, "denied\nauthenticated\n"u8.ToArray());
        Assert.Equal(1, signer.Lists);
        Assert.Equal(1, signer.Signatures);
    }

    [Fact]
    public async Task MoshBootstrapCannotRequestOrUseAForwardedAgent()
    {
        using var fixture = await LoopbackServer.StartAsync("mosh");
        var unexpected = new DelegateAgent((_, _) => throw new InvalidOperationException("Mosh used agent."));
        using var launch = await SshShell.BootstrapMoshAsync(WithAgents(fixture, forward: unexpected), new Prompts());
        Assert.Equal("127.0.0.1 60001", launch.Arguments);
    }

    [Theory]
    [InlineData("agent-login")]
    [InlineData("two")]
    public async Task PrivateAgentAuthenticatesOneKeyAndPreservesSecondFactors(string mode)
    {
        using var fixture = await LoopbackServer.StartAsync(mode);
        using var signer = new SyntheticSigner(fixture.Peer.PrivateKey);
        var prompts = new Prompts();
        await using var shell = await SshShell.ConnectAsync(WithAgents(fixture, signer), prompts);
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        Assert.Equal(1, signer.Lists);
        Assert.Equal(1, signer.Signatures);
        Assert.Equal(mode == "two" ? ["verify", "password"] : ["verify"], prompts.Calls);
    }

    [Fact]
    public async Task LoginAgentIsNeverReachedBeforeTrustAndCannotFallBackToAnotherCredential()
    {
        int calls = 0;
        var agent = new DelegateAgent((_, _) => { ++calls; return Task.FromResult<byte[]>([5]); });
        using var untrusted = await LoopbackServer.StartAsync("agent-login");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SshShell.ConnectAsync(WithAgents(untrusted, agent), new Prompts { Decision = HostKeyDecision.Cancel }));
        Assert.Equal(0, calls);
        using var fixture = await LoopbackServer.StartAsync("two");
        var prompts = new Prompts();
        await Assert.ThrowsAsync<InvalidDataException>(() => SshShell.ConnectAsync(WithAgents(fixture, agent), prompts));
        Assert.Equal(1, calls);
        Assert.Equal(["verify"], prompts.Calls);
    }

    [Fact]
    public async Task RejectedLoginKeyNeverRequestsASignatureOrReusesThePassword()
    {
        using var fixture = await LoopbackServer.StartAsync("two");
        using var otherKey = RSA.Create(2048);
        using var signer = new SyntheticSigner(otherKey.ExportRSAPrivateKeyPem());
        var prompts = new Prompts();
        await Assert.ThrowsAsync<IOException>(() => SshShell.ConnectAsync(WithAgents(fixture, signer), prompts));
        Assert.Equal(1, signer.Lists);
        Assert.Equal(0, signer.Signatures);
        Assert.Equal(["verify"], prompts.Calls);
    }

    [Fact]
    public async Task LoginAgentInterruptsBlockedLibsshOnCancellation()
    {
        using var fixture = await LoopbackServer.StartAsync("agent-login");
        using var cancel = new CancellationTokenSource();
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new DelegateAgent((_, _) =>
        {
            called.SetResult();
            return new TaskCompletionSource<byte[]>().Task;
        });
        var connection = SshShell.ConnectAsync(WithAgents(fixture, agent), new Prompts(), cancel.Token);
        await called.Task.WaitAsync(TimeSpan.FromSeconds(6));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task ForwardedAgentBoundsChannelCountAndMalformedRequestsWithoutAffectingShell()
    {
        using var fixture = await LoopbackServer.StartAsync("agent");
        int calls = 0;
        var agent = new DelegateAgent((_, _) => { ++calls; return Task.FromResult<byte[]>([]); });
        await using var shell = await SshShell.ConnectAsync(WithAgents(fixture, forward: agent), new Prompts());
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        foreach (var command in new[] { "agent-large", "agent-short", "agent-query" })
        {
            await shell.WriteAsync(System.Text.Encoding.ASCII.GetBytes(command));
            await ExpectAsync(shell, "closed\n"u8.ToArray());
        }
        Assert.Equal(1, calls);
        await shell.WriteAsync("agent-limit"u8.ToArray());
        await ExpectAsync(shell, "denied after 8\n"u8.ToArray());
        await shell.WriteAsync("echo"u8.ToArray());
        await ExpectAsync(shell, "echo"u8.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAgentCannotLeakAnOutstandingReplyWhileTerminalIsIdle(bool unread)
    {
        using var fixture = await LoopbackServer.StartAsync("agent");
        var waiting = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new DelegateAgent((packet, token) =>
        {
            Assert.Equal([11], packet);
            waiting.SetResult(token);
            return new TaskCompletionSource<byte[]>().Task;
        });
        await using var shell = await SshShell.ConnectAsync(WithAgents(fixture, forward: agent), new Prompts());
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        await shell.WriteAsync(unread ? "agent-buffered"u8.ToArray() : "agent-query"u8.ToArray());
        // No shell reader during the query. A readiness event must still dispatch it.
        CancellationToken brokerToken = await waiting.Task.WaitAsync(TimeSpan.FromSeconds(6));
        shell.StopAgentForwarding();
        if (unread) await ExpectAsync(shell, "unread\n"u8.ToArray());
        await ExpectAsync(shell, "closed\n"u8.ToArray());
        Assert.True(brokerToken.IsCancellationRequested);
    }

    [Fact]
    public async Task LinuxPeerLossRevokesPendingAgentRequestWithoutATerminalReader()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = await LoopbackServer.StartAsync("agent");
        var pending = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new DelegateAgent(async (packet, token) =>
        {
            Assert.Equal([11], packet);
            pending.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [5];
        });
        await using var shell = await SshShell.ConnectAsync(WithAgents(fixture, forward: agent), new Prompts());
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        await shell.WriteAsync("agent-query"u8.ToArray());
        var authorization = await pending.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.False(authorization.IsCancellationRequested);
        // No SSH channel EOF, terminal read, or explicit StopAgentForwarding.
        // The Linux socket watch alone must revoke the outstanding broker request.
        fixture.Disconnect();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.Delay(Timeout.InfiniteTimeSpan, authorization).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void LoginAgentRequiresAnExclusiveKeyAndChecksEveryField()
    {
        var signer = new DelegateAgent((_, _) => Task.FromResult<byte[]>([5]));
        Assert.Throws<ArgumentException>(() =>
            new SshOptions("x", 22, "test") { PrivateKey = "data", LoginAgent = signer }.Validate());
        Assert.Throws<ArgumentException>(() =>
            new SshOptions("x", 22, "test") { PrivateKeyPath = "file", LoginAgent = signer }.Validate());
        new SshOptions("x", 22, "test") { LoginAgent = signer }.Validate();
        Assert.Equal(262144, SshShell.AgentPacketSize(262144));
        Assert.Throws<InvalidDataException>(() => SshShell.AgentPacketSize(0));
        Assert.Throws<InvalidDataException>(() => SshShell.AgentPacketSize(262145));
        SshShell.ValidateLoginQuery([11]);
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginQuery([]));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginQuery([11, 0]));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginQuery([13]));
        byte[] label = Field("example"u8);
        byte[] key = [..Field("ssh-ed25519"u8), ..Field(new byte[32])];
        byte[] reply = [12, 0, 0, 0, 1, ..Field(key), ..label];
        Assert.Equal(key, SshShell.ReadLoginIdentity(reply));
        foreach (byte[] invalid in new byte[][] {
            [], [5], [12, 0, 0, 0, 2], [12, 0, 0, 0, 1, ..Field([]), ..label],
            [..reply, 0], reply[..^1], [12, 0, 0, 0, 1, 255, 255, 255, 254] })
            Assert.Throws<InvalidDataException>(() => SshShell.ReadLoginIdentity(invalid));

        byte[] data = [..Field(new byte[32]), 50, ..Field("test"u8), ..Field("ssh-connection"u8),
            ..Field("publickey"u8), 1, ..Field("ssh-ed25519"u8), ..Field(key)];
        byte[] Request(byte[] payload) => [13, ..Field(key), ..Field(payload), 0, 0, 0, 0];
        byte[] sign = Request(data);
        SshShell.ValidateLoginRequest(sign, "test", key);
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(sign, "other", key));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(sign, "test", [0]));
        foreach (int i in new[] { 36, 49, 67, 72, 76, 86, data.Length - 1 })
        {
            byte[] changed = [..data];
            changed[i] ^= 1;
            Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(Request(changed), "test", key));
        }
        foreach (byte[] invalid in new byte[][] {
            [], [11], [13, 1], [..sign, 0], sign[..^1], Request([..Field([])]),
            Request([..Field(new byte[32])]), Request(data[..76]),
            Request([..Field(new byte[65])]), Request([..data, 0]),
            Request([..data[..77], ..Field([]), ..Field(key)]) })
            Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(invalid, "test", key));
        foreach (byte flag in new byte[] { 1, 2, 4 })
        {
            sign[^1] = flag;
            Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(sign, "test", key));
        }
    }

    [Fact]
    public async Task ForwardedAgentAuthenticatesNestedSessionOnlyUntilRevoked()
    {
        using var fixture = await LoopbackServer.StartAsync("agent");
        using var signer = new SyntheticSigner(fixture.Peer.PrivateKey);
        var prompts = new Prompts();
        await using var shell = await SshShell.ConnectAsync(WithAgents(fixture, forward: signer), prompts);
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        Assert.Equal(["verify", "password"], prompts.Calls);
        Assert.Equal(0, signer.Lists);
        await shell.WriteAsync("agent-info"u8.ToArray());
        await ExpectAsync(shell, "before pty\n"u8.ToArray());
        await shell.WriteAsync("agent-login"u8.ToArray());
        await ExpectAsync(shell, "authenticated\n"u8.ToArray());
        Assert.Equal(1, signer.Lists);
        Assert.Equal(1, signer.Signatures);
        shell.StopAgentForwarding();
        await shell.WriteAsync("agent-open"u8.ToArray());
        await ExpectAsync(shell, "denied\n"u8.ToArray());
        await using var sftp = await shell.OpenSftpAsync();
        await shell.WriteAsync("echo"u8.ToArray());
        await ExpectAsync(shell, "echo"u8.ToArray());
    }

    [Fact]
    public async Task ConcurrentTerminalsKeepTheirForwardedIdentitiesAndRevocationSeparate()
    {
        using var first = await LoopbackServer.StartAsync("agent");
        using var second = await LoopbackServer.StartAsync("agent");
        using var a = new SyntheticSigner(first.Peer.PrivateKey);
        using var b = new SyntheticSigner(second.Peer.PrivateKey);
        await using var left = await SshShell.ConnectAsync(WithAgents(first, forward: a), new Prompts());
        await using var right = await SshShell.ConnectAsync(WithAgents(second, forward: b), new Prompts());
        await ExpectAsync(left, "xterm-256color 80x24\n"u8.ToArray());
        await ExpectAsync(right, "xterm-256color 80x24\n"u8.ToArray());
        left.StopAgentForwarding();
        await left.WriteAsync("agent-open"u8.ToArray());
        await right.WriteAsync("agent-login"u8.ToArray());
        await ExpectAsync(left, "denied\n"u8.ToArray());
        await ExpectAsync(right, "authenticated\n"u8.ToArray());
        Assert.Equal(0, a.Lists);
        Assert.Equal(1, b.Signatures);
    }

    [Fact]
    public async Task OffRefusesUnsolicitedAgentChannel()
    {
        using var fixture = await LoopbackServer.StartAsync("agent");
        await using var shell = await SshShell.ConnectAsync(fixture.Options(), new Prompts());
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        await shell.WriteAsync("agent-info"u8.ToArray());
        await ExpectAsync(shell, "off\n"u8.ToArray());
        await shell.WriteAsync("agent-open"u8.ToArray());
        await ExpectAsync(shell, "denied\n"u8.ToArray());
        shell.StopAgentForwarding();
    }

    [Fact]
    public async Task AgentForwardingEndsWithTerminalEofAndKeepsTheFileTransport()
    {
        using var fixture = await LoopbackServer.StartAsync("agent");
        var agent = new DelegateAgent((_, _) => throw new InvalidOperationException());
        await using var shell = await SshShell.ConnectAsync(WithAgents(fixture, forward: agent), new Prompts());
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        await using var files = await shell.OpenSftpAsync();
        await shell.WriteAsync("agent-eof"u8.ToArray());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        Assert.Equal(0, await shell.ReadAsync(new byte[1], timeout.Token));
        // The server publishes the result only after the unsolicited open is refused.
        while (true)
        {
            var entries = await files.ListAsync("/", timeout.Token);
            if (entries.Any(x => x.Name == "denied")) break;
            await Task.Delay(40, timeout.Token);
        }
    }

    [Fact]
    public void HostboundLoginRequiresTheVerifiedServerKeyAndAnExactBoundRequest()
    {
        byte[] key = [..Field("ssh-ed25519"u8), ..Field(new byte[32])];
        byte[] server = [..Field("ssh-ed25519"u8), ..Field(Enumerable.Repeat((byte)1, 32).ToArray())];
        string verified = Convert.ToBase64String(server);
        byte[] Request(ReadOnlySpan<byte> method, ReadOnlySpan<byte> host, string user = "test")
        {
            byte[] data = [..Field(new byte[32]), 50, ..Field(System.Text.Encoding.UTF8.GetBytes(user)),
                ..Field("ssh-connection"u8), ..Field(method), 1, ..Field("ssh-ed25519"u8), ..Field(key), ..host];
            return [13, ..Field(key), ..Field(data), 0, 0, 0, 0];
        }
        byte[] valid = Request("publickey-hostbound-v00@openssh.com"u8, Field(server));
        SshShell.ValidateLoginRequest(valid, "test", key, verified);
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(valid, "test", key));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(valid, "test", key, ""));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(valid, "other", key, verified));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(valid, "test", [0], verified));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(valid, "test", key, Convert.ToBase64String(key)));
        foreach (byte[] invalid in new byte[][]
        {
            Request("publickey-hostbound-v00@openssh.com"u8, []),
            Request("publickey-hostbound-v00@openssh.com"u8, Field([])),
            Request("publickey-hostbound-v00@openssh.com"u8, Field(key)),
            Request("publickey-hostbound-v00@openssh.com"u8, [..Field(server), 0]),
            Request("publickey-hostbound-v00@openssh.com"u8, Field(server)[..^1]),
            Request("publickey-hostbound-v99@openssh.com"u8, Field(server)),
            Request("publickey"u8, Field(server)),
            [..valid, 0], valid[..^1]
        })
            Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(invalid, "test", key, verified));
        SshShell.ValidateLoginRequest(Request("publickey"u8, []), "test", key, verified);
    }

    [Fact]
    public void LoginAgentRejectsDowngradedAndMismatchedRsaSignatures()
    {
        byte[] key = [..Field("ssh-rsa"u8), ..Field([1, 0, 1]), ..Field(new byte[257])];
        byte[] Signature(byte flag, ReadOnlySpan<byte> signatureType)
        {
            byte[] data = [..Field(new byte[64]), 50, ..Field("test"u8), ..Field("ssh-connection"u8),
                ..Field("publickey"u8), 1, ..Field(signatureType), ..Field(key)];
            return [13, ..Field(key), ..Field(data), 0, 0, 0, flag];
        }
        SshShell.ValidateLoginRequest(Signature(2, "rsa-sha2-256"u8), "test", key);
        SshShell.ValidateLoginRequest(Signature(4, "rsa-sha2-512"u8), "test", key);
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(Signature(2, "rsa-sha2-512"u8), "test", key));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(Signature(4, "rsa-sha2-256"u8), "test", key));
        Assert.Throws<InvalidDataException>(() => SshShell.ValidateLoginRequest(Signature(0, "ssh-rsa"u8), "test", key));
    }
}
