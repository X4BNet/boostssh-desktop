using System.Net.Sockets;

namespace BoostSSH;

/// <summary>RFC 854 framing. Refuse unimplemented options and keep command bytes off the screen.</summary>
internal sealed class Telnet : IShell
{
    private readonly TcpClient client = new() { NoDelay = true };
    private readonly SemaphoreSlim writes = new(1);
    private readonly TelnetDecoder decoder = new();

    public static async Task<Telnet> Open(string host, int port, CancellationToken ct)
    {
        Telnet shell = new();
        try { await shell.client.ConnectAsync(host, port, ct); return shell; }
        catch { await shell.DisposeAsync(); throw; }
    }

    public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        var stream = client.GetStream();
        while (true)
        {
            int n = await stream.ReadAsync(buffer, token);
            if (n == 0) return 0;
            int count = decoder.Decode(buffer.Span[..n]);
            if (decoder.Replies.Count != 0)
            {
                await Send(decoder.Replies.ToArray(), token);
                decoder.Replies.Clear();
            }
            if (count != 0) return count;
        }
    }

    private async Task Send(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        await writes.WaitAsync(token);
        try { await client.GetStream().WriteAsync(bytes, token); }
        finally { writes.Release(); }
    }

    public Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct) =>
        Send(bytes.Span.Contains((byte)255) ? TelnetDecoder.Escape(bytes.Span) : bytes, ct);
    public Task ResizeAsync(int width, int height, CancellationToken token) => Task.CompletedTask;
    public ValueTask DisposeAsync() { client.Dispose(); return ValueTask.CompletedTask; }
}

internal sealed class TelnetDecoder
{
    private const byte Will = 251, Wont = 252, Do = 253, Dont = 254;
    private readonly HashSet<byte> remoteOptions = [], localOptions = [];
    private int state;
    public readonly List<byte> Replies = [];

    public static byte[] Escape(ReadOnlySpan<byte> bytes)
    {
        List<byte> escaped = new(bytes.Length);
        foreach (byte b in bytes) { escaped.Add(b); if (b == 255) escaped.Add(b); }
        return escaped.ToArray();
    }

    // RFC 854 negotiates each direction separately. Repeating an accepted
    // request must not start an acknowledgement loop.
    private void Negotiate(byte option)
    {
        switch (state)
        {
            case Will:
                if (option is not (1 or 3)) Replies.AddRange([255, Dont, option]);
                else if (remoteOptions.Add(option)) Replies.AddRange([255, Do, option]);
                break;
            case Wont:
                if (remoteOptions.Remove(option)) Replies.AddRange([255, Dont, option]);
                break;
            case Do:
                if (option != 3) Replies.AddRange([255, Wont, option]);
                else if (localOptions.Add(option)) Replies.AddRange([255, Will, option]);
                break;
            case Dont:
                if (localOptions.Remove(option)) Replies.AddRange([255, Wont, option]);
                break;
        }
    }

    public int Decode(Span<byte> stream)
    {
        int written = 0;
        foreach (byte b in stream)
        {
            switch (state)
            {
                case 0:
                    if (b == 255) state = 255;
                    else stream[written++] = b;
                    break;
                case 255:
                    if (b == 255) stream[written++] = 255;
                    state = b is >= 250 and <= 254 ? b : 0;
                    break;
                case 250: if (b == 255) state = 1; break;
                case 1: state = b == 240 ? 0 : 250; break;
                default:
                    Negotiate(b);
                    state = 0;
                    break;
            }
        }
        return written;
    }
}
