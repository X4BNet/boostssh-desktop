using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Tests;

// All agents and keys belong to the tests. Never open the user's OpenSSH
// service, SSH_AUTH_SOCK or a real WSL distribution.
public sealed class NativeAgentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static byte[] Field(byte[] value)
    {
        byte[] body = new byte[4 + value.Length];
        BinaryPrimitives.WriteInt32BigEndian(body, value.Length);
        value.CopyTo(body, 4);
        return body;
    }
    private static byte[] Text(string value) => Field(Encoding.UTF8.GetBytes(value));
    private static byte[] Ed(byte value) => [..Text("ssh-ed25519"), ..Field(Enumerable.Repeat(value, 32).ToArray())];
    private static byte[] List(params (byte[] Key, string Comment)[] entries) =>
        [12, 0, 0, 0, (byte)entries.Length, ..entries.SelectMany(x => Field(x.Key).Concat(Text(x.Comment)))];
    private static MemoryStream Frames(params byte[][] frames) => new(frames.SelectMany(Field).ToArray());
    private static byte[] Signature(string algorithm) =>
        [14, ..Field([..Text(algorithm), ..Field(new byte[64])])];

    private sealed class BlockingAgent(byte[] reply) : MemoryStream(Field(reply))
    {
        internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position != Length) return await base.ReadAsync(buffer, cancellationToken);
            Blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task LinuxOpenSshListsAndSignsWithOnlyTheDisposableFixtureKey()
    {
        const string agentPath = "/usr/bin/ssh-agent", addPath = "/usr/bin/ssh-add";
        if (!OperatingSystem.IsLinux() || !File.Exists(agentPath) || !File.Exists(addPath)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("native-agent-");
        var socket = Path.Combine(directory.FullName, "agent.sock");

        ProcessStartInfo Child(string executable)
        {
            var info = new ProcessStartInfo(executable)
            {
                WorkingDirectory = directory.FullName, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            info.Environment.Clear();
            info.Environment["HOME"] = directory.FullName;
            info.Environment["SSH_ASKPASS_REQUIRE"] = "never";
            return info;
        }

        static async Task Stop(Process child)
        {
            if (child.HasExited) return;
            child.Kill();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await child.WaitForExitAsync(cleanup.Token);
        }

        try
        {
            var start = Child(agentPath);
            start.ArgumentList.Add("-D"); // Foreground. This process owns the socket until cleanup.
            start.ArgumentList.Add("-a");
            start.ArgumentList.Add(socket);
            using var server = Process.Start(start)!;
            try
            {
                while (!File.Exists(socket) && !server.HasExited) await Task.Delay(20, token);
                Assert.False(server.HasExited, "The temporary OpenSSH agent did not start.");
                using (var stream = await NativeAgent.LinuxAgent(socket, token))
                using (var empty = await NativeAgent.Attach(stream, stream, token))
                    Assert.Empty(empty.Keys);

                var key = AgentCodecTests.Identity;
                var add = Child(addPath);
                add.Environment["SSH_AUTH_SOCK"] = socket;
                add.ArgumentList.Add("-"); // Read the disposable key from stdin only.
                using (var load = Process.Start(add)!)
                {
                    try
                    {
                        await load.StandardInput.WriteLineAsync(key.PrivateKey.AsMemory(), token);
                        load.StandardInput.Close();
                        await load.WaitForExitAsync(token);
                        Assert.Equal(0, load.ExitCode);
                    }
                    finally { await Stop(load); }
                }

                using var connection = await NativeAgent.LinuxAgent(socket, token);
                using var agent = await NativeAgent.Attach(connection, connection, token);
                var listed = Assert.Single(agent.Keys);
                Assert.Equal(AgentCodec.Create([key], _ => key).Keys.Single().Fingerprint, listed.Id);
                agent.Select([listed.Id]);
                Assert.Equal(List((listed.Blob, listed.Label)), await agent.Reply([11], token));
                byte[] payload = "BoostSSH disposable OpenSSH test"u8.ToArray();
                var signed = await agent.Reply(AgentCodecTests.Request(listed.Blob, 4, payload), token);
                Assert.Equal(14, signed[0]);
                using var source = new MemoryStream(Encoding.UTF8.GetBytes(key.PrivateKey));
                using var verifier = new Renci.SshNet.PrivateKeyFile(source);
                Assert.True(verifier.HostKeyAlgorithms.Single(a => a.Name == "rsa-sha2-512")
                    .VerifySignature(payload, signed[5..]));
            }
            finally { await Stop(server); }
        }
        finally
        {
            File.Delete(socket);
            directory.Delete();
        }
    }

    [Fact]
    public async Task MissingLinuxSocketExplainsHowToStartWithAnAgent()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeAgent.LinuxAgent(null, Ct));
        Assert.Contains("SSH_AUTH_SOCK", failure.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeAgent.LinuxAgent("relative.sock", Ct));
    }

    [Fact]
    public async Task LinuxRejectsAnAgentConnectionBackToItsOwnProcess()
    {
        if (!OperatingSystem.IsLinux()) return;
        var folder = Directory.CreateTempSubdirectory("native-self-");
        string path = Path.Combine(folder.FullName, "self.sock");
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => NativeAgent.LinuxAgent(path, Ct));
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }

    [Fact]
    public async Task WindowsPipeChecksServerIdentityBeforeWritingAnyFrames()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (int outcome in new[] { 0, 1, 2 })
        {
            var name = "BoostSSH.NativeTest." + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var connected = server.WaitForConnectionAsync(Ct);
            int checks = 0;
            int Expected() => ++checks == outcome ? 0 : Environment.ProcessId;
            var pending = NativeAgent.OpenLocalPipe(name, Expected, Ct);
            await connected.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            if (outcome == 0)
            {
                using var pipe = await pending;
                var opening = NativeAgent.Attach(pipe, pipe, Ct);
                Assert.Equal(new byte[] { 11 }, await AgentEndpoint.Read(server, 1, Ct));
                await AgentEndpoint.Write(server, List((Ed(1), "Local key")), Ct);
                using var agent = await opening;
                Assert.Equal("Local key", Assert.Single(agent.Keys).Label);
            }
            else
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => pending);
                Assert.Equal(0, await server.ReadAsync(new byte[1], Ct));
            }
        }
    }

    [Fact]
    public async Task CancellingAnOutstandingRequestRetiresTheConnection()
    {
        using var input = new BlockingAgent(List((Ed(6), "Fixture")));
        using var sent = new MemoryStream();
        using var agent = await NativeAgent.Attach(input, sent, Ct);
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pending = agent.Reply([11], stopped.Token);
        await input.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await stopped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(agent.Keys);
        Assert.False(input.CanRead);
        Assert.False(sent.CanWrite);
        Assert.Equal(new byte[] { 5 }, await agent.Reply([11], Ct));
    }

    [Fact]
    public async Task SelectionPinsExactBlobsAndRevocationCanOnlyNarrowTheList()
    {
        var first = Ed(1);
        var other = Ed(2);
        var listed = List((first, "A\n\u202e"), (other, "B"), (first, "Duplicate"));
        var sign = AgentCodecTests.Request(first, 0);
        var signature = Signature("ssh-ed25519");
        using var input = Frames(listed, List((first, "Swapped"), (Ed(3), "New")), signature, List(), listed);
        using var sent = new MemoryStream();
        using var agent = await NativeAgent.Attach(input, sent, Ct);
        Assert.Equal(2, agent.Keys.Count);
        var key = agent.Keys[0];
        Assert.Equal("A", key.Label);
        Assert.Equal(key.Fingerprint, key.Id);
        Assert.Equal(AgentCodec.Operation(sign).Fingerprint, key.Id);
        agent.Select([key.Id]);
        key.Blob[0] ^= 255;
        Assert.Equal(first, Assert.Single(agent.Keys).Blob);
        Assert.Equal(List((first, "A")), await agent.Reply([11], Ct));
        Assert.Equal(new byte[] { 5 }, await agent.Reply(AgentCodecTests.Request(other, 0), Ct));
        Assert.Equal(signature, await agent.Reply(sign, Ct));
        Assert.Equal(List(), await agent.Reply([11], Ct));
        Assert.Equal(List(), await agent.Reply([11], Ct));
        Assert.Empty(agent.Keys);
        Assert.Equal(new byte[] { 5 }, await agent.Reply(sign, Ct));
        using var expected = Frames([11], [11], sign, [11], [11]);
        Assert.Equal(expected.ToArray(), sent.ToArray());
    }

    [Fact]
    public async Task NeverDelegatesManagementExtensionsMalformedPacketsOrInvalidFlags()
    {
        var publicKey = Ed(5);
        using var input = Frames(List((publicKey, "")));
        using var sent = new MemoryStream();
        using var agent = await NativeAgent.Attach(input, sent, Ct);
        Assert.Equal("OpenSSH key", Assert.Single(agent.Keys).Label);
        foreach (byte[] packet in new byte[][] { [], [11, 1], [13], [17], [18], [19], [22], [23], [25],
            AgentCodecTests.Request(publicKey, 4), AgentCodecTests.Request(publicKey, 1),
            [13, ..new byte[AgentCodec.Limit]] })
            Assert.Equal(new byte[] { 5 }, await agent.Reply(packet, Ct));
        Assert.Equal(new byte[] { 28 }, await agent.Reply([27, 1], Ct));
        Assert.Equal(Field([11]), sent.ToArray());
        Assert.Throws<InvalidOperationException>(() => agent.Select(["missing"]));
        Assert.Empty(agent.Keys);
        Assert.Throws<InvalidOperationException>(() => agent.Select([]));
    }

    [Fact]
    public async Task RsaUsesAgentSignaturesWithTheRequestedSha2AlgorithmOnly()
    {
        var id = AgentCodecTests.Identity;
        var fixture = AgentCodec.Create([id], _ => id);
        var key = fixture.Keys.Single().Blob;
        var request = AgentCodecTests.Request(key, 2);
        var other = AgentCodecTests.Request(key, 4);
        var sha256 = fixture.Reply(request);
        var sha512 = fixture.Reply(other);
        using var input = Frames(fixture.Reply([11]), sha256, sha512, sha256, [5]);
        using var sent = new MemoryStream();
        using var agent = await NativeAgent.Attach(input, sent, Ct);
        Assert.Equal(new byte[] { 5 }, await agent.Reply(AgentCodecTests.Request(key, 0), Ct));
        Assert.Equal(sha256, await agent.Reply(request, Ct));
        Assert.Equal(sha512, await agent.Reply(other, Ct));
        Assert.Equal(new byte[] { 5 }, await agent.Reply(other, Ct));
        Assert.Equal(new byte[] { 5 }, await agent.Reply(request, Ct));
        using var expected = Frames([11], request, other, other, request);
        Assert.Equal(expected.ToArray(), sent.ToArray());
    }

    [Fact]
    public async Task OnlySupportedCurveKeysAndWellFormedSignatureRepliesAreExposed()
    {
        foreach (var curve in new[] { ECCurve.NamedCurves.nistP256, ECCurve.NamedCurves.nistP384, ECCurve.NamedCurves.nistP521 })
        {
            using var ec = ECDsa.Create(curve);
            var id = AgentCodecTests.Identity with { PrivateKey = ec.ExportECPrivateKeyPem() };
            var fixture = AgentCodec.Create([id], _ => id);
            var key = fixture.Keys.Single().Blob;
            var request = AgentCodecTests.Request(key, 0);
            var answer = fixture.Reply(request);
            using var input = Frames(List((key, "EC"), (Text("unsupported"), "Ignore")),
                answer, [..answer, 1], [14, 255, 255, 255, 255]);
            using var sent = new MemoryStream();
            using var agent = await NativeAgent.Attach(input, sent, Ct);
            Assert.Equal("EC", Assert.Single(agent.Keys).Label);
            Assert.Equal(answer, await agent.Reply(request, Ct));
            Assert.Equal(new byte[] { 5 }, await agent.Reply(request, Ct));
            Assert.Equal(new byte[] { 5 }, await agent.Reply(request, Ct));
            Assert.Empty(agent.Keys);
            Assert.Equal(new byte[] { 5 }, await agent.Reply([11], Ct));
        }
    }

    [Fact]
    public async Task IgnoresMalformedKeysWithoutHidingAnAdjacentSupportedIdentity()
    {
        static byte[] Rsa(byte[] exponent, byte[] modulus) =>
            [..Text("ssh-rsa"), ..Field(exponent), ..Field(modulus)];
        static byte[] Ec(string type, string curve, int bytes) =>
            [..Text("ecdsa-sha2-" + type), ..Text(curve), ..Field(new byte[bytes])];
        var valid = Ed(9);
        var identities = List(
            (Rsa([], [1]), "Missing exponent"), (Rsa([3], []), "Missing modulus"),
            (Ec("nistp256", "nistp384", 65), "Mismatched curve"),
            (Ec("nistp384", "nistp521", 97), "Mismatched curve"),
            (Ec("nistp521", "nistp256", 133), "Mismatched curve"),
            (valid, "Expected"),
            (Ec("nistp256", "nistp256", 64), "Short point"),
            (Ec("nistp384", "nistp384", 96), "Short point"),
            (Ec("nistp521", "nistp521", 132), "Short point"),
            ([..Text("ssh-ed25519"), ..Field(new byte[31])], "Short key"),
            ([..valid, 1], "Trailing data"));
        using var input = Frames(identities, identities);
        using var output = new MemoryStream();
        using var agent = await NativeAgent.Attach(input, output, Ct);
        var shown = Assert.Single(agent.Keys);
        Assert.Equal(List((valid, "Expected")), await agent.Reply([11], Ct));
        Assert.Throws<InvalidOperationException>(() => agent.Select([shown.Id, shown.Id]));
        Assert.Empty(agent.Keys);
    }

    [Fact]
    public async Task TruncatedTransportAndInvalidNestedSignatureFieldsAreNeverReturned()
    {
        var key = Ed(4);
        var request = AgentCodecTests.Request(key, 0);
        byte[] malformed = [14, ..Field([..Text("ssh-ed25519"), ..Field([])])];
        byte[] extra = [14, ..Field([..Text("ssh-ed25519"), ..Field([1]), 0])];
        using var replies = Frames(List((key, "Fixture")), malformed, extra, Signature("ssh-ed25519"));
        using var input = new MemoryStream(replies.ToArray()[..^1]);
        using var sent = new MemoryStream();
        using var agent = await NativeAgent.Attach(input, sent, Ct);
        Assert.Equal(new byte[] { 5 }, await agent.Reply(request, Ct));
        Assert.Equal(new byte[] { 5 }, await agent.Reply(request, Ct));
        Assert.Single(agent.Keys);
        Assert.Equal(new byte[] { 5 }, await agent.Reply(request, Ct));
        Assert.False(input.CanRead);
        Assert.Empty(agent.Keys);
    }

    [Fact]
    public async Task SanitizedAgentCommentsCannotExpandAReplyBeyondTheFrameLimit()
    {
        // Each invalid UTF-8 comment byte becomes a three-byte replacement
        // character. The incoming list fits, but the sanitized list does not.
        var comment = Field(Enumerable.Repeat((byte)0xff, 256).ToArray());
        byte[] entries = [12, 0, 0, 0, 128, ..Enumerable.Range(0, 128).SelectMany(i =>
            Field([..Text("ssh-rsa"), ..Field([1, 0, 1]), ..Field([1, (byte)i, ..new byte[1534]])]).Concat(comment))];
        Assert.True(entries.Length < AgentCodec.Limit);
        using var input = Frames(entries, entries);
        using var sent = new MemoryStream();
        using var agent = await NativeAgent.Attach(input, sent, Ct);
        Assert.Equal(128, agent.Keys.Count);
        Assert.Equal(new byte[] { 5 }, await agent.Reply([11], Ct));
    }

    private sealed class CompletingRead(byte[] bytes) : MemoryStream(bytes)
    {
        internal Action? OnLastRead;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            if (Position == Length) OnLastRead?.Invoke();
            return read;
        }
    }

    [Fact]
    public async Task ClosingTheAgentWhileAListIsInFlightSuppressesTheReply()
    {
        var response = List((Ed(5), "Unavailable"));
        using var frames = Frames(response, response);
        using var input = new CompletingRead(frames.ToArray());
        using var sent = new MemoryStream();
        using var agent = await NativeAgent.Attach(input, sent, Ct);
        input.OnLastRead = agent.Dispose;
        Assert.Equal(new byte[] { 5 }, await agent.Reply([11], Ct));
        Assert.Empty(agent.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposingAnAgentReapsItsPrivateRelayWhetherRunningOrAlreadyStopped(bool stopFirst)
    {
        // Only this private child is associated with the synthetic streams.
        // A separate handle lets the test observe exit after the agent closes.
        using var child = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "/usr/bin/python3")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            ArgumentList = { "-I", "-B", "-c", "import sys; sys.stdin.buffer.read(1)" }
        })!;
        try
        {
            using var relay = Process.GetProcessById(child.Id);
            using var input = Frames(List());
            using var sent = new MemoryStream();
            using var agent = await NativeAgent.Attach(input, sent, Ct, relay);
            if (stopFirst)
            {
                child.StandardInput.Close();
                await child.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
            else Assert.False(child.HasExited);
            agent.Dispose();
            await child.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.True(child.HasExited);
            Assert.False(input.CanRead);
            Assert.False(sent.CanWrite);
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    [Fact]
    public async Task MalformedAndOversizeListsCloseTheTransport()
    {
        foreach (byte[] response in new byte[][] { [5], [11, 0, 0, 0, 0], [12, 0, 0, 0, 129],
            [12, 0, 0, 0, 1], [..List(), 1], [12, 0, 0, 0, 1, 255, 255, 255, 255],
            new byte[AgentCodec.Limit + 1] })
        {
            using var bad = Frames(response);
            using var output = new MemoryStream();
            await Assert.ThrowsAsync<InvalidDataException>(() => NativeAgent.Attach(bad, output, Ct));
            Assert.False(bad.CanRead);
            Assert.False(output.CanWrite);
        }
    }

    [Fact]
    public async Task RejectsFallbackAndBuildsAnExplicitShellFreeWslInvocation()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NativeAgent.Connect(new(AgentSource.System), cancel.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeAgent.Connect(new(), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeAgent.Connect(new(AgentSource.System, Distro: "Invalid"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeAgent.Connect(new(AgentSource.Wsl, "-invalid", "/tmp/invalid"), Ct));
        Assert.Throws<InvalidOperationException>(() =>
            NativeAgent.WslCommand(new(AgentSource.System, "Ubuntu", "/tmp/invalid")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeAgent.Connect(new(AgentSource.System, Socket: "/tmp/other"), Ct));
        foreach (var path in new string?[] { null, "", "relative", "//remote/path", "/a/../agent", "/./agent",
            "/tmp/boostssh-fixture/agent.sock", "/bad\npath", "/" + new string('a', 107) })
            Assert.Throws<InvalidOperationException>(() => NativeAgent.SocketPath(path));
        foreach (var distro in new string?[] { null, "  ", "-d", "Ubuntu\n", "bad;argument", new string('a', 129) })
            Assert.Throws<InvalidOperationException>(() =>
                NativeAgent.WslCommand(new(AgentSource.Wsl, distro, "/tmp/test.sock")));
        const string socket = "/tmp/agent $(literal) 'space'";
        var command = NativeAgent.WslCommand(new(AgentSource.Wsl, "Dev_Box Ubuntu-24.04", socket));
        Assert.False(command.UseShellExecute);
        Assert.True(command.RedirectStandardInput && command.RedirectStandardOutput);
        Assert.Equal("wsl.exe", Path.GetFileName(command.FileName));
        Assert.Equal(new[] { "--distribution", "Dev_Box Ubuntu-24.04", "--exec", "/usr/bin/python3", "-I", "-B", "-c" },
            command.ArgumentList.Take(7));
        Assert.Contains("SO_PEERCRED", command.ArgumentList[7]);
        Assert.DoesNotContain(socket, command.ArgumentList[7]);
        Assert.Equal(socket, command.ArgumentList[8]);
    }
}
