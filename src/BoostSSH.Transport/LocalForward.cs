using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace BoostSSH.Transport;

/// <summary>An SSH direct-tcpip listener bound exclusively to IPv4 loopback.</summary>
public sealed class LocalForward : IAsyncDisposable
{
    private readonly SshShell owner;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop;
    private readonly Task running;
    private int stopping;

    public int Port { get; }
    public string? LastError { get; private set; }

    internal LocalForward(SshShell owner, int localPort, string host, int port, CancellationToken token, SshShell? jumpClient)
    {
        this.owner = owner;
        listener = new TcpListener(IPAddress.Loopback, localPort) { ExclusiveAddressUse = true };
        listener.Start(32);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        running = RunAsync(host, port, jumpClient);
    }

    private async IAsyncEnumerable<TcpClient> AcceptAsync(SshShell? jumpClient, [EnumeratorCancellation] CancellationToken token)
    {
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync(token);
            if (jumpClient is not null)
            {
                int source = ((IPEndPoint)client.Client.RemoteEndPoint!).Port;
                if (!jumpClient.OwnsConnection(source))
                {
                    client.Dispose();
                    continue;
                }
                listener.Stop();
                yield return client;
                yield break;
            }
            yield return client;
        }
    }

    private async Task RunAsync(string host, int port, SshShell? jumpClient)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = stop.Token };
        try
        {
            await Parallel.ForEachAsync(AcceptAsync(jumpClient, stop.Token), options, async (client, token) =>
            {
                using (client)
                {
                    try
                    {
                        var origin = (IPEndPoint)client.Client.RemoteEndPoint!;
                        using var remote = await owner.OpenForwardAsync(host, port, origin, token);
                        await BridgeAsync(client, remote, token);
                    }
                    catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or ObjectDisposedException)
                    {
                        LastError = ex.Message;
                    }
                }
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            listener.Stop();
            owner.RemoveForward(this);
        }
    }

    private static async Task BridgeAsync(TcpClient client, SshShell.Channel remote, CancellationToken token)
    {
        var local = client.GetStream();
        using var stopBridge = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = stopBridge.Token;
        async Task SendAsync()
        {
            byte[] buffer = new byte[32768];
            int length;
            while ((length = await local.ReadAsync(buffer, ct)) > 0)
                await remote.WriteAsync(buffer.AsMemory(0, length), ct);
            await remote.EndWriteAsync(ct);
        }
        async Task ReceiveAsync()
        {
            byte[] buffer = new byte[32768];
            int length;
            while ((length = await remote.ReadAsync(buffer, ct)) > 0)
                await local.WriteAsync(buffer.AsMemory(0, length), ct);
            client.Client.Shutdown(SocketShutdown.Send);
        }
        Task send = SendAsync(), receive = ReceiveAsync();
        Task first = await Task.WhenAny(send, receive);
        try
        {
            await first;
            // EOF in either direction leaves the other stream writable.
            await (first == send ? receive : send);
        }
        finally
        {
            stopBridge.Cancel();
            try { await Task.WhenAll(send, receive); }
            catch (OperationCanceledException) when (stopBridge.IsCancellationRequested) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0)
        {
            await running.ConfigureAwait(false);
            return;
        }
        await stop.CancelAsync();
        try { await running.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
