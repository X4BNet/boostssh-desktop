namespace BoostSSH;

internal sealed partial class CredentialBroker
{
    internal Task PrepareForward(Guid id, CancellationToken token) =>
        connections.TryGetValue(id, out var session) ? session.PrepareForward(token)
            : Task.FromException(new InvalidOperationException("Connection authorization expired."));

    // A terminal owns exactly one frozen selection. A native connection is
    // never shared with another terminal, even when both use the same socket.
    private sealed class SessionForward(CredentialBroker broker, ForwardChoice choice,
        AgentCodec? hosted, Func<bool> current) : IDisposable
    {
        private readonly CancellationTokenSource lifetime = new();
        private NativeAgent? agent;

        internal async Task Prepare(CancellationToken token)
        {
            if (!current()) throw new InvalidOperationException("Forwarding permission changed. Reconnect.");
            if (hosted != null) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
            var active = await broker.OpenNative(choice, timeout.Token);
            if (Interlocked.CompareExchange(ref agent, active, null) != null)
            {
                active.Dispose();
                throw new InvalidOperationException("This connection already has an agent.");
            }
            if (lifetime.IsCancellationRequested || !current())
            {
                Dispose();
                throw new InvalidOperationException("Forwarding permission changed. Reconnect.");
            }
        }

        internal async Task<byte[]> Reply(byte[] packet)
        {
            if (lifetime.IsCancellationRequested || !current()) return [5];
            byte[] response = hosted != null ? hosted.Reply(packet)
                : agent is { } native ? await native.Reply(packet, lifetime.Token) : [5];
            return !lifetime.IsCancellationRequested && current() ? response : [5];
        }

        public void Dispose()
        {
            lifetime.Cancel();
            Interlocked.Exchange(ref agent, null)?.Dispose();
        }
    }
}
