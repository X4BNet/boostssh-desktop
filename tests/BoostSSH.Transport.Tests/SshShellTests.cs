using System.Security.Cryptography;
using System.Net;
using System.Net.Sockets;

namespace BoostSSH.Transport.Tests;

public sealed partial class SshShellTests
{
    private sealed class Prompts : ISshPrompts
    {
        public HostKeyDecision Decision = HostKeyDecision.Once;
        public string? Password = "test-päss";
        public string? Passphrase = "test-phrase";
        public SshHostKey? Key;
        public List<string> Calls { get; } = [];

        public Task<HostKeyDecision> VerifyHostKeyAsync(SshHostKey key, CancellationToken token)
        {
            Key = key;
            Calls.Add("verify");
            return Task.FromResult(Decision);
        }

        public Task<string?> GetPasswordAsync(CancellationToken token)
        {
            Calls.Add("password");
            return Task.FromResult(Password);
        }

        public Task<string?> GetKeyPassphraseAsync(string path, CancellationToken token)
        {
            Calls.Add(path);
            return Task.FromResult(Passphrase);
        }

        public Task<string?> GetChallengeAsync(string name, string instruction, string prompt,
            bool echo, CancellationToken token)
        {
            Assert.Equal("Login", name);
            Assert.Equal("Test prompts", instruction);
            Calls.Add(prompt);
            Assert.Equal(prompt == "First", echo);
            return Task.FromResult<string?>(echo ? "one" : "two");
        }
    }

    private static async Task ExpectAsync(SshShell shell, ReadOnlyMemory<byte> expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var output = new byte[expected.Length];
        int offset = 0;
        while (offset < output.Length)
        {
            int count = await shell.ReadAsync(output.AsMemory(offset), timeout.Token);
            Assert.NotEqual(0, count);
            offset += count;
        }
        Assert.Equal(expected.ToArray(), output);
    }

    [Fact]
    public async Task MoshBootstrapsWithVerifiedHostAndDedicatedEnvironment()
    {
        using var fixture = await LoopbackServer.StartAsync("mosh");
        var prompts = new Prompts();
        using var launch = await SshShell.BootstrapMoshAsync(fixture.Options(), prompts);
        Assert.Equal(["verify", "password"], prompts.Calls);
        Assert.True(Path.IsPathFullyQualified(launch.Executable));
        if (OperatingSystem.IsLinux()) Assert.Equal("/usr/bin/mosh-client", launch.Executable);
        else Assert.Equal("mosh-client.exe", Path.GetFileName(launch.Executable));
        Assert.Equal("127.0.0.1 60001", launch.Arguments);
        var environment = launch.CreateEnvironmentBlock();
        string[] entries = new string(environment).Split('\0');
        string[] expected = OperatingSystem.IsLinux()
            ? ["LANG", "MOSH_KEY", "TERM", "", ""]
            : ["LANG", "MOSH_KEY", "SystemRoot", "TERM", "WINDIR", "", ""];
        Assert.Equal(expected, entries.Select(entry => entry.Split('=')[0]));
        Assert.Equal("MOSH_KEY=AAAAAAAAAAAAAAAAAAAAAA", entries[1]);
        Array.Clear(environment);
        launch.Dispose();
        Assert.Throws<ObjectDisposedException>(() => launch.CreateEnvironmentBlock());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledMoshBootstrapDistinguishesDeadlineFromCancellation(bool cancel)
    {
        using var fixture = await LoopbackServer.StartAsync("mosh-stalled");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var options = new SshOptions("127.0.0.1", fixture.Peer.Port, "test") { Timeout = TimeSpan.FromSeconds(2) };
        var start = SshShell.BootstrapMoshAsync(options, new Prompts(), timeout.Token);
        await fixture.ExpectAsync("mosh-stalled", timeout.Token);
        if (cancel)
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        }
        else await Assert.ThrowsAsync<TimeoutException>(() => start);
    }

    [Fact]
    public async Task MoshRejectsUnboundedBootstrapDataBeforeReadingTheKey()
    {
        using var fixture = await LoopbackServer.StartAsync("mosh-overflow");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SshShell.BootstrapMoshAsync(fixture.Options(), new Prompts(), command: "mosh-server new -s -l LANG=en_US.UTF-8"));
    }

    [Fact]
    public void MoshRejectsUntrustedCommandsAndUnknownBinariesBeforeDialling()
    {
        var prompts = new Prompts();
        var host = new SshOptions("invalid", 22, "test");
        Assert.Throws<NotSupportedException>(() => { _ = SshShell.BootstrapMoshAsync(host, prompts, command: "other"); });
        var routed = new SshOptions("private", 22, "test") { JumpHosts = [new(host, prompts)] };
        Assert.Throws<NotSupportedException>(() => { _ = SshShell.BootstrapMoshAsync(routed, prompts); });
        Assert.Throws<InvalidDataException>(() => MoshLaunch.VerifyImage(typeof(SshShell).Assembly.Location, "invalid"));
        Assert.Empty(prompts.Calls);
    }

    [Theory]
    [InlineData("prefix MOSH CONNECT 60001 AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("MOSH CONNECT 1")]
    [InlineData("MOSH CONNECT 000001 token")]
    [InlineData("MOSH CONNECT 65536 token")]
    [InlineData("MOSH CONNECT x token")]
    [InlineData("MOSH CONNECT 0 token")]
    [InlineData("MOSH CONNECT 123 invalid")]
    [InlineData("MOSH CONNECT 123 AAAAAAAAAAAAAAAAAAAAA!")]
    public void MoshDoesNotPassMalformedOrUnrelatedOutputToTheHelper(string reply)
    {
        using var image = MoshLaunch.OpenHelper();
        Assert.Throws<InvalidDataException>(() => MoshLaunch.Parse(image, IPAddress.Loopback, System.Text.Encoding.ASCII.GetBytes(reply)));
    }

    [Fact]
    public async Task JumpAuthenticatesEachHopWithItsOwnKeyAndKeepsPrivateDnsOnServer()
    {
        using var jump = await LoopbackServer.StartAsync("jump");
        var source = new Prompts();
        var target = new Prompts();
        var options = new SshOptions("fixture.local", 9001, "test")
        {
            JumpHosts = [new(jump.Options(), source)],
            Timeout = TimeSpan.FromSeconds(7)
        };
        await using var shell = await SshShell.ConnectAsync(options, target);
        Assert.Equal(["verify", "password"], source.Calls);
        Assert.Equal(["verify", "password"], target.Calls);
        Assert.Equal(jump.Peer.HostKey, source.Key!.Base64);
        Assert.NotEqual(source.Key.Base64, target.Key!.Base64);
        Assert.Equal("fixture.local", target.Key.Host);
        Assert.Equal(9001, target.Key.Port);
        await shell.WriteAsync("jump"u8.ToArray());
        await ExpectAsync(shell, "jump"u8.ToArray());
    }

    [Fact]
    public async Task JumpDoesNotSendTheTargetPasswordUntilTrustIsGranted()
    {
        using var jump = await LoopbackServer.StartAsync("jump");
        var source = new Prompts();
        var target = new Prompts { Decision = HostKeyDecision.Cancel };
        var options = new SshOptions("fixture.local", 9001, "test") { JumpHosts = [new(jump.Options(), source)] };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SshShell.ConnectAsync(options, target));
        Assert.Equal(["verify", "password"], source.Calls);
        Assert.Equal(["verify"], target.Calls);
    }

    [Fact]
    public async Task InternalJumpListenerIgnoresUnrelatedLoopbackConnections()
    {
        using var fixture = await LoopbackServer.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        await using var shell = await SshShell.ConnectAsync(fixture.Options(), new Prompts(), token);
        await using var bridge = new LocalForward(shell, 0, "fixture.local", 9001, token, shell);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, bridge.Port, token);
        Assert.Equal(0, await client.GetStream().ReadAsync(new byte[8], token));
        await shell.DisposeAsync();
        Assert.False(shell.OwnsConnection(bridge.Port));
        Assert.Equal("", SshShell.Text(0));
    }

    [Fact]
    public async Task RejectsNestedAndOverlongJumpPathsBeforeDialling()
    {
        var first = new SshJump(new SshOptions("invalid", 22, "test"), new Prompts());
        var nested = new SshOptions("invalid", 22, "test") { JumpHosts = [first] };
        foreach (SshJump[] hops in new SshJump[][] { Enumerable.Repeat(first, 9).ToArray(), [new(nested, new Prompts())] })
        {
            var options = new SshOptions("invalid", 22, "test") { JumpHosts = hops };
            await Assert.ThrowsAsync<ArgumentException>(() => SshShell.ConnectAsync(options, new Prompts()));
        }
    }

    [Fact]
    public async Task ShellVerifiesBeforeAuthenticationResizesAndPreservesBinaryDataThroughEof()
    {
        using var server = await LoopbackServer.StartAsync();
        var options = new SshOptions("127.0.0.1", server.Peer.Port, "test")
            { Columns = 142, Rows = 38, TerminalType = "xterm", Compression = true };
        var prompts = new Prompts { Decision = HostKeyDecision.Save };
        await using var shell = await SshShell.ConnectAsync(options, prompts);
        Assert.Equal(["verify", "password"], prompts.Calls);
        var fingerprint = Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(server.Peer.HostKey)));
        Assert.Equal(new SshHostKey(options.Host, options.Port, "ssh-rsa", "SHA256:" + fingerprint, server.Peer.HostKey), prompts.Key);
        await ExpectAsync(shell, "xterm 142x38\n"u8.ToArray());
        await shell.ResizeAsync(81, 44);
        await shell.WriteAsync("geometry"u8.ToArray());
        await ExpectAsync(shell, "81x44\n"u8.ToArray());

        byte[] payload = new byte[131113];
        new Random(201).NextBytes(payload);
        await shell.WriteAsync(payload);
        await ExpectAsync(shell, payload);
        await shell.WriteAsync("finish"u8.ToArray());
        await ExpectAsync(shell, "done\n"u8.ToArray());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.Equal(0, await shell.ReadAsync(new byte[1], timeout.Token));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("challenge")]
    [InlineData("key-challenge")]
    [InlineData("two")]
    [InlineData("key")]
    public async Task AuthenticationFollowsServerMethodsAndDoesNotAskForUnneededSecrets(string mode)
    {
        using var server = await LoopbackServer.StartAsync(mode);
        var options = new SshOptions("127.0.0.1", server.Peer.Port, "test")
            { PrivateKey = mode is "key" or "two" or "key-challenge" ? server.Peer.PrivateKey : null };
        var prompts = new Prompts();
        await using var shell = await SshShell.ConnectAsync(options, prompts);
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        string[] expected = mode switch
        {
            "none" => ["verify"],
            "challenge" or "key-challenge" => ["verify", "First", "Second"],
            "two" => ["verify", "password"],
            _ => ["verify", "Saved identity"]
        };
        Assert.Equal(expected, prompts.Calls);
    }

    [Fact]
    public async Task EncryptedKeyFilePromptsWithPath()
    {
        using var server = await LoopbackServer.StartAsync("key");
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, server.Peer.PrivateKey);
            var prompts = new Prompts();
            var options = new SshOptions("127.0.0.1", server.Peer.Port, "test") { PrivateKeyPath = file };
            await using var shell = await SshShell.ConnectAsync(options, prompts);
            Assert.Equal(["verify", file], prompts.Calls);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("reject-host")]
    [InlineData("refuse-password")]
    [InlineData("incorrect-password")]
    [InlineData("invalid-password")]
    [InlineData("key")]
    [InlineData("no-key")]
    [InlineData("no-pty")]
    [InlineData("post-quantum-only")]
    [InlineData("repeat")]
    [InlineData("too-many")]
    public async Task RefusalsAndFailedNegotiationDoNotOpenATerminal(string mode)
    {
        using var server = await LoopbackServer.StartAsync(mode == "no-key" ? "key" : mode);
        var prompts = new Prompts
        {
            Decision = mode == "reject-host" ? HostKeyDecision.Cancel : HostKeyDecision.Once,
            Password = mode switch
            {
                "refuse-password" => null,
                "incorrect-password" => "wrong",
                "invalid-password" => "has\0null",
                _ => "test-päss"
            },
            Passphrase = "wrong"
        };
        var options = new SshOptions("127.0.0.1", server.Peer.Port, "test")
        {
            PrivateKey = mode == "key" ? server.Peer.PrivateKey : null,
            RequirePostQuantum = mode == "post-quantum-only",
            Timeout = TimeSpan.FromSeconds(5)
        };
        Task<SshShell> operation = SshShell.ConnectAsync(options, prompts);
        if (mode is "refuse-password" or "reject-host")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        else if (mode == "invalid-password")
            await Assert.ThrowsAsync<ArgumentException>(() => operation);
        else
            await Assert.ThrowsAsync<IOException>(() => operation);
        if (mode == "reject-host") Assert.Equal(["verify"], prompts.Calls);
        if (mode == "post-quantum-only") Assert.Empty(prompts.Calls);
    }

    [Fact]
    public async Task CancellationDoesNotDisconnectTheSessionAndDisposalWakesAReader()
    {
        using var server = await LoopbackServer.StartAsync();
        await using var shell = await SshShell.ConnectAsync(server.Options(), new Prompts());
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        var buffer = new byte[64];
        Assert.Equal(0, await shell.ReadAsync(Memory<byte>.Empty));
        using var cancellation = new CancellationTokenSource();
        var read = shell.ReadAsync(buffer, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shell.WriteAsync(buffer, cancellation.Token));
        await shell.WriteAsync("hello"u8.ToArray());
        await ExpectAsync(shell, "hello"u8.ToArray());

        read = shell.ReadAsync(buffer);
        await shell.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => read);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => shell.WriteAsync(buffer));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => shell.ResizeAsync(40, 10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SilentPeerIsCancellableAndBoundedByTimeout(bool cancel)
    {
        using var server = await LoopbackServer.StartAsync("stall");
        var options = new SshOptions("127.0.0.1", server.Peer.Port, "test")
            { Timeout = TimeSpan.FromMilliseconds(cancel ? 5000 : 250) };
        using var cancellation = new CancellationTokenSource();
        var prompts = new Prompts();
        var pending = SshShell.ConnectAsync(options, prompts, cancellation.Token);
        if (cancel)
        {
            cancellation.CancelAfter(200);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else await Assert.ThrowsAsync<TimeoutException>(() => pending);
        Assert.Empty(prompts.Calls);
    }

    [Fact]
    public async Task InvalidSettingsFailBeforeAnyNetworkAccess()
    {
        var inputs = new SshOptions[]
        {
            new("", 22, "u"), new("a@b", 22, "u"), new("x", 0, "u"), new("x", 65536, "u"),
            new("x", 22, "u\0x"), new("x", 22, "u") { Columns = -1 },
            new("x", 22, "u") { Rows = 65536 }, new("x", 22, "u") { Timeout = TimeSpan.Zero },
            new("x", 22, "u") { PrivateKey = "", PrivateKeyPath = "" }
        };
        foreach (var options in inputs)
            await Assert.ThrowsAnyAsync<ArgumentException>(() => SshShell.ConnectAsync(options, new Prompts()));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SshShell.ConnectAsync(new("127.0.0.1", 22, "u"), new Prompts(), cancel.Token));
    }

    [Fact]
    public async Task LostPeerWakesBothShellAndStalledSftpAndDoesNotAffectTheNextSession()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using (var server = await LoopbackServer.StartAsync("sftp-stalled"))
        await using (var shell = await SshShell.ConnectAsync(server.Options(), new Prompts(), token))
        {
            await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
            var read = shell.ReadAsync(new byte[1], token);
            var open = shell.OpenSftpAsync(token);
            await server.WaitForStalledSftpAsync(token);
            Assert.False(read.IsCompleted);
            Assert.False(open.IsCompleted);
            server.Disconnect();
            await Assert.ThrowsAnyAsync<IOException>(() => open.WaitAsync(TimeSpan.FromSeconds(3)));
            await Assert.ThrowsAnyAsync<IOException>(() => read.WaitAsync(TimeSpan.FromSeconds(3)));
        }

        using var fresh = await LoopbackServer.StartAsync();
        await using var next = await SshShell.ConnectAsync(fresh.Options(), new Prompts(), token);
        await ExpectAsync(next, "xterm-256color 80x24\n"u8.ToArray());
        var pending = ExpectAsync(next, "alive"u8.ToArray());
        await next.WriteAsync("alive"u8.ToArray(), token);
        await pending;
    }

    [Fact]
    public async Task WaitingShellAndSftpShareSocketNotificationsWithoutStealingData()
    {
        using var server = await LoopbackServer.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var shell = await SshShell.ConnectAsync(server.Options(), new Prompts(), token);
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        byte[] payload = new byte[384 * 1024];
        new Random(2).NextBytes(payload);
        byte[] echo = new byte[16384];
        new Random(12).NextBytes(echo);
        var waiting = ExpectAsync(shell, echo);
        await Task.Delay(180, token);
        Assert.False(waiting.IsCompleted);
        await using var sftp = await shell.OpenSftpAsync(token);
        Task send = sftp.UploadAsync("/multiplexed", new MemoryStream(payload), token);
        await shell.WriteAsync(echo, token);
        await Task.WhenAll(waiting, send).WaitAsync(token);
        using var destination = new MemoryStream();
        Task receive = sftp.DownloadAsync("/multiplexed", destination, token);
        for (int i = 0; i < 6; i++)
        {
            await shell.WriteAsync(echo, token);
            await ExpectAsync(shell, echo);
        }
        await receive;
        Assert.Equal(payload, destination.ToArray());
    }

    [Fact]
    public async Task ReopeningSftpDuringShortShellReadsDoesNotLoseReadiness()
    {
        using var server = await LoopbackServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var shell = await SshShell.ConnectAsync(server.Options(), new Prompts(), token);
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());

        // Keep a shell reader parked during every SFTP open, exchange and close.
        // A missed readiness notification must fail even without another packet
        // coming along later to wake the stalled channel.
        byte[] signal = new byte[1];
        var pending = shell.ReadAsync(signal, token);
        async Task Interleave(Task transfer, int start)
        {
            for (int i = start; i < start + 6; ++i)
            {
                await shell.WriteAsync(new byte[] { (byte)i }, token);
                Assert.Equal(1, await pending);
                Assert.Equal((byte)i, signal[0]);
                pending = shell.ReadAsync(signal, token);
            }
            await transfer;
        }

        for (int round = 0; round < 3; ++round)
        {
            string path = $"/round-{round}";
            byte[] payload = new byte[32768 + round + 1];
            new Random(round).NextBytes(payload);
            using var source = new MemoryStream(payload);
            using var copy = new MemoryStream();
            await using (var files = await shell.OpenSftpAsync(token))
                await Interleave(files.UploadAsync(path, source, token), round * 12);
            await using (var reopened = await shell.OpenSftpAsync(token))
                await Interleave(reopened.DownloadAsync(path, copy, token), round * 12 + 6);
            Assert.Equal(payload, copy.ToArray());
        }
        await shell.WriteAsync("!"u8.ToArray(), token);
        Assert.Equal(1, await pending);
        Assert.Equal((byte)'!', signal[0]);
    }

    [Fact]
    public async Task DedicatedSftpChannelTransfersContentAndPreservesAnExistingFile()
    {
        using var server = await LoopbackServer.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var shell = await SshShell.ConnectAsync(server.Options(), new Prompts(), token);
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        await using var files = await shell.OpenSftpAsync(token);
        var entries = await files.ListAsync(".", token);
        Assert.Equal(["dir", "empty", "seed.txt"], entries.Select(x => x.Name));
        Assert.True(entries[0].IsDirectory);
        Assert.Null(entries[1].Size);
        Assert.Equal(7, entries[2].Size);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1234567890), entries[2].ModifiedAt);
        byte[] payload = new byte[131115];
        new Random(25).NextBytes(payload);
        await files.UploadAsync("/snow-☃", new MemoryStream(payload), token);
        await Assert.ThrowsAsync<IOException>(() => files.UploadAsync("/snow-☃", Stream.Null, token));
        Assert.DoesNotContain(await files.ListAsync(".", token), item => item.Name.EndsWith(".part", StringComparison.Ordinal));
        await Assert.ThrowsAsync<IOException>(() => files.DownloadAsync("/missing", Stream.Null, token));
        using var output = new MemoryStream();
        await files.DownloadAsync("/snow-☃", output, token);
        Assert.Equal(payload, output.ToArray());
        await shell.WriteAsync("independent"u8.ToArray(), token);
        await ExpectAsync(shell, "independent"u8.ToArray());
        await files.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => files.ListAsync(".", token));
        await shell.WriteAsync("close-only"u8.ToArray(), token);
        Assert.Equal(0, await shell.ReadAsync(new byte[32], token));
    }

    [Theory]
    [InlineData("sftp-short", typeof(InvalidDataException))]
    [InlineData("sftp-huge", typeof(InvalidDataException))]
    [InlineData("sftp-eof", typeof(EndOfStreamException))]
    [InlineData("sftp-stalled", typeof(TimeoutException))]
    public async Task FailedSftpNegotiationDoesNotConsumeTheTerminal(string mode, Type failure)
    {
        using var server = await LoopbackServer.StartAsync(mode);
        var options = new SshOptions("127.0.0.1", server.Peer.Port, "test") { Timeout = TimeSpan.FromSeconds(2) };
        await using var shell = await SshShell.ConnectAsync(options, new Prompts());
        await Assert.ThrowsAsync(failure, () => shell.OpenSftpAsync());
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
    }

    [Fact]
    public async Task InterruptedUploadNeverPublishesAnIncompleteFile()
    {
        using var fixture = await LoopbackServer.StartAsync();
        await using var shell = await SshShell.ConnectAsync(fixture.Options(), new Prompts());
        await using var files = await shell.OpenSftpAsync();
        using var cancel = new CancellationTokenSource();
        using var source = new CancellingStream(cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.UploadAsync("/partial", source, cancel.Token));
        await using var fresh = await shell.OpenSftpAsync();
        Assert.Equal(["dir", "empty", "seed.txt"], (await fresh.ListAsync(".")).Select(file => file.Name));
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
    }

    private sealed class CancellingStream(CancellationTokenSource cancel) : MemoryStream(new byte[40000])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position > 0) cancel.Cancel();
            return base.ReadAsync(buffer, token);
        }
    }

    [Fact]
    public async Task CancelledSftpOpenDoesNotCloseTheShell()
    {
        using var server = await LoopbackServer.StartAsync("sftp-stalled");
        await using var shell = await SshShell.ConnectAsync(server.Options(), new Prompts());
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shell.OpenSftpAsync(cancel.Token));
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
    }

    [Fact]
    public async Task ForwardAllowsSendingAfterReceivingRemoteEof()
    {
        using var server = await LoopbackServer.StartAsync("forward-half-close");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        await using var shell = await SshShell.ConnectAsync(server.Options(), new Prompts(), token);
        await using var forward = await shell.ForwardLocalAsync(0, "fixture.local", 9001, token);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, forward.Port, token);
        var stream = client.GetStream();
        var buffer = new byte[5];
        await stream.ReadExactlyAsync(buffer, token);
        Assert.Equal("ready"u8.ToArray(), buffer);
        Assert.Equal(0, await stream.ReadAsync(buffer, token));
        await stream.WriteAsync("tail"u8.ToArray(), token);
        client.Client.Shutdown(SocketShutdown.Send);
        await server.ExpectAsync("received 7461696c", token);
        await forward.DisposeAsync();
        Assert.Null(forward.LastError);
    }

    [Fact]
    public async Task ForwardedConnectionsEchoAndStopIndependently()
    {
        using var server = await LoopbackServer.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var shell = await SshShell.ConnectAsync(server.Options(), new Prompts(), token);
        await using var first = await shell.ForwardLocalAsync(0, "fixture.local", 9001, token);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, first.Port, token);
        var stream = client.GetStream();
        await stream.WriteAsync("abcd"u8.ToArray(), token);
        client.Client.Shutdown(SocketShutdown.Send);
        var buffer = new byte[4];
        await stream.ReadExactlyAsync(buffer, token);
        Assert.Equal("abcd"u8.ToArray(), buffer);
        Assert.Equal(0, await stream.ReadAsync(buffer, token));
        await first.DisposeAsync();
        Assert.Null(first.LastError);
        using var again = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(() => again.ConnectAsync(IPAddress.Loopback, first.Port, token).AsTask());

        await using var denied = await shell.ForwardLocalAsync(0, "fixture.local", 9002, token);
        using var refused = new TcpClient();
        await refused.ConnectAsync(IPAddress.Loopback, denied.Port, token);
        Assert.Equal(0, await refused.GetStream().ReadAsync(buffer, token));
        Assert.NotNull(denied.LastError);
        await ExpectAsync(shell, "xterm-256color 80x24\n"u8.ToArray());
        await shell.DisposeAsync();
    }
}
