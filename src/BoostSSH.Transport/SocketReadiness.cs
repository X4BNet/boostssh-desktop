using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

public sealed partial class SshShell
{
    // A libssh call on one channel may consume packets destined for another.
    // One socket watch per session wakes all readers to check their buffers.
    private SocketReadiness? input;

    private abstract class SocketReadiness(SshShell owner) : IDisposable
    {
        protected readonly SshShell Owner = owner;
        private TaskCompletionSource? awaitingInput;

        internal static SocketReadiness Create(SshShell owner) =>
            OperatingSystem.IsLinux() ? new LinuxReadiness(owner) : new WindowsReadiness(owner);

        internal static unsafe bool OwnsPort(nint session, int port)
        {
            // An internal jump always connects to the IPv4 loopback listener.
            int length = 16;
            byte* endpoint = stackalloc byte[length];
            int rc = OperatingSystem.IsLinux()
                ? LinuxReadiness.getsockname(LinuxSocket(session), endpoint, ref length)
                : WindowsReadiness.getsockname(WindowsSocket(session), endpoint, ref length);
            return rc == 0 && length == 16 && port == ((endpoint[2] << 8) | endpoint[3]);
        }

        // Called under Owner.gate after a nonblocking read. Arming may signal
        // synchronously, so capture the task before asking the adapter to watch.
        internal Task Next
        {
            get
            {
                var task = (awaitingInput ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                Arm();
                return task;
            }
        }

        protected virtual void Arm() { }

        internal void Wake()
        {
            awaitingInput?.TrySetResult();
            awaitingInput = null;
        }

        public abstract void Dispose();
    }

    private sealed partial class WindowsReadiness : SocketReadiness
    {
        private const int Read = 1, Write = 2, Close = 32;
        private readonly AutoResetEvent ready = new(false);
        private readonly RegisteredWaitHandle registration;
        private bool disposed;

        internal WindowsReadiness(SshShell owner) : base(owner)
        {
            if (WSAEventSelect(WindowsSocket(owner.session), ready.SafeWaitHandle, Read | Write | Close) != 0)
            {
                var error = new Win32Exception(Marshal.GetLastPInvokeError());
                ready.Dispose();
                throw new IOException("Could not watch the SSH socket.", error);
            }
            registration = ThreadPool.RegisterWaitForSingleObject(ready, static (state, _) =>
                ((WindowsReadiness)state!).OnSignal(), this, Timeout.Infinite, executeOnlyOnce: false);
        }

        private unsafe void OnSignal()
        {
            lock (Owner.gate)
            {
                if (disposed) return;
                // WSANETWORKEVENTS holds one LONG mask and FD_MAX_EVENTS (10) error codes.
                // libssh reports socket errors on its next read, including an abrupt close.
                int* events = stackalloc int[11];
                WSAEnumNetworkEvents(WindowsSocket(Owner.session), ready.SafeWaitHandle, events);
                Wake();
            }
        }

        public override void Dispose()
        {
            disposed = true;
            registration.Unregister(null);
            WSAEventSelect(WindowsSocket(Owner.session), ready.SafeWaitHandle, 0);
            Wake();
            ready.Dispose();
        }

        [LibraryImport("ws2_32.dll")]
        internal static unsafe partial int getsockname(nint socket, byte* address, ref int length);
        [LibraryImport("ws2_32.dll", SetLastError = true)]
        private static partial int WSAEventSelect(nint socket, SafeWaitHandle handle, int mask);
        [LibraryImport("ws2_32.dll")]
        private static unsafe partial int WSAEnumNetworkEvents(nint socket, SafeWaitHandle handle, int* events);
    }

    private sealed partial class LinuxReadiness(SshShell owner) : SocketReadiness(owner)
    {
        // libssh retains ownership and is the only consumer. A single MSG_PEEK
        // uses .NET's epoll dispatcher, without polling or a thread per session.
        private readonly Socket socket = new(new SafeSocketHandle(LinuxSocket(owner.session), ownsHandle: false));
        private readonly byte[] probe = new byte[1];
        private bool watching;

        protected override void Arm()
        {
            if (!watching) _ = WatchAsync();
        }

        private async Task WatchAsync()
        {
            watching = true;
            try { await socket.ReceiveAsync(probe.AsMemory(), SocketFlags.Peek).ConfigureAwait(false); }
            catch (SocketException) { /* libssh reports connection failure on its next read. */ }
            catch (ObjectDisposedException) { return; }
            lock (Owner.gate)
            {
                watching = false;
                Wake();
            }
        }

        public override void Dispose()
        {
            socket.Dispose();
            Wake();
        }

        [LibraryImport("libc")]
        internal static unsafe partial int getsockname(int socket, byte* address, ref int length);
    }
}
