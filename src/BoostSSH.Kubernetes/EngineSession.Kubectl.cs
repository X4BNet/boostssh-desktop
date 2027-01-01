using BoostSSH.Protection;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

internal sealed partial class EngineSession
{
    private Func<FileStream>? OpenKubectl { get; init; }
    private volatile ClusterContext cliContext;
    private readonly string? cliDialAddress;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> consoleCommands = new();
    private readonly SemaphoreSlim consoleCapacity = new(2);

    private async Task<WorkspaceFrame> RunConsoleCommand(WorkspaceMessage message, CancellationToken token)
    {
        if (message.Request == Guid.Empty || message.Args == null || message.Args.Count != 2)
            throw new InvalidDataException("Choose a kubectl command and namespace.");
        string ns = KubectlConsoleCommands.Identifier(message.Args.Str("namespace"));
        string[] args = KubectlConsoleCommands.Parse(message.Args.Str("line"), ns);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        stop.CancelAfter(TimeSpan.FromSeconds(60));
        if (!await consoleCapacity.WaitAsync(0, stop.Token))
            throw new InvalidDataException("Two commands are already running. Wait or cancel a command.");
        bool added = false;
        try
        {
            if (!(added = consoleCommands.TryAdd(message.Request, stop))) throw new InvalidDataException("Duplicate request.");
            using var image = OpenKubectl?.Invoke() ?? InstalledTools.Open();
            using var run = new OperationFolder(Path.GetDirectoryName(folder.DirectoryName)!);
            await InstalledTools.VersionAsync(image, false, run, ClusterActions.Execute, stop.Token);
            if (RouteId != null && cliDialAddress == null)
                throw new InvalidDataException("Reconnect the SSH route.");
            var selected = cliContext;
            await using var route = cliDialAddress == null ? null :
                new KubectlRoute(new Uri(selected.Server), cliDialAddress, stop.Token);
            run.Write(selected, ns, route?.Url);
            var info = ClusterActions.StartInfo(VerifiedExecutable.LaunchPath(image), run, args);
            var text = await ClusterActions.Execute(info, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            foreach (var secret in secrets) text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(selected.Token))
                text = text.Replace(selected.Token, "[redacted]", StringComparison.Ordinal);
            return new("result", JsonValue.Create(text));
        }
        catch (ToolUnavailableException error) { return new("error", Error: error.Message); }
        catch (OperationCanceledException) { return new("error", Error: "The command timed out or was cancelled."); }
        catch (Exception) { return new("error", Error: "kubectl could not complete the request. Check access, connection and arguments."); }
        finally
        {
            if (added) consoleCommands.TryRemove(message.Request, out _);
            consoleCapacity.Release();
        }
    }
}

/// <summary>
/// A command-scoped connector for kubectl. The only destination is the workspace's
/// existing SSH forward. kubectl performs end-to-end TLS with the original API
/// server, keeping its URL, HTTP authority, CA and server name unchanged.
/// </summary>
internal sealed class KubectlRoute : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly IPEndPoint forward;
    private readonly CancellationTokenSource stop;
    private readonly string connectLine, authorization;
    private readonly Task[] workers;
    internal string Url { get; }

    internal KubectlRoute(Uri api, string address, CancellationToken token)
    {
        if (!IPEndPoint.TryParse(address, out var endpoint) || !IPAddress.Loopback.Equals(endpoint.Address) ||
            endpoint.Port == 0 || api.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("Invalid SSH route.");
        forward = endpoint;
        string host = api.HostNameType == UriHostNameType.IPv6 ? $"[{api.IdnHost}]" : api.IdnHost;
        connectLine = $"CONNECT {host}:{api.Port} HTTP/1.1";
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        authorization = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("broker:" + nonce));
        listener.Start(8);
        Url = $"http://broker:{nonce}@127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        workers = Enumerable.Range(0, 4).Select(_ => Accept()).ToArray();
    }

    private async Task Accept()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var incoming = await listener.AcceptTcpClientAsync(stop.Token);
                var source = incoming.GetStream();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                if (!await AcceptHeader(source, deadline.Token)) continue;
                using var outbound = new TcpClient();
                await outbound.ConnectAsync(forward, deadline.Token);
                var target = outbound.GetStream();
                await source.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), deadline.Token);
                using var pair = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var send = source.CopyToAsync(target, 16384, pair.Token);
                var receive = target.CopyToAsync(source, 16384, pair.Token);
                await Task.WhenAny(send, receive);
                await pair.CancelAsync();
                await Task.WhenAll(send, receive);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        }
    }

    private async Task<bool> AcceptHeader(NetworkStream input, CancellationToken token)
    {
        var bytes = new byte[4096];
        int length = 0;
        while (length < bytes.Length)
        {
            int n = await input.ReadAsync(bytes.AsMemory(length), token);
            if (n == 0) return false;
            length += n;
            if (!bytes.AsSpan(0, length).EndsWith("\r\n\r\n"u8)) continue;
            var lines = Encoding.ASCII.GetString(bytes, 0, length).Split("\r\n");
            return string.Equals(lines[0], connectLine, StringComparison.OrdinalIgnoreCase) &&
                lines.Any(line => line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase) &&
                    line["Proxy-Authorization:".Length..].Trim() == authorization);
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        await Task.WhenAll(workers);
        stop.Dispose();
    }
}
