using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BoostSSH.Terminal;
using BoostSSH.Transport;

namespace BoostSSH;

internal interface IShell : IAsyncDisposable
{
    Task<int> ReadAsync(Memory<byte> buffer, CancellationToken token);
    Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token);
    Task ResizeAsync(int columns, int rows, CancellationToken token);
}

internal sealed class SshSession(SshShell ssh) : IShell
{
    internal SshShell Ssh => ssh;
    public Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => ssh.ReadAsync(buffer, ct);
    public Task WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct) => ssh.WriteAsync(buffer, ct);
    public Task ResizeAsync(int width, int height, CancellationToken ct) => ssh.ResizeAsync(width, height, ct);
    public ValueTask DisposeAsync() => ssh.DisposeAsync();
}

internal enum ConnectionFailure { Other, Timeout, Network, MissingFile }

internal sealed partial class Worker(Link parent, string? profileRoot = null) : ISshPrompts
{
    private readonly CancellationTokenSource stop = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource<byte[]>> agentRequests = new();

    private sealed class PrivateAgent(Worker owner, Op operation, int hop) : IForwardedAgent
    {
        public async Task<byte[]> ReplyAsync(byte[] packet, CancellationToken token)
        {
            var request = Guid.NewGuid();
            var done = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.agentRequests[request] = done;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token, owner.stop.Token);
            cancel.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await owner.parentLink.Send(new(operation, B: hop, Request: request, Data: packet.ToArray()), cancel.Token);
                return await done.Task.WaitAsync(cancel.Token);
            }
            finally { owner.agentRequests.TryRemove(request, out _); }
        }
    }
    private Link parentLink => parent;
    private readonly TerminalEngine engine = new(90, 28);
    private readonly WorkerFiles files = new(parent);
    private readonly object gate = new();
    private readonly Channel<bool> updates = Channel.CreateBounded<bool>(1);
    private readonly Channel<Packet> commands = Channel.CreateBounded<Packet>(32);
    private readonly ByteRing outbound = new(32768);
    private bool painting, hidden;
    private bool utf8 = true;
    private volatile bool ready;
    private volatile Packet? connecting;
    private int offset;
    private Packet? prompt;
    private TaskCompletionSource<string?>? answer;

    public static async Task<int> Run(Link parent, string? profileRoot = null)
    {
        var first = await parent.Read();
        if (first is not { Kind: Op.Open, Start: { } spec }) return 1;
        var worker = new Worker(parent, profileRoot);
        try
        {
            await worker.RunSession(spec);
            return 0;
        }
        catch (Exception ex) when (ex is OperationCanceledException or EndOfStreamException or ChannelClosedException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Paths.Log(ex);
            try
            {
                var failure = ex switch
                {
                    TimeoutException => ConnectionFailure.Timeout,
                    System.Net.Sockets.SocketException => ConnectionFailure.Network,
                    FileNotFoundException => ConnectionFailure.MissingFile,
                    _ => ConnectionFailure.Other
                };
                await parent.Send(new(Op.Fail, A: (int)failure));
                await parent.Finish();
            }
            catch (Exception sendError) when (sendError is IOException or TimeoutException or ChannelClosedException) { }
            return 1;
        }
        finally { worker.stop.Cancel(); worker.engine.Dispose(); }
    }

    private sealed class JumpPrompts(Worker owner, int hop, string host) : ISshPrompts
    {
        public ValueTask ReportPhaseAsync(SshConnectionPhase phase, CancellationToken ct) =>
            owner.ReportPhase(phase, hop, ct);
        public Task<HostKeyDecision> VerifyHostKeyAsync(SshHostKey key, CancellationToken ct) =>
            owner.VerifyHostKeyAsync(key, ct, hop);
        public Task<string?> GetPasswordAsync(CancellationToken ct) =>
            owner.Ask(new(Op.Password, Text: host, B: hop, Request: Guid.NewGuid()), ct);
        public Task<string?> GetKeyPassphraseAsync(string path, CancellationToken ct) =>
            owner.Ask(new(Op.Passphrase, Text: host, B: hop, Request: Guid.NewGuid()), ct);
        public Task<string?> GetChallengeAsync(string name, string instruction, string prompt, bool echo, CancellationToken ct) =>
            owner.Ask(new(Op.Challenge, Text: host + " · " + instruction + "\n" + prompt, A: echo ? 1 : 0,
                B: hop, Request: Guid.NewGuid()), ct);
    }

    public ValueTask ReportPhaseAsync(SshConnectionPhase phase, CancellationToken ct) =>
        ReportPhase(phase, 0, ct);

    private ValueTask ReportPhase(SshConnectionPhase phase, int hop, CancellationToken ct)
    {
        var notice = new Packet(Op.Notice, A: (int)phase, B: hop);
        connecting = notice;
        return parent.Send(notice, ct);
    }

    private SshOptions Options(StartSpec spec, int index = 0) => new(spec.Host, spec.Port, spec.User)
    {
        Columns = 90, Rows = 28, TerminalType = TerminalCatalog.Type(spec.TerminalType),
        LoginAgent = spec.LoginAgent ? new PrivateAgent(this, Op.AgentLogin, index) : null,
        ForwardedAgent = spec.ForwardAgent && index == 0 ? new PrivateAgent(this, Op.AgentForward, 0) : null,
        RequirePostQuantum = spec.PqOnly, JumpHosts = (spec.JumpHosts ?? [])
            .Select((hop,i) => new SshJump(Options(hop, i + 1), new JumpPrompts(this, i + 1, hop.Host))).ToList()
    };

    private async Task<IShell> StartMosh(StartSpec spec, CancellationToken ct)
    {
        using var launch = await SshShell.BootstrapMoshAsync(Options(spec), this, ct, spec.MoshCommand);
        moshBootstrap = launch.Bootstrap;
        moshEndpoint = launch.RemoteEndpoint;
        return LocalPty.Open("", launch);
    }

    private async Task RunSession(StartSpec spec)
    {
        infoSpec = spec;
        utf8 = spec.Utf8;
        engine.SetTheme(spec.Theme);

        var ct = stop.Token;
        var reader = Receive(ct);
        try
        {
            if (spec.Protocol == "telnet") await ReportPhaseAsync(SshConnectionPhase.Connecting, ct);
            await using IShell shell = spec.Protocol switch
            {
                "local" => LocalPty.Open(spec.Host),
                "mosh" => await StartMosh(spec, ct),
                "telnet" => await Telnet.Open(spec.Host, spec.Port, ct),
                "ssh" => new SshSession(await SshShell.ConnectAsync(Options(spec), this, ct)),
                _ => throw new NotSupportedException($"Unsupported transport: {spec.Protocol}.")
            };
            await using var work = files;
            infoSsh = (shell as SshSession)?.Ssh;
            engine.ResponseRequested += Respond;
            ready = true;
            connecting = null;
            await parent.Send(new(Op.Ready, Details: SnapshotInfo()), ct);
            if (spec.Protocol == "ssh" && profileRoot != null)
            {
                try { recording = BoostSSH.Transcripts.TranscriptWriter.Open(profileRoot, spec.Host, spec.User, utf8); }
                catch (Exception) { await parent.Send(new(Op.Notice, Text: "Could not start transcript"), ct); }
                if (recording != null) await parent.Send(new(Op.Notice, Text: "Recording"), ct);
            }
            if (!string.IsNullOrEmpty(spec.Startup))
            {
                var startup = (utf8 ? Encoding.UTF8 : Encoding.Latin1).GetBytes(spec.Startup + "\r");
                await shell.WriteAsync(startup, ct);
                Interlocked.Add(ref sentBytes, startup.Length);
            }


            var output = Consume(shell, ct);
            var drawing = Draw(ct);
            var tasks = new[] { reader, output, SendInput(shell, ct), drawing, work.Execute(shell, ct) };
            if (spec.Forwards is { Length: > 0 } forwards)
                foreach (var f in forwards)
                    await work.Requests.Writer.WriteAsync(new(Op.Forward, Text: f.Host, A: f.LocalPort, B: f.RemotePort), ct);
            var completed = await Task.WhenAny(tasks);
            if (completed == output && !ct.IsCancellationRequested)
            {
                // The desktop keeps disconnected terminals visible. Drain any
                // in-flight paint before sending the last, possibly hidden frame.
                updates.Writer.TryComplete();
                await drawing;
            }
            stop.Cancel();
            await completed;
            if (completed == output) await parent.Finish();
        }
        finally
        {
            stop.Cancel();
            recording?.Dispose();
        }
    }

    private async Task Receive(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var msg = await parent.Read(ct);
                switch (msg.Kind)
                {
                    case Op.Info:
                        await parent.Send(new(Op.Result, Request: msg.Request, Details: SnapshotInfo()), ct);
                        break;
                    case Op.Close: return;
                    case Op.AgentResponse:
                        if (agentRequests.TryGetValue(msg.Request, out var pendingAgent))
                            pendingAgent.TrySetResult(msg.Data ?? [5]);
                        break;
                    case Op.Answer:
                        lock (gate)
                            if (msg.Request == prompt?.Request) answer?.TrySetResult(msg.Text);
                        break;
                    case Op.Files or Op.Download or Op.Upload or Op.Forward or Op.ListForwards or Op.StopForward:
                        await files.Requests.Writer.WriteAsync(msg, ct);
                        break;
                    case Op.Attach:
                        files.Requests.Writer.TryWrite(new(Op.ResumeFiles));
                        Packet? pending;
                        lock (gate)
                        {
                            pending = prompt;
                            painting = false; dirty = true;
                            updates.Writer.TryWrite(true);
                        }
                        if (ready) await parent.Send(new(Op.Ready, Details: SnapshotInfo()), ct);
                        else if (connecting is { } notice) await parent.Send(notice, ct);
                        if (pending != null) await parent.Send(pending, ct);
                        break;
                    case Op.Drawn:
                        lock (gate)
                        {
                            painting = false;
                            if (dirty) updates.Writer.TryWrite(true);
                        }
                        break;
                    case Op.Layout:
                        lock (gate)
                        {
                            hidden = msg.Place is { Hidden: true } or { Active: false };
                            if (!hidden) MarkDirty();
                        }
                        break;
                    case Op.Theme:
                        lock (gate) { engine.SetTheme(msg.A); MarkDirty(); }
                        break;
                    case Op.Scroll:
                        lock (gate) { offset = Math.Clamp(msg.A, 0, 10000); MarkDirty(); }
                        break;
                    case Op.Input or Op.Resize:
                        // Only desktop input returns to live output. Automatic terminal replies
                        // share the write queue and may complete after a newer scroll request.
                        if (msg.Kind == Op.Input && msg.Data is { Length: > 0 })
                            lock (gate) if (offset != 0) { offset = 0; MarkDirty(); }
                        await commands.Writer.WriteAsync(msg, ct);
                        break;
                }
            }
        }
        finally { stop.Cancel(); }
    }

    private async Task Consume(IShell shell, CancellationToken ct)
    {
        var input = new ByteRing(32768);
        while (true)
        {
            int read = await shell.ReadAsync(input.Free, ct);
            if (read == 0) return;
            Interlocked.Add(ref receivedBytes, read);
            if (recording != null)
            {
                recording.Append(input.Free.Span[..read]);
                if (recording.Failed)
                {
                    recording.Finish(false);
                    recording = null;
                    await parent.Send(new(Op.Notice, Text: "Recording failed"), ct);
                }
            }
            input.Advance(read);
            lock (gate)
            {
                while (input.Count > 0)
                {
                    int n = input.Used.Length;
                    if (utf8) engine.Feed(input.Used.Span);
                    else engine.FeedLatin1(input.Used.Span);
                    input.Consume(n);
                }
                MarkDirty();
            }
        }
    }

    private void Respond(byte[] response)
    {
        if (!commands.Writer.TryWrite(new(Op.Input, Data: response)))
            throw new IOException("Terminal reply queue full.");
    }

    private async Task SendInput(IShell shell, CancellationToken ct)
    {
        await foreach (var cmd in commands.Reader.ReadAllAsync(ct))
        {
            if (cmd.Kind == Op.Resize)
            {
                int columns = Math.Clamp(cmd.A, 2, 400), rows = Math.Clamp(cmd.B, 1, 200);
                await shell.ResizeAsync(columns, rows, ct);
                lock (gate) { engine.Resize(columns, rows); MarkDirty(); }
                continue;
            }
            if (cmd.Data is not { } bytes) continue;
            int pos = 0;
            while (pos < bytes.Length)
            {
                int n = Math.Min(bytes.Length - pos, outbound.Free.Length);
                bytes.AsSpan(pos, n).CopyTo(outbound.Free.Span);
                outbound.Advance(n);
                pos += n;
                await shell.WriteAsync(outbound.Used, ct);
                Interlocked.Add(ref sentBytes, n);
                outbound.Consume(n);
            }
        }
    }

    private BoostSSH.Transcripts.TranscriptWriter? recording;
    private bool dirty;
    private void MarkDirty()
    {
        dirty = true;
        if (!painting && !hidden) updates.Writer.TryWrite(true);
    }

    private async Task Draw(CancellationToken ct)
    {
        await foreach (var _ in updates.Reader.ReadAllAsync(ct))
        {
            if (TakeFrame(final: false) is not { } frame) continue;
            await SendFrame(frame, ct);
            await Task.Delay(12, ct); // No timer remains scheduled while idle.
        }
        // EOF has no future Drawn/Layout message to trigger a deferred paint.
        if (TakeFrame(final: true) is { } last) await SendFrame(last, ct, final: true);
    }

    private TerminalSnapshot? TakeFrame(bool final)
    {
        lock (gate)
        {
            if (!dirty || (!final && (hidden || painting))) return null;
            dirty = false;
            painting = true;
            return engine.Snapshot(offset);
        }
    }

    private ValueTask SendFrame(TerminalSnapshot frame, CancellationToken ct, bool final = false) =>
        parent.Send(new(Op.Frame, Data: JsonSerializer.SerializeToUtf8Bytes(frame, WorkerJson.Default.TerminalSnapshot),
            Details: SnapshotInfo(refreshEncryption: false) with { State = final ? "Disconnected" : "Connected" }), ct);

    private async Task<string?> Ask(Packet request, CancellationToken ct)
    {
        TaskCompletionSource<string?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) { prompt = request; answer = result; }
        try
        {
            await parent.Send(request, ct);
            return await result.Task.WaitAsync(ct);
        }
        finally { lock (gate) { answer = null; prompt = null; } }
    }

    public Task<HostKeyDecision> VerifyHostKeyAsync(SshHostKey key, CancellationToken ct) => VerifyHostKeyAsync(key, ct, 0);

    private async Task<HostKeyDecision> VerifyHostKeyAsync(SshHostKey key, CancellationToken ct, int hop)
    {
        var result = await Ask(new(Op.AskHost, Text: key.Host, A: key.Port, B: hop,
            Data: JsonSerializer.SerializeToUtf8Bytes(new[] { key.Algorithm, key.Base64, key.Fingerprint }, WorkerJson.Default.StringArray),
            Request: Guid.NewGuid()), ct);
        return result switch { "save" => HostKeyDecision.Save, "once" => HostKeyDecision.Once, _ => HostKeyDecision.Cancel };
    }

    public Task<string?> GetChallengeAsync(string name, string instruction, string prompt, bool echo, CancellationToken ct) =>
        Ask(new(Op.Challenge, Text: instruction + "\n" + prompt, A: echo ? 1 : 0, Request: Guid.NewGuid()), ct);
    public Task<string?> GetPasswordAsync(CancellationToken ct) =>
        Ask(new(Op.Password, Request: Guid.NewGuid()), ct);
    public Task<string?> GetKeyPassphraseAsync(string path, CancellationToken ct) =>
        Ask(new(Op.Passphrase, Text: path, Request: Guid.NewGuid()), ct);
}

internal sealed class ByteRing(int capacity)
{
    private readonly byte[] data = new byte[capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity))];
    private int read, write;
    public int Count { get; private set; }
    public Memory<byte> Free => data.AsMemory(write, Math.Min(data.Length - Count, data.Length - write));
    public ReadOnlyMemory<byte> Used => data.AsMemory(read, Math.Min(Count, data.Length - read));

    public void Advance(int n)
    {
        if ((uint)n > Free.Length) throw new ArgumentOutOfRangeException(nameof(n));
        write = (write + n) % data.Length;
        Count += n;
    }

    public void Consume(int n)
    {
        if ((uint)n > Used.Length) throw new ArgumentOutOfRangeException(nameof(n));
        read = (read + n) % data.Length;
        Count -= n;
    }
}
