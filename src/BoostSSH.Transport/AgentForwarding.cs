using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

public sealed partial class SshShell
{
    private AgentForwarding? forwarding;

    /// <summary>Whether this platform's libssh can dispatch incoming agent channels.</summary>
    public static bool SupportsAgentForwarding => AgentSupported;

    /// <summary>Revoke forwarding for this session, even if SFTP or a tunnel keeps it alive.</summary>
    public void StopAgentForwarding()
    {
        lock (gate) forwarding?.Stop();
    }

    internal static int AgentPacketSize(int size) => size is > 0 and <= 256 * 1024
        ? size : throw new InvalidDataException("Invalid SSH agent packet size.");

    // libssh stores the callback address until ssh_free. The callback runs synchronously
    // inside a native operation under gate. It may only allocate and schedule work.
    private sealed class AgentForwarding(SshShell owner, IForwardedAgent broker)
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SessionCallbacks
        {
            // ssh_callbacks_struct, in C ABI order. Older libssh reads only the known prefix.
            internal nuint Size;
            internal nint User, Auth, Log, Connect, Global, X11, Agent, ForwardedTcp;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ChannelCallbacks
        {
            // libssh 0.12.2 ssh_channel_callbacks_struct. Stop directly on remote
            // EOF/close, even if the terminal still has buffered output to drain.
            internal nuint Size;
            internal nint User, Data, Eof, Close, Signal, ExitStatus, ExitSignal, Pty, Shell, Agent, X11,
                Resize, Exec, Env, Subsystem, Write, OpenResponse, RequestResponse;
        }

        private readonly CancellationTokenSource stopped = new();
        private readonly List<Task> channels = [];
        private readonly SessionCallbacks[] callbacks = GC.AllocateArray<SessionCallbacks>(1, pinned: true);
        private readonly ChannelCallbacks[] terminal = GC.AllocateArray<ChannelCallbacks>(1, pinned: true);
        private GCHandle self;
        private Task cancellation = Task.CompletedTask;
        internal bool Active => !stopped.IsCancellationRequested;

        // Without a callback stock libssh queues unsolicited opens indefinitely.
        // A shared pinned table denies them, including during authentication and
        // for jumps and Mosh. Only a final, authenticated terminal can replace it.
        private static readonly SessionCallbacks[] deny = DenyCallbacks();

        private static unsafe SessionCallbacks[] DenyCallbacks()
        {
            var table = GC.AllocateArray<SessionCallbacks>(1, pinned: true);
            table[0].Size = (nuint)sizeof(SessionCallbacks);
            table[0].Agent = (nint)(delegate* unmanaged<nint, nint, nint>)&Accept;
            return table;
        }

        internal static unsafe void RefuseUnsolicited(SshShell owner) =>
            owner.Check(ssh_set_callbacks(owner.session, (nint)Unsafe.AsPointer(ref deny[0])),
                "Set default SSH agent policy");

        internal unsafe void Install()
        {
            self = GCHandle.Alloc(this);
            callbacks[0].Size = (nuint)sizeof(SessionCallbacks);
            terminal[0].Size = (nuint)sizeof(ChannelCallbacks);
            terminal[0].User = callbacks[0].User = GCHandle.ToIntPtr(self);
            terminal[0].Eof = terminal[0].Close = (nint)(delegate* unmanaged<nint, nint, nint, void>)&TerminalEnd;
            callbacks[0].Agent = (nint)(delegate* unmanaged<nint, nint, nint>)&Accept;
            owner.Check(ssh_set_channel_callbacks(owner.terminal!.Handle, (nint)Unsafe.AsPointer(ref terminal[0])),
                "Register terminal close");
            owner.Check(ssh_set_callbacks(owner.session, (nint)Unsafe.AsPointer(ref callbacks[0])),
                "Register SSH agent");
        }

        [UnmanagedCallersOnly]
        private static void TerminalEnd(nint session, nint channel, nint user)
        {
            // Both pinned tables and this GCHandle remain live through ssh_free.
            ((AgentForwarding)GCHandle.FromIntPtr(user).Target!).Stop();
        }

        [UnmanagedCallersOnly]
        private static nint Accept(nint session, nint user)
        {
            if (user == 0) return 0;
            try { return ((AgentForwarding)GCHandle.FromIntPtr(user).Target!).Open(); }
            catch (Exception) { return 0; } // No managed exception may cross the native callback boundary.
        }

        private nint Open()
        {
            channels.RemoveAll(static t => t.IsCompleted);
            if (stopped.IsCancellationRequested || channels.Count >= 8) return 0;
            var channel = new Channel(owner, authorization: stopped.Token);
            channels.Add(Task.Run(() => ServeAsync(channel)));
            return channel.Handle;
        }

        internal void Pump()
        {
            // A nonblocking poll pumps packets from the common socket without consuming
            // terminal output. Only the terminal's lifetime authorizes forwarding.
            if (!stopped.IsCancellationRequested && ssh_channel_poll(owner.terminal!.Handle, 0) < 0)
                Stop();
        }

        internal void Stop()
        {
            if (!stopped.IsCancellationRequested) cancellation = stopped.CancelAsync();
        }

        internal async Task ReleaseAsync()
        {
            // Only called after ssh_free, when no further callback can occur.
            self.Free();
            await Task.WhenAll(channels.Append(cancellation)).ConfigureAwait(false);
            stopped.Dispose();
        }

        private async Task ServeAsync(Channel channel)
        {
            using (channel)
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token))
            {
                try
                {
                    byte[] header = new byte[4];
                    while (true)
                    {
                        deadline.CancelAfter(TimeSpan.FromMinutes(5));
                        await ReadExactlyAsync(channel, header, deadline.Token);
                        byte[] request = new byte[AgentPacketSize(BinaryPrimitives.ReadInt32BigEndian(header))];
                        byte[] response;
                        try
                        {
                            deadline.CancelAfter(TimeSpan.FromSeconds(30));
                            await ReadExactlyAsync(channel, request, deadline.Token);
                            stopped.Token.ThrowIfCancellationRequested();
                            deadline.CancelAfter(TimeSpan.FromMinutes(5));
                            response = request[0] switch
                            {
                                11 or 13 => await broker.ReplyAsync(request, deadline.Token).WaitAsync(deadline.Token),
                                27 => [28], // SSH_AGENT_EXTENSION_FAILURE
                                _ => [5]    // No add, remove, lock or other mutations
                            };
                        }
                        finally { CryptographicOperations.ZeroMemory(request); }
                        try
                        {
                            stopped.Token.ThrowIfCancellationRequested();
                            BinaryPrimitives.WriteInt32BigEndian(header, AgentPacketSize(response.Length));
                            await channel.WriteAsync(header, deadline.Token);
                            await channel.WriteAsync(response, deadline.Token);
                        }
                        finally { CryptographicOperations.ZeroMemory(response); }
                    }
                }
                catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException
                    or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
                {
                    // Revocation, a disconnected broker or a malformed frame closes just this channel.
                }
            }
        }

        private static async Task ReadExactlyAsync(Channel channel, Memory<byte> target, CancellationToken token)
        {
            while (!target.IsEmpty)
            {
                int count = await channel.ReadAsync(target, token);
                if (count == 0) throw new EndOfStreamException();
                target = target[count..];
            }
        }
    }
}
