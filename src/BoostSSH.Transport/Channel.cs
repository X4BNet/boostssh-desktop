using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

public sealed partial class SshShell
{
    /// <summary>All native channel references use the owning session's lock, including during disposal.</summary>
    internal sealed class Channel : IDisposable
    {
        private readonly SshShell owner;
        private readonly bool terminal;
        private readonly CancellationToken authorization;
        private readonly SemaphoreSlim writeGate = new(1, 1);
        private nint pointer;

        internal Channel(SshShell owner, bool terminal = false, CancellationToken authorization = default)
        {
            this.owner = owner;
            this.terminal = terminal;
            this.authorization = authorization;
            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(owner.session == 0, owner);
                pointer = ssh_channel_new(owner.session);
                if (pointer == 0) throw owner.Failure("Create SSH channel");
            }
        }

        internal nint Handle
        {
            get
            {
                ObjectDisposedException.ThrowIf(pointer == 0, this);
                return pointer;
            }
        }

        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            if (buffer.IsEmpty) return 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task pending;
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(owner.session == 0, owner);
                    var readiness = owner.input!;
                    int count;
                    bool progressed;
                    try { count = ReadFromChannel(buffer.Span); }
                    finally { progressed = readiness.DispatchBufferedPackets(); }
                    if (count == Eof)
                    {
                        if (terminal) owner.forwarding?.Stop();
                        return 0;
                    }
                    if (count > 0) return count;
                    // Reading stderr may have queued stdout after we checked it.
                    if (progressed) continue;
                    pending = readiness.Next;
                }
                await pending.WaitAsync(token).ConfigureAwait(false);
            }
        }

        private unsafe int ReadFromChannel(Span<byte> buffer)
        {
            fixed (byte* address = buffer)
            {
                int count = ssh_channel_read_nonblocking(Handle, address, (uint)buffer.Length, 0);
                if (count > 0) return count;
                if (count is not (Eof or Again)) owner.Check(count, "Read SSH channel");
                // PTYs may send extended data. It must never enter a binary protocol stream.
                if (!terminal) return count;
                int error = ssh_channel_read_nonblocking(Handle, address, (uint)buffer.Length, 1);
                if (error == Eof) return count == Eof ? Eof : 0;
                if (error != Again) owner.Check(error, "Read SSH stderr");
                return error;
            }
        }

        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            await writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                while (!data.IsEmpty)
                {
                    int count = await owner.RetryAsync(() => WriteToChannel(data.Span), Again, "Write SSH channel",
                        token).ConfigureAwait(false);
                    data = data[count..];
                }
            }
            finally { writeGate.Release(); }
        }

        private unsafe int WriteToChannel(ReadOnlySpan<byte> data)
        {
            // Recheck under the same gate that revokes the terminal's agent permission.
            // An earlier cancellation check can race while waiting for this channel.
            authorization.ThrowIfCancellationRequested();
            fixed (byte* address = data)
            {
                int count = ssh_channel_write(Handle, address, (uint)Math.Min(data.Length, 32768));
                return count == 0 ? Again : count;
            }
        }

        public Task EndWriteAsync(CancellationToken token) =>
            owner.RequestAsync(() => ssh_channel_send_eof(Handle), "Send SSH EOF", token);

        public Task<SshFiles> OpenSiblingSftpAsync(CancellationToken token) =>
            owner.OpenSftpAsync(token);

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (pointer == 0 || owner.session == 0) return;
                // libssh closes only open channels here. Explicitly closing a denied open
                // could send EOF to remote channel zero, which may be the interactive shell.
                ssh_channel_free(pointer);
                pointer = 0;
                owner.input!.Wake();
            }
        }
    }
}
