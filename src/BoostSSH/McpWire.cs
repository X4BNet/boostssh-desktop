using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace BoostSSH;

// Independent of Link and BrokerChannel. No packet type here can carry a login,
// keyboard input, or any of the supervisor's private control operations.
internal static class McpWire
{
    internal static string Name => ProcessPlatform.Current.Instance(Paths.ProfileId) + ".mcp.v1";
    internal const int Limit = 256 * 1024;
    internal const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static async Task Send<T>(Stream stream, T value, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > Limit) throw new InvalidDataException();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(bytes, ct);
    }

    internal static async Task<T> Read<T>(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > Limit) throw new InvalidDataException();
        byte[] bytes = GC.AllocateUninitializedArray<byte>(length);
        await stream.ReadExactlyAsync(bytes, ct);
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException();
    }

    internal static int Peer(PipeStream pipe)
    {
        var platform = ProcessPlatform.Current;
        int id = platform.PeerId(pipe);
        if (id <= 0 || !platform.MatchesImage(id, Environment.ProcessPath!))
            throw new UnauthorizedAccessException();
        return id;
    }
}

internal sealed class McpBridgeClient(string? endpoint = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim serial = new(1, 1);
    private NamedPipeClientStream? pipe;

    internal async Task<McpReply> Call(McpRequest request, CancellationToken ct)
    {
        await serial.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(55));
            if (pipe == null)
            {
                pipe = new NamedPipeClientStream(".", endpoint ?? McpWire.Name, PipeDirection.InOut, McpWire.Options);
                await pipe.ConnectAsync(600, timeout.Token);
                McpWire.Peer(pipe);
            }
            await McpWire.Send(pipe, request, timeout.Token);
            var reply = await McpWire.Read<McpReply>(pipe, timeout.Token);
            if (reply.State is "denied" or "timed_out")
            {
                pipe.Dispose();
                pipe = null;
            }
            return reply;
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or
            JsonException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or System.ComponentModel.Win32Exception)
        {
            // Never replay a command after an uncertain delivery.
            pipe?.Dispose();
            pipe = null;
            ct.ThrowIfCancellationRequested();
            return new(e is OperationCanceledException ? "timed_out" : "desktop_unavailable");
        }
        finally { serial.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        pipe?.Dispose();
        return ValueTask.CompletedTask;
    }
}

// Bind approval to the actual parent of --mcp and this connection. MCP
// clientInfo is informational and has no effect on access decisions.
internal sealed class McpCaller : IDisposable
{
    private readonly Process bridge, host;
    internal string Path { get; }
    internal int Pid => host.Id;
    internal int BridgeId => bridge.Id;
    internal long Started { get; }

    private McpCaller(Process bridge, Process host)
    {
        this.bridge = bridge;
        this.host = host;
        Started = host.StartTime.ToUniversalTime().ToFileTimeUtc();
        Path = host.MainModule?.FileName ?? throw new UnauthorizedAccessException();
        if (Started > bridge.StartTime.ToUniversalTime().ToFileTimeUtc() || !Alive)
            throw new UnauthorizedAccessException();
    }

    internal bool Alive => !host.HasExited && !bridge.HasExited &&
        ProcessPlatform.Current.ParentId(bridge) == host.Id && ProcessPlatform.Current.MatchesImage(host.Id, Path);

    internal static McpCaller Inspect(PipeStream stream)
    {
        var bridge = Process.GetProcessById(McpWire.Peer(stream));
        Process? host = null;
        try
        {
            int parent = ProcessPlatform.Current.ParentId(bridge);
            if (parent <= 0) throw new UnauthorizedAccessException();
            host = Process.GetProcessById(parent);
            return new(bridge, host);
        }
        catch
        {
            host?.Dispose();
            bridge.Dispose();
            throw;
        }
    }

    public void Dispose() { host.Dispose(); bridge.Dispose(); }
}
