using System.Buffers.Binary;
using System.Text.Json;
using BoostSSH.Sync;
using BoostSSH.Terminal;
using BoostSSH.Transport.Tests;

namespace BoostSSH.Tests;

// Simulate the native wire protocol with a disposable key. No inherited
// SSH_AUTH_SOCK or installed OpenSSH service participates in these tests.
internal sealed class FixtureAgent(AgentCodec codec) : MemoryStream
{
    public override Task FlushAsync(CancellationToken token)
    {
        var response = codec.Reply(ToArray()[4..]);
        var size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, response.Length);
        SetLength(0);
        Write(size);
        Write(response);
        Position = 0;
        return Task.CompletedTask;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        int read = await base.ReadAsync(buffer, token);
        if (Position == Length) SetLength(0);
        return read;
    }

    internal Task<NativeAgent> Connect(CancellationToken token) => NativeAgent.Attach(this, this, token);
}

public sealed class BrokerSupervisorTests
{
    [Theory]
    [InlineData("agent-login")]
    [InlineData("two")]
    [InlineData("agent")]
    [InlineData("external")]
    public async Task WindowExchangesOneTicketAndNeverHandlesWorkerCredentials(string mode)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        bool external = mode == "external";
        if (external) mode = "agent";
        using var host = await LoopbackServer.StartAsync(mode);
        using var profile = new ProfileFixture();
        var identity = new SyncedIdentity(Guid.NewGuid().ToString(), "Temporary", "test", "test-päss",
            mode == "agent" ? "" : host.Peer.PrivateKey);
        var other = new SyncedIdentity(Guid.NewGuid().ToString(), "Forwarded", "test", PrivateKey: host.Peer.PrivateKey);
        var otherAgent = AgentCodec.Create([other], _ => other);
        bool offline = false;
        using var broker = new CredentialBroker(profile.Store)
        {
            Confirm = _ => true,
            ConnectAgent = (origin, token) => offline ? throw new InvalidOperationException("Agent unavailable.")
                : new FixtureAgent(otherAgent).Connect(token)
        };
        var target = new SyncedConnection(Guid.NewGuid().ToString(), "Test", "127.0.0.1", host.Peer.Port, "test",
            IdentityId: identity.Id);
        broker.Account.Edit(s => { s.Upsert(identity); s.Upsert(other); s.Upsert(target); });
        using var desktop = new PipePair();
        using var control = new PipePair();
        using var transport = new PipePair();
        using var client = new BrokerChannel(control.B);
        client.Listen((_, _) => throw new InvalidOperationException());
        using var window = new Account(new Profiles(client));
        var supervisor = new Supervisor(Guid.NewGuid().ToString(), broker)
        {
            StartChild = (role, _) => Task.FromResult<(System.Diagnostics.Process?, Link)>(
                (null, role == "--desktop" ? desktop.A : transport.A)),
            StartControl = (_, _, _) => Task.FromResult(new BrokerChannel(control.A))
        };
        var running = supervisor.Run();
        Assert.Equal(Op.Launch, (await desktop.B.Read(ct)).Kind);
        window.RefreshBroker();
        var safe = Assert.Single(window.State.Connections);
        Assert.All(window.State.Identities, key =>
        {
            Assert.DoesNotContain("PRIVATE KEY", key.PrivateKey);
            Assert.DoesNotContain(identity.Password, key.Password);
        });
        if (mode == "agent")
        {
            var grant = ForwardGrant.Bind(safe, external
                ? new(AgentMode.Selected, [otherAgent.Keys.Single().Fingerprint], new(AgentSource.System))
                : new(AgentMode.Selected, [other.Id]));
            Assert.True(await client.Request<bool>("forward.save", grant, ct));
        }
        var id = Guid.NewGuid();
        await desktop.B.Send(new(Op.Open, id, "unknown", Start: new("wrong.invalid", 22, "other", "ssh")), ct);
        Assert.Equal(Op.Fail, (await desktop.B.Read(ct)).Kind);
        if (external)
        {
            offline = true;
            var failed = await client.Request<string>("issue", new LoginRequest(id, safe, window.Revision), ct);
            await desktop.B.Send(new(Op.Open, id, failed), ct);
            Assert.Equal(new Packet(Op.Fail, id, "Agent unavailable."), await desktop.B.Read(ct));
            Assert.False(broker.PermitWorker(id));
            offline = false;
        }
        var grantId = await client.Request<string>("issue", new LoginRequest(id, safe, window.Revision), ct);
        var opening = new Packet(Op.Open, id, grantId);
        await desktop.B.Send(opening, ct);
        var header = await desktop.B.Read(ct);
        Assert.Equal(Op.Attached, header.Kind);
        Assert.Null(header.Start);
        Assert.NotEqual(grantId, header.Text);
        await desktop.B.Send(opening, ct);
        Assert.Equal(Op.Fail, (await desktop.B.Read(ct)).Kind);
        // The window has no route to the agent channels or credential store.
        await desktop.B.Send(new(Op.AgentLogin, id, Data: [11]), ct);
        await desktop.B.Send(new(Op.AgentForward, id, Data: [11]), ct);
        await desktop.B.Send(new(Op.Call, id, "view"), ct);
        var worker = Worker.Run(transport.B);
        bool verified = false, ready = false;
        string command = mode == "agent" ? "agent-login" : "terminal-check";
        string expected = mode == "agent" ? "authenticated" : command;
        while (true)
        {
            var message = await desktop.B.Read(ct);
            Assert.Equal(id, message.Id);
            switch (message.Kind)
            {
                case Op.AskHost:
                    Assert.Equal(host.Peer.HostKey, JsonSerializer.Deserialize<string[]>(message.Data!)![1]);
                    verified = true;
                    await desktop.B.Send(new(Op.Answer, id, "once", Request: message.Request), ct);
                    break;
                case Op.Ready:
                    Assert.True(verified);
                    ready = true;
                    await desktop.B.Send(new(Op.Input, id, Data: System.Text.Encoding.ASCII.GetBytes(command)), ct);
                    break;
                case Op.Frame:
                    await desktop.B.Send(new(Op.Drawn, id), ct);
                    if (!ready || !JsonSerializer.Deserialize<TerminalSnapshot>(message.Data!)!.VisibleText().Contains(expected)) break;
                    await desktop.B.Send(new(Op.Close, id), ct);
                    Assert.Equal(0, await worker.WaitAsync(ct));
                    transport.B.Dispose();
                    while ((await desktop.B.Read(ct)).Kind != Op.Ended) ct.ThrowIfCancellationRequested();
                    Assert.False(broker.PermitWorker(id));
                    await desktop.B.Send(new(Op.Exit), ct);
                    Assert.Equal(0, await running.WaitAsync(ct));
                    return;
                case Op.Notice: break;
                default: Assert.Fail("Unexpected window message " + message.Kind); break;
            }
        }
    }
}
