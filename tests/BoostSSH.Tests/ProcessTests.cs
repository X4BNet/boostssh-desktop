using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BoostSSH.Sync;
using BoostSSH.Terminal;
using BoostSSH.Transport;
using BoostSSH.Transport.Tests;

namespace BoostSSH.Tests;

public class ProcessTests
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    [Fact]
    public void RingWrapAndPressure()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ByteRing(0));
        var ring = new ByteRing(5);
        new byte[] { 1,2,3,4 }.CopyTo(ring.Free);
        ring.Advance(4);
        Assert.Throws<ArgumentOutOfRangeException>(() => ring.Advance(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => ring.Consume(-1));
        ring.Consume(3);
        ring.Free.Span[0] = 5;
        ring.Advance(1);
        new byte[] { 6,7,8 }.CopyTo(ring.Free);
        ring.Advance(3);
        Assert.Equal(5, ring.Count);
        Assert.True(ring.Free.IsEmpty);
        Assert.Equal(new byte[] {4,5}, ring.Used.ToArray());
        ring.Consume(2);
        Assert.Equal(new byte[] {6,7,8}, ring.Used.ToArray());
        ring.Consume(3);
        Assert.Equal(0,ring.Count);
    }

    [Fact]
    public async Task PipeMaintainsSequenceAndHonoursLimits()
    {
        Link.ValidateSize(Link.Limit);
        Assert.Throws<InvalidDataException>(() => Link.ValidateSize(-1));
        Assert.Throws<InvalidDataException>(() => Link.ValidateSize(0));
        Assert.Throws<InvalidDataException>(() => Link.ValidateSize(Link.Limit + 1));
        using var pair = new PipePair();
        var group = new Placement(Guid.NewGuid(), 3, true, 5, 10, 400, 500, true);
        for (int i = 0; i < 60; i++) await pair.A.Send(new(Op.Layout, A:i, Place:group),ct);
        var finish = pair.A.Finish();
        for (int i = 0; i < 60; i++)
        {
            var msg = await pair.B.Read(ct);
            Assert.Equal(Op.Layout, msg.Kind);
            Assert.Equal(i, msg.A);
            Assert.Equal(group, msg.Place);
        }
        await finish;
    }

    [Fact]
    public async Task WorkerRejectsInvalidStartsAndRemoteDisconnect()
    {
        using var invalid = new PipePair();
        await invalid.A.Send(new(Op.Drawn),ct);
        Assert.Equal(1,await Worker.Run(invalid.B));
        using var pair = new PipePair();
        var loop = Worker.Run(pair.B);
        await pair.A.Send(new(Op.Open,Start:new("bad",22,"test","unavailable")),ct);
        Assert.Equal(Op.Fail,(await pair.A.Read(ct)).Kind);
        Assert.Equal(1,await loop);
        using var peer = new TcpListener(IPAddress.Loopback,0);
        peer.Start();
        using var test = new PipePair();
        var worker = Worker.Run(test.B);
        await test.A.Send(new(Op.Open,Start:new("127.0.0.1",((IPEndPoint)peer.LocalEndpoint).Port,"","telnet")),ct);
        using var socket = await peer.AcceptTcpClientAsync(ct);
        await Until(test.A, Op.Ready);
        await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes("hello\x1b[6n"),ct);
        await Until(test.A, Op.Frame,"hello");
        // Keep the read half open for the cursor-position reply. Closing the
        // socket with unread data would turn this graceful EOF into a reset.
        socket.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await worker.WaitAsync(TimeSpan.FromSeconds(5),ct));
    }

    [Fact]
    public async Task TerminalRepliesPreserveScrollbackButUserInputReturnsToLive()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        using var peer = new TcpListener(IPAddress.Loopback, 0);
        peer.Start();
        using var pipe = new PipePair();
        var worker = Worker.Run(pipe.B);
        await pipe.A.Send(new(Op.Open, Start: new("127.0.0.1", ((IPEndPoint)peer.LocalEndpoint).Port, "", "telnet")), token);
        using var client = await peer.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        await Until(pipe.A, Op.Ready);

        async Task<TerminalSnapshot> NextFrame(string? text = null) =>
            JsonSerializer.Deserialize<TerminalSnapshot>((await Until(pipe.A, Op.Frame, text)).Data!)!;

        await stream.WriteAsync(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("row\r\n", 40)) + "live"), token);
        await NextFrame("live");
        await pipe.A.Send(new(Op.Scroll, A: 3), token);
        Assert.Equal(3, (await NextFrame()).ScrollOffset);

        // Wait for the automatic device attributes reply before checking the next paint.
        await stream.WriteAsync("\e[c"u8.ToArray(), token);
        var reply = new byte["\e[?1;2c"u8.Length];
        await stream.ReadExactlyAsync(reply, token);
        Assert.Equal("\e[?1;2c"u8.ToArray(), reply);
        await stream.WriteAsync("\e[1;1Hmarker"u8.ToArray(), token);
        Assert.Equal(3, (await NextFrame("marker")).ScrollOffset);
        await pipe.A.Send(new(Op.Input, Data: [13]), token);
        Assert.Equal(0, (await NextFrame("live")).ScrollOffset);
        await pipe.A.Send(new(Op.Close), token);
        Assert.Equal(0, await worker.WaitAsync(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteEofDeliversLastOutputWithoutWaitingForAnotherPaint(bool hidden)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var peer = new TcpListener(IPAddress.Loopback, 0);
        peer.Start();
        using var pipe = new PipePair();
        var worker = Worker.Run(pipe.B);
        await pipe.A.Send(new(Op.Open, Start: new("127.0.0.1", ((IPEndPoint)peer.LocalEndpoint).Port, "", "telnet")), token);
        using var client = await peer.AcceptTcpClientAsync(token);
        await Until(pipe.A, Op.Ready);
        var output = client.GetStream();
        await output.WriteAsync("first message\r\n"u8.ToArray(), token);
        var first = await pipe.A.Read(token);
        Assert.Equal(Op.Frame, first.Kind);
        Assert.Contains("first message", JsonSerializer.Deserialize<TerminalSnapshot>(first.Data!)!.VisibleText());

        // Keep one paint outstanding. A hidden tab also stops normal repainting.
        if (hidden)
        {
            await pipe.A.Send(new(Op.Layout, Place: new(Guid.NewGuid(), Hidden: true)), token);
            await pipe.A.Send(new(Op.Drawn), token);
            await pipe.A.Send(new(Op.Files), token);
            Assert.Equal(Op.Result, (await pipe.A.Read(token)).Kind);
        }
        await output.WriteAsync("last message"u8.ToArray(), token);
        client.Client.Shutdown(SocketShutdown.Send);
        // The supervisor drains the pipe concurrently and only closes its
        // worker end once Run returns. It never acknowledges the first frame here.
        var finalRead = pipe.A.Read(token);
        Assert.Equal(0, await worker.WaitAsync(token));
        pipe.B.Dispose();
        var tail = await finalRead;
        Assert.Equal(Op.Frame, tail.Kind);
        Assert.Contains("last message", JsonSerializer.Deserialize<TerminalSnapshot>(tail.Data!)!.VisibleText());
        Assert.Equal("Disconnected", tail.Details?.State);
        Assert.Equal("first message\r\n".Length + "last message".Length, tail.Details?.BytesReceived);
    }

    [Fact]
    public void TelnetAcrossSplits()
    {
        var codec = new TelnetDecoder();
        byte[] test = [1,255,255,255,250,10,255,8,255,240,255,251,1,255,251,2,255,253,3,255,253,12,255,252,23,255,241,4];
        var data = new List<byte>();
        foreach (byte b in test)
        {
            byte[] one = [b];
            if (codec.Decode(one) == 1) data.Add(one[0]);
        }
        Assert.Equal(new byte[] {1,255,4}, data);
        Assert.Equal(new byte[] {1,255,255,4},TelnetDecoder.Escape(data.ToArray()));
        Assert.Equal(new byte[] {255,253,1,255,254,2,255,251,3,255,252,12},codec.Replies);
    }

    [Theory]
    [InlineData(1, 251, 253, 252, 254)]
    [InlineData(3, 251, 253, 252, 254)]
    [InlineData(3, 253, 251, 254, 252)]
    public void TelnetAcknowledgesOnlyOptionTransitions(byte option, byte enable, byte accept, byte disable, byte stop)
    {
        var decoder = new TelnetDecoder();
        byte[] Reply(byte command)
        {
            decoder.Replies.Clear();
            Assert.Equal(0, decoder.Decode([255, command]));
            Assert.Equal(0, decoder.Decode([option]));
            return decoder.Replies.ToArray();
        }

        Assert.Empty(Reply(disable));
        Assert.Equal(new byte[] { 255, accept, option }, Reply(enable));
        Assert.Empty(Reply(enable));
        Assert.Equal(new byte[] { 255, stop, option }, Reply(disable));
        Assert.Empty(Reply(disable));
        Assert.Equal(new byte[] { 255, accept, option }, Reply(enable));
    }

    [Fact]
    public void TelnetTracksEachDirectionSeparatelyAndDeclinesUnsupportedRequests()
    {
        var decoder = new TelnetDecoder();
        byte[] wire = [255, 251, 3, 255, 253, 3, 255, 254, 3, 255, 251, 3,
            255, 251, 24, 255, 251, 24, 255, 252, 24, 255, 253, 1, 255, 254, 1, 65];
        Assert.Equal(1, decoder.Decode(wire));
        Assert.Equal(65, wire[0]);
        Assert.Equal(new byte[] { 255, 253, 3, 255, 251, 3, 255, 252, 3,
            255, 254, 24, 255, 254, 24, 255, 252, 1 }, decoder.Replies);
    }

    [Fact]
    public async Task TelnetTalksToRealLoopback()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var open = Telnet.Open("127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port, ct);
        using var remote = await server.AcceptTcpClientAsync(ct);
        await using var shell = await open;
        var stream = remote.GetStream();
        await stream.WriteAsync(new byte[]{255,251,1,65},ct);
        byte[] data = new byte[16];
        Assert.Equal(1,await shell.ReadAsync(data,ct));
        Assert.Equal(65,data[0]);
        await shell.WriteAsync(new byte[]{255},ct);
        await shell.WriteAsync(new byte[]{70},ct);
        await stream.ReadExactlyAsync(data.AsMemory(0,6),ct);
        Assert.Equal(new byte[]{255,253,1,255,255,70},data[..6]);
        await shell.ResizeAsync(100,45,ct);
        remote.Close();
        Assert.Equal(0,await shell.ReadAsync(data,ct));
        server.Stop();
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Telnet.Open("127.0.0.1",1,cancelled));
    }

    private static async Task<Packet> Until(Link link, Op op, string? contains = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (true)
        {
            Packet msg;
            try { msg = await link.Read(timeout.Token); }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                string expected = contains == null ? op.ToString() : $"{op} containing '{contains}'";
                throw new TimeoutException($"Worker did not send {expected} within 12 seconds.", ex);
            }
            if (msg.Kind == Op.Fail) throw new Exception(msg.Text);
            if (msg.Kind == Op.Frame)
            {
                await link.Send(new(Op.Drawn));
                if (contains != null && !JsonSerializer.Deserialize<TerminalSnapshot>(msg.Data!)!.VisibleText().Contains(contains))
                    continue;
            }
            if (msg.Kind == op) return msg;
        }
    }

    [Fact]
    public async Task WorkerPtyRetainsStateWhenDesktopReattaches()
    {
        if (OperatingSystem.IsWindows()) Assert.EndsWith("powershell.exe", LocalPty.Resolve("powershell"));
        string shell = OperatingSystem.IsLinux() ? "bash" : "cmd";
        using var pair = new PipePair();
        var loop = Worker.Run(pair.B);
        var app = pair.A;
        await app.Send(new(Op.Open,Start:new(shell,22,"","local",Startup:"echo hello-boost")),ct);
        await Until(app,Op.Ready);
        await Until(app,Op.Frame,"hello-boost");
        await app.Send(new(Op.Theme, A: 4), ct);
        var themed = await Until(app, Op.Frame, "hello-boost");
        Assert.Equal(0xfdf6e3, JsonSerializer.Deserialize<TerminalSnapshot>(themed.Data!)!.Background);
        await app.Send(new(Op.Resize,A:110,B:28),ct);
        await app.Send(new(Op.Layout,Place:new(Guid.NewGuid(),Hidden:true)),ct);
        await app.Send(new(Op.Input,Data:Encoding.UTF8.GetBytes("echo more-boost\r")),ct);
        await app.Send(new(Op.Attach),ct);
        await Until(app,Op.Ready);
        await app.Send(new(Op.Layout,Place:new(Guid.NewGuid(),Active:true)),ct);
        await Until(app,Op.Frame,"more-boost");
        await app.Send(new(Op.Scroll,A:2),ct);
        await app.Send(new(Op.Input,Data:[13]),ct);
        await app.Send(new(Op.Files),ct);
        Assert.Equal(-1,(await Until(app,Op.Result)).A);
        await app.Send(new(Op.Close),ct);
        await loop.WaitAsync(TimeSpan.FromSeconds(8),ct);
    }

    [Fact]
    public async Task CancellingDuringJumpHostVerificationStopsTheOpeningWorker()
    {
        using var fixture = await LoopbackServer.StartAsync();
        using var pair = new PipePair();
        var worker = Worker.Run(pair.B);
        var hop = new StartSpec("127.0.0.1", fixture.Peer.Port, "fixture", "ssh");
        await pair.A.Send(new(Op.Open, Start: hop with { JumpHosts = [hop] }), ct);
        foreach (var phase in new[] { SshConnectionPhase.Connecting, SshConnectionPhase.VerifyingHost })
            Assert.Equal(new Packet(Op.Notice, A: (int)phase, B: 1), await Until(pair.A, Op.Notice));
        var prompt = await Until(pair.A, Op.AskHost);
        Assert.NotEqual(Guid.Empty, prompt.Request);
        // The new desktop should see the active hop and the original question.
        await pair.A.Send(new(Op.Attach), ct);
        Assert.Equal(new Packet(Op.Notice, A: (int)SshConnectionPhase.VerifyingHost, B: 1), await Until(pair.A, Op.Notice));
        Assert.Equal(prompt.Request, (await Until(pair.A, Op.AskHost)).Request);
        await pair.A.Send(new(Op.Close), ct);
        Assert.Equal(0, await worker.WaitAsync(TimeSpan.FromSeconds(10), ct));
    }

    [Fact]
    public async Task AgentDenialReportsOnlyTheFailureCategory()
    {
        using var fixture = await LoopbackServer.StartAsync("key");
        using var profile = new ProfileFixture();
        using var pair = new PipePair();
        var worker = Worker.Run(pair.B, profile.Folder);
        await pair.A.Send(new(Op.Open, Start: new("127.0.0.1", fixture.Peer.Port, "test", "ssh", LoginAgent: true)), ct);
        var host = await Until(pair.A, Op.AskHost);
        await pair.A.Send(new(Op.Answer, Text: "once", Request: host.Request), ct);
        Assert.Equal(new Packet(Op.Notice, A: (int)SshConnectionPhase.Authenticating), await Until(pair.A, Op.Notice));
        var query = await pair.A.Read(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(Op.AgentLogin, query.Kind);
        Assert.Equal(new byte[] { 11 }, query.Data);
        await pair.A.Send(new(Op.AgentResponse, Request: query.Request, Data: [5]), ct);
        var failure = await pair.A.Read(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(new Packet(Op.Fail, A: (int)ConnectionFailure.Other), failure);
        Assert.Equal(1, await worker.WaitAsync(TimeSpan.FromSeconds(10), ct));
    }

    [Theory]
    [InlineData("password", "once")]
    [InlineData("challenge", "save")]
    [InlineData("key", "once")]
    public async Task WorkerSshAndPrompts(string mode, string decision)
    {
        using var fixture = await LoopbackServer.StartAsync(mode);
        using var pair = new PipePair();
        using var profile = new ProfileFixture();
        var loop = Worker.Run(pair.B,profile.Folder);
        var app = pair.A;
        await app.Send(new(Op.Open,Start:new("127.0.0.1",fixture.Peer.Port,"test","ssh",
            LoginAgent:mode=="key",
            Forwards:mode=="challenge" ? [new(0, "fixture.local", 9001)] : null)),ct);
        async Task ExpectPhase(SshConnectionPhase phase)
        {
            // Progress carries only the phase and hop. Never send prompts, keys,
            // paths, hosts or login details as diagnostic text.
            Assert.Equal(new Packet(Op.Notice, A: (int)phase), await Until(app, Op.Notice));
        }
        await ExpectPhase(SshConnectionPhase.Connecting);
        await ExpectPhase(SshConnectionPhase.VerifyingHost);
        var host = await Until(app,Op.AskHost);
        await app.Send(new(Op.Answer,Text:"cancel",Request:Guid.NewGuid()),ct);
        await app.Send(new(Op.Attach),ct);
        await ExpectPhase(SshConnectionPhase.VerifyingHost);
        Assert.Equal(host.Request,(await Until(app,Op.AskHost)).Request);
        await app.Send(new(Op.Answer,Text:decision,Request:host.Request),ct);
        await ExpectPhase(SshConnectionPhase.Authenticating);
        if (mode == "key")
        {
            var identity = new SyncedIdentity(Guid.NewGuid().ToString(), "Temporary", "test",
                PrivateKey: fixture.Peer.PrivateKey, Passphrase: "test-phrase");
            var signer = AgentCodec.Create([identity], _ => identity);
            foreach (var op in new byte[] { 11, 13 })
            {
                var query = await app.Read(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.Equal(Op.AgentLogin, query.Kind);
                Assert.NotEqual(Guid.Empty, query.Request);
                Assert.Equal(op, query.Data![0]);
                var reply = signer.Reply(query.Data);
                Assert.Equal(op + 1, reply[0]);
                await app.Send(new(Op.AgentResponse, Request: query.Request, Data: reply), ct);
            }
        }
        while (true)
        {
            var msg = await app.Read(ct).WaitAsync(TimeSpan.FromSeconds(10),ct);
            if (msg.Kind == Op.Notice)
            {
                Assert.Equal(new Packet(Op.Notice, A: (int)SshConnectionPhase.Authenticated), msg);
                Assert.Equal(Op.Ready, (await app.Read(ct).WaitAsync(TimeSpan.FromSeconds(10), ct)).Kind);
                break;
            }
            Assert.NotEqual("key", mode);
            Assert.True(msg.Kind is Op.Password or Op.Challenge, msg.Text);
            await app.Send(new(Op.Answer,Text:msg.Kind == Op.Password ? "test-päss" : msg.A == 1 ? "one" : "two", Request:msg.Request),ct);
        }
        if (mode == "challenge")
        {
            // A saved listener announces itself independently of the first terminal
            // frame. Consume its result before issuing a request for a file listing.
            var opened = await Until(app, Op.Result);
            Assert.Equal(Guid.Empty, opened.Request);
            Assert.StartsWith("Listening on 127.0.0.1:", opened.Text);
        }
        await app.Send(new(Op.Resize,A:92,B:32),ct);
        await app.Send(new(Op.Input,Data:Encoding.UTF8.GetBytes("monitor-1")),ct);
        await Until(app,Op.Frame,"monitor-1");
        await app.Send(new(Op.Files,Text:"."),ct);
        Assert.NotNull((await Until(app,Op.Result)).Data);
        await app.Send(new(Op.ListForwards),ct);
        var listeners = JsonSerializer.Deserialize<int[]>((await Until(app,Op.Result)).Data!)!;
        if (mode == "challenge") Assert.True(Assert.Single(listeners) > 0);
        else Assert.Empty(listeners);
        if (mode == "password")
        {
            async Task<Packet> Call(Packet request)
            {
                var id = Guid.NewGuid();
                await app.Send(request with { Request = id }, ct);
                var response = await Until(app,Op.Result);
                Assert.Equal(id,response.Request);
                return response;
            }
            string local = Path.Combine(profile.Folder,"seed.txt");
            var download = new Packet(Op.Download, Data:JsonSerializer.SerializeToUtf8Bytes(new FileTransfer(local,"/seed.txt")));
            Assert.Equal(0,(await Call(download)).A);
            Assert.Equal("initial",File.ReadAllText(local));
            Assert.Equal(-1,(await Call(download)).A);
            var upload = new Packet(Op.Upload,Data:JsonSerializer.SerializeToUtf8Bytes(new FileTransfer(local,"/copy")));
            Assert.Equal(0,(await Call(upload)).A);
            Assert.Equal(-1,(await Call(upload)).A);
            Assert.Equal(0,(await Call(new(Op.Forward,Text:"fixture.local",B:9001))).A);
            var ports = await Call(new(Op.ListForwards));
            int port = Assert.Single(JsonSerializer.Deserialize<int[]>(ports.Data!)!);
            Assert.True(port>0);
            Assert.Equal(-1,(await Call(new(Op.Forward,Text:"fixture.local",A:port,B:9001))).A);
            Assert.Equal(0,(await Call(new(Op.StopForward,A:port))).A);
            Assert.Equal(-1,(await Call(new(Op.StopForward,A:port))).A);
            await app.Send(new(Op.Attach),ct);
            Assert.Equal(-1,(await Until(app,Op.Result)).A);
            Assert.Equal(0,(await Call(new(Op.Forward,Text:"fixture.local",B:9001))).A);
        }
        await app.Send(new(Op.Close),ct);
        await loop.WaitAsync(TimeSpan.FromSeconds(10),ct);
    }
}
