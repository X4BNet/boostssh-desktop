using System.Buffers.Binary;
using System.Text;

namespace BoostSSH.Transport;

public sealed record SshFileEntry(string Name, bool IsDirectory, long? Size, DateTimeOffset? ModifiedAt);

/// <summary>SFTP v3 over a dedicated asynchronous channel. libssh's built-in SFTP requires a
/// blocking session, which would stall the sibling PTY. Only one exchange is in flight here.</summary>
public sealed class SshFiles : IAsyncDisposable
{
    private const int ChunkSize = 32768;
    private readonly SshShell.Channel channel;
    private readonly TimeSpan timeout;
    private readonly SemaphoreSlim serial = new(1, 1);
    private uint sequence;

    private SshFiles(SshShell.Channel channel, TimeSpan timeout)
    {
        this.channel = channel;
        this.timeout = timeout;
    }

    internal static async Task<SshFiles> InitializeAsync(SshShell.Channel channel, TimeSpan timeout, CancellationToken token)
    {
        var client = new SshFiles(channel, timeout);
        await client.ExchangeAsync(new Packet(Init, 3), Version, token);
        return client;
    }

    public async Task<IReadOnlyList<SshFileEntry>> ListAsync(string path, CancellationToken token = default)
    {
        var files = new List<SshFileEntry>();
        await WithHandleAsync(path, OpenDirectory, 0, async handle =>
        {
            while (true)
            {
                var packet = await ExchangeAsync(Request(ReadDirectory).Bytes(handle), Names, token);
                if (packet == null) break;
                uint count = packet.Uint32();
                if (count == 0) throw new InvalidDataException("Empty SFTP name packet.");
                for (uint i = 0; i < count; ++i)
                {
                    var entry = packet.Entry();
                    if (entry.Name is not ("." or "..")) files.Add(entry);
                    if (files.Count > 100000) throw new InvalidDataException("SFTP directory is too large.");
                }
            }
        }, token);
        return files;
    }

    public Task DownloadAsync(string path, Stream destination, CancellationToken token = default) =>
        WithHandleAsync(path, Open, 1, async handle =>
        {
            ulong offset = 0;
            while (true)
            {
                var request = Request(Read).Bytes(handle).Uint64(offset).Uint32(ChunkSize);
                var packet = await ExchangeAsync(request, Data, token);
                if (packet == null) break;
                byte[] bytes = packet.Bytes();
                if (bytes.Length is 0 or > ChunkSize) throw new InvalidDataException("Invalid SFTP data length.");
                await destination.WriteAsync(bytes, token);
                offset += (uint)bytes.Length;
            }
        }, token);

    /// <summary>Write a new sibling file, close it and publish it with SFTP v3's non-overwriting rename.</summary>
    public async Task UploadAsync(string path, Stream source, CancellationToken token = default)
    {
        SshOptions.ValidateText(path, nameof(path));
        string staging = path[..(path.LastIndexOf('/') + 1)] + ".boostssh-" + Guid.NewGuid().ToString("N") + ".part";
        bool created = false;
        try
        {
            await WithHandleAsync(staging, Open, 0x02 | 0x08 | 0x20, async handle =>
            {
                created = true;
                ulong offset = 0;
                byte[] buffer = new byte[ChunkSize];
                int count;
                while ((count = await source.ReadAsync(buffer, token)) != 0)
                {
                    var request = Request(Write).Bytes(handle).Uint64(offset).Bytes(buffer.AsSpan(0, count));
                    await ExchangeAsync(request, Status, token);
                    offset += (uint)count;
                }
            }, token);
            await serial.WaitAsync(token);
            try
            {
                var rename = Request(Rename).Bytes(Encoding.UTF8.GetBytes(staging)).Bytes(Encoding.UTF8.GetBytes(path));
                await ExchangeAsync(rename, Status, token);
            }
            finally { serial.Release(); }
        }
        catch when (created)
        {
            // A cancelled frame may have left this subsystem unusable. A separate
            // subsystem can still clean up our unique staging file on a live session.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await using var fresh = await channel.OpenSiblingSftpAsync(cleanup.Token);
                var remove = fresh.Request(Remove).Bytes(Encoding.UTF8.GetBytes(staging));
                await fresh.ExchangeAsync(remove, Status, cleanup.Token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException or InvalidDataException)
            {
                // A lost connection can leave a .part file. Preserve the original failure.
            }
            throw;
        }
    }

    private async Task WithHandleAsync(string path, byte operation, uint flags, Func<byte[], Task> work,
        CancellationToken token)
    {
        SshOptions.ValidateText(path, nameof(path));
        await serial.WaitAsync(token);
        try
        {
            var open = Request(operation).Bytes(Encoding.UTF8.GetBytes(path));
            if (operation == Open)
            {
                open.Uint32(flags);
                if (flags == 1) open.Uint32(0);
                else open.Uint32(4).Uint32(0x180); // SSH_FILEXFER_ATTR_PERMISSIONS, 0600
            }
            var packet = await ExchangeAsync(open, Handle, token);
            byte[] handle = packet!.Bytes();
            try { await work(handle); }
            catch
            {
                // Closing the subsystem releases every outstanding server handle, even if
                // cancellation interrupted a frame. A fresh channel starts a clean exchange.
                channel.Dispose();
                throw;
            }
            await ExchangeAsync(Request(Close).Bytes(handle), Status, token);
        }
        finally { serial.Release(); }
    }

    private Packet Request(byte type) => new(type, ++sequence);

    private async Task<Reply?> ExchangeAsync(Packet request, byte expected, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            await channel.WriteAsync(request.Frame(), deadline.Token);
            byte[] prefix = new byte[4];
            await ReceiveAsync(prefix, deadline.Token);
            uint size = BinaryPrimitives.ReadUInt32BigEndian(prefix);
            if (size is < 5 or > 1048576) throw new InvalidDataException("Invalid SFTP packet length.");
            byte[] payload = new byte[size];
            await ReceiveAsync(payload, deadline.Token);
            return Reply.Decode(payload, request.Id, expected);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            channel.Dispose();
            throw new TimeoutException("SFTP request timed out.");
        }
        catch (OperationCanceledException)
        {
            channel.Dispose();
            throw;
        }
    }

    private async Task ReceiveAsync(Memory<byte> buffer, CancellationToken token)
    {
        while (!buffer.IsEmpty)
        {
            int count = await channel.ReadAsync(buffer, token);
            if (count == 0) throw new EndOfStreamException("Unexpected end of SFTP stream.");
            buffer = buffer[count..];
        }
    }

    public ValueTask DisposeAsync()
    {
        channel.Dispose();
        return ValueTask.CompletedTask;
    }

    // SSH File Transfer Protocol v3 (draft-ietf-secsh-filexfer-02).
    private const byte Init = 1, Version = 2, Open = 3, Close = 4, Read = 5, Write = 6,
        OpenDirectory = 11, ReadDirectory = 12, Remove = 13, Rename = 18,
        Status = 101, Handle = 102, Data = 103, Names = 104;

    private sealed class Packet
    {
        private readonly MemoryStream packet = new();
        internal uint Id { get; }

        public Packet(byte type, uint id)
        {
            Id = id;
            Uint32(0);
            packet.WriteByte(type);
            Uint32(id);
        }

        public Packet Uint32(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            packet.Write(bytes);
            return this;
        }

        public Packet Uint64(ulong value) => Uint32((uint)(value >> 32)).Uint32((uint)value);

        public Packet Bytes(ReadOnlySpan<byte> value)
        {
            Uint32((uint)value.Length);
            packet.Write(value);
            return this;
        }

        public byte[] Frame()
        {
            byte[] result = packet.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length - 4);
            return result;
        }
    }

    internal sealed class Reply(byte[] payload)
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private int offset = 1;

        internal static Reply? Decode(byte[] body, uint id, byte expected)
        {
            var reply = new Reply(body);
            if (reply.Uint32() != id) throw new InvalidDataException("Unexpected SFTP version or request ID.");
            if (body[0] == Status)
            {
                uint status = reply.Uint32();
                if (status == 1 && expected is Data or Names) return null;
                if (status != 0) throw new IOException($"SFTP request failed with status {status}.");
            }
            if (body[0] != expected) throw new InvalidDataException("Unexpected SFTP response type.");
            return reply;
        }

        private ReadOnlySpan<byte> Take(uint count)
        {
            if (count > payload.Length - offset) throw new InvalidDataException("Truncated SFTP packet.");
            var bytes = payload.AsSpan(offset, (int)count);
            offset += (int)count;
            return bytes;
        }

        public uint Uint32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        public byte[] Bytes() => Take(Uint32()).ToArray();

        public SshFileEntry Entry()
        {
            string name = Utf8.GetString(Take(Uint32()));
            if (name.Length == 0 || name.Contains('/') || name.Contains('\0'))
                throw new InvalidDataException("Invalid SFTP directory entry.");
            Take(Uint32()); // Ignore the display-only long name.
            uint flags = Uint32();
            long? size = null;
            if ((flags & 1) != 0)
            {
                // SFTP sizes are unsigned. Leave the size unknown if it cannot fit the file view.
                ulong wireSize = BinaryPrimitives.ReadUInt64BigEndian(Take(8));
                if (wireSize <= long.MaxValue) size = (long)wireSize;
            }
            if ((flags & 2) != 0) Take(8);
            uint permissions = (flags & 4) != 0 ? Uint32() : 0;
            DateTimeOffset? modified = null;
            if ((flags & 8) != 0)
            {
                Take(4);
                modified = DateTimeOffset.FromUnixTimeSeconds(Uint32());
            }
            if ((flags & 0x80000000) != 0)
            {
                uint count = Uint32();
                for (uint i = 0; i < count; ++i)
                {
                    Take(Uint32());
                    Take(Uint32());
                }
            }
            return new(name, (permissions & 0xF000) == 0x4000, size, modified);
        }
    }
}
