using System.ComponentModel;
using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

public sealed partial class SshShell
{
    // One event for the session's socket. A libssh call on one channel may consume
    // packets destined for another, so every waiting reader must check its buffer.
    private SocketReadiness? input;

    private sealed class SocketReadiness : IDisposable
    {
        private const int Read = 1, Write = 2, Close = 32;
        private readonly SshShell owner;
        private readonly AutoResetEvent ready = new(false);
        private readonly RegisteredWaitHandle registration;
        private TaskCompletionSource? awaitingInput;
        private bool disposed;

        internal SocketReadiness(SshShell owner)
        {
            this.owner = owner;
            if (WSAEventSelect(ssh_get_fd(owner.session), ready.SafeWaitHandle, Read | Write | Close) != 0)
            {
                var error = new Win32Exception(System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
                ready.Dispose();
                throw new IOException("Could not watch the SSH socket.", error);
            }
            registration = ThreadPool.RegisterWaitForSingleObject(ready, static (state, _) =>
                ((SocketReadiness)state!).OnSignal(), this, Timeout.Infinite, executeOnlyOnce: false);
        }

        // Call under owner.gate immediately after a nonblocking channel read. An incoming
        // signal then either has already made data readable, or wakes this exact task.
        internal Task Next => (awaitingInput ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        private unsafe void OnSignal()
        {
            lock (owner.gate)
            {
                if (disposed) return;
                // WSANETWORKEVENTS holds one LONG mask and FD_MAX_EVENTS (10) error codes.
                // libssh reports socket errors on its next read, including an abrupt close.
                int* events = stackalloc int[11];
                WSAEnumNetworkEvents(ssh_get_fd(owner.session), ready.SafeWaitHandle, events);
                Wake();
            }
        }

        internal void Wake()
        {
            awaitingInput?.TrySetResult();
            awaitingInput = null;
        }

        public void Dispose()
        {
            disposed = true;
            registration.Unregister(null);
            WSAEventSelect(ssh_get_fd(owner.session), ready.SafeWaitHandle, 0);
            Wake();
            ready.Dispose();
        }
    }
}
