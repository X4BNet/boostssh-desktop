using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BoostSSH.Kubernetes;

namespace BoostSSH.Tests;

/// <summary>
/// Real private pipe, credential broker and packaged Android-derived Go engine.
/// The only remote peer is a loopback HTTPS server with synthetic pod data.
/// </summary>
public sealed class KubernetesRecoveryTests
{
    private const string Pin = "123456";
    private const string Pod = """
        {"apiVersion":"v1","kind":"Pod","metadata":{"name":"demo","namespace":"atlas","uid":"test-id","resourceVersion":"42"},
         "spec":{"containers":[{"name":"web","image":"example.invalid/web"}]},"status":{"phase":"Running"}}
        """;

    private static JsonObject Target() => new()
    {
        ["namespace"] = "atlas", ["pod"] = "demo", ["uid"] = "test-id", ["container"] = "web"
    };

    private sealed class Desktop : IDisposable
    {
        private readonly PipePair pair = new();
        private readonly BrokerChannel server;
        private readonly BrokerChannel window;
        internal readonly BrokerKubernetes Client;
        internal Desktop(CredentialBroker broker)
        {
            server = new(pair.A);
            broker.Attach(server);
            window = new(pair.B);
            window.Listen((_, _) => throw new InvalidOperationException("Unexpected prompt."));
            Client = new(window);
        }

        internal void Unlock() => Assert.True(window.Call<bool>("unlock", Pin));
        internal void Lock() => Assert.True(window.Call<bool>("lock"));
        internal LiveWorkspace[] Resume() => window.Call<LiveWorkspace[]>("kube.resume");

        internal async Task Crash(CancellationToken token)
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = server.Closed.Register(() => disconnected.TrySetResult());
            window.Dispose();
            await disconnected.Task.WaitAsync(token);
        }

        public void Dispose()
        {
            window.Dispose();
            server.Dispose();
            pair.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateBrokerRestoresOnlyLiveStreamsAfterUnlockAndRevokesOnLockOrRemoval(bool remove)
    {
        var host = BrokerKubernetesTests.PackagedEngine();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        await using var api = new Api(token);
        using var directory = new ProfileFixture();
        directory.Store.Set("pin", LockCode.Create(Pin));
        using var broker = new CredentialBroker(directory.Store)
        {
            OpenKubernetes = () => new KubeProfiles(directory.Folder),
            CheckWorkspaceClient = (_, _) => Task.CompletedTask,
            WorkspaceImage = release => release.Minor == 37 ? File.OpenRead(host) : throw new InvalidDataException()
        };
        using var desktop = new Desktop(broker);
        desktop.Unlock();
        var imported = desktop.Client.Import(Encoding.UTF8.GetBytes($$"""
            clusters:
            - name: fixture
              cluster: {server: '{{api.Server}}', certificate-authority-data: {{api.Authority}}}
            contexts:
            - name: offline
              context: {cluster: fixture, user: tester, namespace: atlas}
            users:
            - name: tester
              user: {token: synthetic-private}
            """));
        var profile = new KubeEdit(imported.Id, "Demo", imported.Context, "atlas", "1.37");
        desktop.Client.Save(profile);
        var session = await desktop.Client.ConnectAsync(profile, token);
        var idle = await desktop.Client.ConnectAsync(profile, token);
        var shellId = Guid.NewGuid();
        var forwardId = Guid.NewGuid();
        var logsId = Guid.NewGuid();
        var cancelled = Guid.NewGuid();
        var completed = Guid.NewGuid();

        async Task<WorkspaceFrame> Send(Guid id, string action, JsonObject args) =>
            (await desktop.Client.ExchangeAsync(new(session, id, action, args), token)).Checked();
        // A remote completion can arrive before the UI consumes the last
        // queued frame. The stream must not be advertised as a live shell.
        var attachArgs = Target();
        attachArgs["attach"] = true;
        Assert.Equal("open", (await Send(completed, "exec", attachArgs)).Event);
        await api.AttachEnded.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var shellArgs = Target();
        shellArgs["tty"] = true;
        shellArgs["command"] = new JsonArray("sh");
        Assert.Equal("open", (await Send(shellId, "exec", shellArgs)).Event);
        Assert.Equal("welcome", Encoding.UTF8.GetString((await Send(shellId, "next", new())).Data!));
        var forwardArgs = Target();
        forwardArgs["localPort"] = 0;
        forwardArgs["remotePort"] = 8080;
        var opened = await Send(forwardId, "forward", forwardArgs);
        Assert.Equal("open", opened.Event);
        Assert.InRange(opened.Port, 1, 65535);

        var logs = Target();
        logs["follow"] = true;
        Assert.Equal("open", (await Send(logsId, "logs", logs)).Event);
        Assert.Equal("data", (await Send(logsId, "next", new())).Event);
        Assert.Equal("open", (await Send(cancelled, "exec", shellArgs)).Event);
        Assert.Equal("ok", (await Send(cancelled, "cancel", new())).Event);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(cancelled, "next", new()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(Guid.NewGuid(), "next", new()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(Guid.NewGuid(), "not-an-action", new()));
        Assert.Empty(desktop.Resume());

        await desktop.Crash(token);
        using var replacement = new Desktop(broker);
        Assert.Throws<InvalidOperationException>(() => replacement.Resume());
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.Client.ExchangeAsync(
            new(session, shellId, "write", new(), Data: [1]), token));
        replacement.Unlock();
        var restored = Assert.Single(replacement.Resume());
        Assert.Empty(replacement.Resume());
        Assert.Equal(session, restored.Session);
        Assert.Equal(imported.Id, restored.Profile.Id);
        Assert.Equal(api.Server, restored.Server);
        Assert.DoesNotContain("synthetic-private", JsonSerializer.Serialize(restored));
        Assert.Equal(2, restored.Streams.Length);
        var shell = Assert.Single(restored.Streams, s => s.Kind == "exec");
        var forward = Assert.Single(restored.Streams, s => s.Kind == "forward");
        Assert.Equal(shellId, shell.Id);
        Assert.Equal("atlas", shell.Namespace);
        Assert.Equal("demo", shell.Name);
        Assert.Equal("web", shell.Container);
        Assert.Equal("test-id", shell.Uid);
        Assert.False(shell.Attach);
        Assert.Equal(forwardId, forward.Id);
        Assert.Equal(opened.Port, forward.Port);
        Assert.Equal("demo", forward.Name);
        await using var client = new WorkspaceClient(replacement.Client, restored.Session);
        await using var exec = client.Resume(shell.Id);
        await using var port = client.Resume(forward.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.Client.ExchangeAsync(
            new(idle, Guid.NewGuid(), "info", new()), token));
        foreach (var dropped in new[] { logsId, completed, cancelled })
            await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.Client.ExchangeAsync(
                new(session, dropped, "next", new()), token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => port.Write([1], token));

        await exec.Resize(99, 28, token);
        await exec.Write("resumed"u8.ToArray(), token);
        Assert.Equal("resumed", Encoding.UTF8.GetString((await exec.Next(token)).Data!));
        using var tcp = new TcpClient();
        api.ExpectConnection = true;
        await tcp.ConnectAsync(IPAddress.Loopback, forward.Port, token);
        await api.ForwardData.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

        if (remove) Assert.Empty(replacement.Client.Remove(imported.Id));
        else
        {
            replacement.Lock();
            Assert.Throws<InvalidOperationException>(() => replacement.Resume());
            replacement.Unlock();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => exec.Write([1], token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => port.Next(token));
        Assert.Empty(replacement.Resume());
        await api.ForwardClosed.Task.WaitAsync(token);
        using var probe = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => probe.ConnectAsync(IPAddress.Loopback, forward.Port, token).AsTask());
    }

    // Minimal wire fixture. The remotecommand WebSocket echoes channel 0 to
    // stdout. For port-forward, observe the SPDY stream creation on a real
    // client connection, without opening any remote port.
    private sealed class Api : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 cert;
        private readonly CancellationTokenSource stop;
        private readonly Task serving;
        internal string Server => $"https://{listener.LocalEndpoint}";
        internal string Authority => Convert.ToBase64String(Encoding.ASCII.GetBytes(cert.ExportCertificatePem()));
        internal readonly TaskCompletionSource ForwardData = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ForwardClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource AttachEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile bool ExpectConnection;

        internal Api(CancellationToken token)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            cert = X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pkcs12), null,
                OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
            listener.Start();
            stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            serving = Serve(stop.Token);
        }

        private async Task Serve(CancellationToken token)
        {
            var peers = new List<Task>();
            try
            {
                while (!token.IsCancellationRequested)
                    peers.Add(Handle(await listener.AcceptTcpClientAsync(token), token));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            await Task.WhenAll(peers);
        }

        private async Task Handle(TcpClient connection, CancellationToken token)
        {
            using var peer = connection;
            await using var tls = new SslStream(peer.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, token);
                using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(token);
                if (request == null) return;
                var path = request.Split(' ')[1].Split('?')[0];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                {
                    var pair = line.Split(':', 2);
                    headers[pair[0]] = pair[1].Trim();
                }
                Assert.Equal("Bearer synthetic-private", headers["Authorization"]);
                const string pod = "/api/v1/namespaces/atlas/pods/demo";
                Assert.StartsWith(pod, path);
                if (path == pod)
                {
                    await tls.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Pod.Length}\r\nConnection: close\r\n\r\n{Pod}"), token);
                    return;
                }
                if (path == pod + "/log")
                {
                    await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nhi\n\r\n"u8.ToArray(), token);
                    await tls.ReadExactlyAsync(new byte[1], token);
                    return;
                }

                bool forward = path == pod + "/portforward";
                bool attach = path == pod + "/attach";
                if (!forward && !attach) Assert.Equal(pod + "/exec", path);
                string protocol = headers["Sec-WebSocket-Protocol"].Split(',')[0].Trim();
                Assert.Contains(forward ? "portforward" : "channel", protocol);
                // RFC 6455 handshake for the synthetic server.
                var key = headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key)));
                string handshake = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: {protocol}\r\n\r\n";
                await tls.WriteAsync(Encoding.ASCII.GetBytes(handshake), token);
                using var socket = WebSocket.CreateFromStream(tls, true, null, Timeout.InfiniteTimeSpan);
                try
                {
                    if (attach)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", token);
                        AttachEnded.TrySetResult();
                        return;
                    }
                    if (!forward)
                        await socket.SendAsync("\u0001welcome"u8.ToArray(), WebSocketMessageType.Binary, true, token);
                    var data = new byte[4096];
                    while (true)
                    {
                        var message = await socket.ReceiveAsync(data.AsMemory(), token);
                        if (message.MessageType == WebSocketMessageType.Close) return;
                        if (message.Count == 0) continue;
                        if (forward)
                        {
                            if (ExpectConnection) ForwardData.TrySetResult();
                        }
                        else if (data[0] == 0)
                        {
                            data[0] = 1;
                            await socket.SendAsync(data.AsMemory(0, message.Count), WebSocketMessageType.Binary, true, token);
                        }
                    }
                }
                finally { if (forward) ForwardClosed.TrySetResult(); }
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException)
            {
                // The broker kills the engine, which closes outstanding sockets.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try { await serving; }
            finally
            {
                listener.Dispose();
                cert.Dispose();
                stop.Dispose();
            }
        }
    }
}
