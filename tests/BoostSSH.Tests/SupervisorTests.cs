using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Channels;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public class SupervisorTests
{
    private readonly Channel<Link> desktop = Channel.CreateUnbounded<Link>();
    private readonly Channel<Link> workers = Channel.CreateUnbounded<Link>();
    private readonly string instance = Guid.NewGuid().ToString();
    private bool fail;
    private Task<(Process?,Link)> Spawn(string role, CancellationToken ct)
    {
        if (fail) throw new IOException("Child did not start");
        PipePair pipe = new();
        (role == "--desktop" ? desktop : workers).Writer.TryWrite(pipe.B);
        return Task.FromResult< (Process?, Link)>((null, pipe.A));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RebindsWithoutReplayAfterDesktopDeath(bool hidden)
    {
        using var timer = new CancellationTokenSource(15000);
        var ct = timer.Token;
        var supervisor = new Supervisor(instance) { StartChild = Spawn };
        var running = supervisor.Run();
        using var ui = await desktop.Reader.ReadAsync(ct);
        Assert.Equal(Op.Launch, (await ui.Read(ct)).Kind);
        for (int i = 0; i < 2; i++)
        {
            using (var launch = new NamedPipeClientStream(".", instance, PipeDirection.Out))
                await launch.ConnectAsync(2000, ct);
            Assert.Equal(Op.Launch, (await ui.Read(ct)).Kind);
        }
        Guid id = Guid.NewGuid();
        var opening = new Packet(Op.Open, id, "title", Start:new("host",22,"name","ssh"));
        await ui.Send(opening,ct);
        using var worker = await workers.Reader.ReadAsync(ct);
        var header = await ui.Read(ct);
        Assert.Equal(Op.Attached, header.Kind);
        Assert.Null(header.Start);
        Assert.Equal(opening,await worker.Read(ct));
        var location = new Placement(Guid.NewGuid(),2,hidden,0,1,800,500,true);
        await ui.Send(new(Op.Layout,id,Place:location),ct);
        Assert.Equal(location,(await worker.Read(ct)).Place);
        await ui.Send(new(Op.Input,Guid.NewGuid(),Text:"ignore"),ct);
        await ui.Send(new(Op.Input,id,Text:"one"),ct);
        Assert.Equal("one",(await worker.Read(ct)).Text);
        ui.Dispose();
        using var recovered = await desktop.Reader.ReadAsync(ct);
        Assert.Equal(header with { Place = location },await recovered.Read(ct));
        Assert.Equal(Op.Attach, (await worker.Read(ct)).Kind);
        // Even old hidden placements are restored visibly, without an extra launcher.
        await worker.Send(new(Op.Ready,Guid.NewGuid()),ct);
        Assert.Equal(new Packet(Op.Ready,id),await recovered.Read(ct));
        await recovered.Send(new(Op.Close,id),ct);
        Assert.Equal(Op.Close, (await worker.Read(ct)).Kind);
        worker.Dispose();
        Assert.Equal(new Packet(Op.Ended,id), await recovered.Read(ct));
        fail = true;
        await recovered.Send(opening,ct);
        Assert.Equal(Op.Fail, (await recovered.Read(ct)).Kind);
        await recovered.Send(new(Op.Exit),ct);
        Assert.Equal(0,await running.WaitAsync(ct));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(3, false)]
    public async Task FailedRelaunchKeepsTheSupervisorOnlyWhileWorkersRemain(int failures, bool relaunch)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        int attempts = 0;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new Supervisor(instance)
        {
            StartChild = (role, ct) =>
            {
                if (role == "--desktop" && ++attempts > 1 && attempts <= failures + 1)
                {
                    if (attempts == failures + 1) failed.SetResult();
                    throw new IOException("Temporary startup failure");
                }
                return Spawn(role, ct);
            }
        };
        var running = supervisor.Run();
        using var ui = await desktop.Reader.ReadAsync(token);
        Assert.Equal(Op.Launch, (await ui.Read(token)).Kind);
        var open = new Packet(Op.Open, Guid.NewGuid(), "Build", Start: new("host", 22, "test", "ssh"));
        await ui.Send(open, token);
        using var worker = await workers.Reader.ReadAsync(token);
        Assert.Equal(open, await worker.Read(token));
        var header = await ui.Read(token);
        ui.Dispose();

        if (failures == 3)
        {
            await failed.Task.WaitAsync(token);
            if (!relaunch)
            {
                // No desktop can send Exit once the remote side closes the last session.
                worker.Dispose();
                Assert.Equal(1, await running.WaitAsync(token));
                return;
            }
            // A manual launch must still find the original worker.
            using var launch = new NamedPipeClientStream(".", instance, PipeDirection.Out);
            await launch.ConnectAsync(2000, token);
        }
        var replacement = desktop.Reader.ReadAsync(token).AsTask();
        if (await Task.WhenAny(replacement, running) == running)
            Assert.Fail($"Supervisor stopped during recovery with status {await running}.");
        using var recovered = await replacement;
        Assert.Equal(failures + 2, attempts);
        Assert.Equal(header, await recovered.Read(token));
        Assert.Equal(Op.Attach, (await worker.Read(token)).Kind);
        Assert.False(workers.Reader.TryRead(out _));
        await worker.Send(new(Op.Ready), token);
        Assert.Equal(new Packet(Op.Ready, open.Id), await recovered.Read(token));
        await recovered.Send(new(Op.Exit), token);
        Assert.Equal(0, await running.WaitAsync(token));
    }

    [Fact]
    public async Task RateLimitStartsWhenDesktopKeepsFailing()
    {
        using var timer = new CancellationTokenSource(15000);
        var ct = timer.Token;
        var run = new Supervisor(instance) { StartChild = Spawn }.Run();
        for (int i = 0; i < 4; i++)
        {
            using var ui = await desktop.Reader.ReadAsync(ct);
            Assert.Equal(Op.Launch,(await ui.Read(ct)).Kind);
        }
        Assert.Equal(1, await run.WaitAsync(ct));
    }

    [Fact]
    public void RouteFollowsNearestJumpFirst()
    {
        var jump1 = new SyncedConnection("a","a","host");
        var jump2 = new SyncedConnection("b","b","host",ViaId:"a");
        var destination = new SyncedConnection("c","c","host",ViaId:"b");
        Assert.Equal(new[]{ jump1,jump2 }, App.Route(destination,[jump2,jump1]));
        Assert.Throws<InvalidOperationException>(()=>App.Route(destination,[jump1]));
        Assert.Throws<InvalidOperationException>(()=>App.Route(destination,[jump1 with{ViaId="c"},jump2]));
        Assert.Throws<InvalidOperationException>(()=>App.Route(destination,[jump1 with{Protocol="telnet"},jump2]));
    }

    [Fact]
    public void AuthenticationLockoutIsLocal()
    {
        Assert.Throws<ArgumentException>(()=>LockCode.Create("123"));
        Assert.Throws<ArgumentException>(()=>LockCode.Create("abcdef"));
        var code = LockCode.Create("123456");
        for (int i=0;i<5;i++) Assert.False(code.Verify("0000",200,out code));
        Assert.False(code.Verify("123456",229,out code));
        Assert.True(code.Verify("123456",230,out code));
        Assert.Equal(0,code.Tries);
    }

    [Fact]
    public async Task SavedActivationSurvivesDesktopReplacementUntilAcknowledged()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var request = new BoostSSH.Launching.LaunchRequest(Guid.NewGuid(), ConnectionId: "saved");
        var supervisor = new Supervisor(instance) { StartChild = Spawn };
        var running = supervisor.Run(request);
        using var first = await desktop.Reader.ReadAsync(ct);
        var packet = await first.Read(ct);
        Assert.Equal(request, BoostSSH.Launching.LaunchRequest.Decode(packet.Data!));
        first.Dispose();
        using var second = await desktop.Reader.ReadAsync(ct);
        var replay = await second.Read(ct);
        Assert.Equal(packet.Request, replay.Request);
        Assert.Equal(request, BoostSSH.Launching.LaunchRequest.Decode(replay.Data!));
        await second.Send(new(Op.Activated, Request: request.RequestId), ct);
        await second.Finish();
        second.Dispose();
        using var third = await desktop.Reader.ReadAsync(ct);
        var plain = await third.Read(ct);
        Assert.Equal(Op.Launch, plain.Kind);
        Assert.Null(plain.Data);

        async Task Send(BoostSSH.Launching.LaunchRequest value)
        {
            using var client = new NamedPipeClientStream(".", instance, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(ct);
            await BoostSSH.Launching.LaunchRequest.Write(client, value, ct);
            var ack = new byte[1];
            await client.ReadExactlyAsync(ack, ct);
            Assert.Equal(1, ack[0]);
        }
        await Send(request); // Already acknowledged: do not replay.
        var next = request with { RequestId = Guid.NewGuid() };
        await Send(next);
        Assert.Equal(next, BoostSSH.Launching.LaunchRequest.Decode((await third.Read(ct)).Data!));
        await third.Send(new(Op.Exit), ct);
        Assert.Equal(0, await running.WaitAsync(ct));
    }

    [Fact]
    public async Task MalformedExternalRequestDoesNotBreakTheActivationListener()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var supervisor = new Supervisor(instance) { StartChild = Spawn };
        var running = supervisor.Run();
        using var ui = await desktop.Reader.ReadAsync(ct);
        Assert.Equal(Op.Launch, (await ui.Read(ct)).Kind);
        using (var invalid = new NamedPipeClientStream(".", instance, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await invalid.ConnectAsync(ct);
            await invalid.WriteAsync(new byte[] { 255, 255, 255, 127 }, ct);
        }
        var request = new BoostSSH.Launching.LaunchRequest(Guid.NewGuid(), Destination: "alice@host");
        using (var valid = new NamedPipeClientStream(".", instance, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await valid.ConnectAsync(ct);
            await BoostSSH.Launching.LaunchRequest.Write(valid, request, ct);
            var ack = new byte[1];
            await valid.ReadExactlyAsync(ack, ct);
            Assert.Equal(1, ack[0]);
        }
        Assert.Equal(request, BoostSSH.Launching.LaunchRequest.Decode((await ui.Read(ct)).Data!));
        await ui.Send(new(Op.Exit), ct);
        Assert.Equal(0, await running.WaitAsync(ct));
    }
}
