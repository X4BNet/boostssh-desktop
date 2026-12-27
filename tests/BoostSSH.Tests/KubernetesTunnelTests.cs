using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

/// <summary>
/// Only the synthetic SSH listener is reachable. Both the second SSH transport
/// and the HTTPS API terminate inside that peer, without DNS or external sockets.
/// </summary>
public sealed class KubernetesTunnelTests
{
    private sealed record TestEndpoint(int Port, string TargetKey, string JumpKey, string Identity, string Authority);

    private sealed class Peer : IDisposable
    {
        private readonly Process process;
        internal TestEndpoint Endpoint { get; private set; } = null!;

        private Peer(bool jump, bool key)
        {
            var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "-u", "-", jump ? "jump" : "direct", key ? "key" : "password" }
            };
            process = Process.Start(info)!;
        }

        internal static async Task<Peer> Start(bool jump, bool key, CancellationToken token)
        {
            var peer = new Peer(jump, key);
            try
            {
                await peer.process.StandardInput.WriteAsync(Fixture.AsMemory(), token);
                peer.process.StandardInput.Close();
                var ready = await peer.process.StandardOutput.ReadLineAsync(token);
                if (ready == null) throw new InvalidOperationException("Check Python, Paramiko and cryptography for the SSH fixture.");
                peer.Endpoint = JsonSerializer.Deserialize<TestEndpoint>(ready)!;
                return peer;
            }
            catch { peer.Dispose(); throw; }
        }

        internal async Task Expect(string expected, CancellationToken token) =>
            Assert.Equal(expected, await process.StandardOutput.ReadLineAsync(token));

        public void Dispose()
        {
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            process.Dispose();
        }
    }

    private static string NewId() => Guid.NewGuid().ToString();

    private sealed class Session : IDisposable
    {
        private readonly ProfileFixture directory = new();
        private readonly PipePair pair = new();
        private readonly CredentialBroker broker;
        private readonly BrokerChannel channel;
        internal readonly BrokerKubernetes Client;
        internal readonly KubeEdit Edit;
        internal readonly string TargetId = NewId();
        internal bool UnexpectedPrompt;
        internal readonly List<string> HostPrompts = [];

        internal Session(TestEndpoint server, bool jump, bool key, string? changed, string? engine,
            RunQuery? direct = null)
        {
            broker = new(directory.Store)
            {
                Confirm = prompt => { HostPrompts.Add(prompt); return false; },
                OpenKubernetes = () => new KubeProfiles(directory.Folder, direct),
                // Isolate tests from a developer's PATH. This fixture exercises
                // the real libssh connection and the actual packaged Go host.
                CheckWorkspaceClient = (_, _) => Task.CompletedTask,
                WorkspaceImage = release => release.Minor == 37 && engine != null
                    ? File.OpenRead(engine) : throw new InvalidDataException("Unexpected engine start.")
            };
            broker.Attach(new(pair.A));
            channel = new(pair.B);
            channel.Listen((_, _) =>
            {
                UnexpectedPrompt = true;
                throw new InvalidOperationException("Unexpected prompt.");
            });
            Client = new(channel);
            string gatewayId = NewId(), gatewayIdentity = NewId(), targetIdentity = NewId();
            string destination = jump ? "target.unit.invalid" : "127.0.0.1";
            int destinationPort = jump ? 2222 : server.Port;
            string targetHost = App.Canonical(destination, destinationPort);
            string jumpHost = App.Canonical("127.0.0.1", server.Port);
            broker.Account.Edit(state =>
            {
                if (jump)
                {
                    state.Upsert(new SyncedIdentity(gatewayIdentity, "Gateway",
                        changed == "blank-jump" ? "" : "gateway-user", "gateway-test"));
                    state.Upsert(new SyncedConnection(gatewayId, "Gateway", "127.0.0.1", server.Port, IdentityId: gatewayIdentity));
                    state.Upsert(new SyncedHost(NewId(), jumpHost, "ssh-rsa", "fixture",
                        changed == "jump" ? server.TargetKey : server.JumpKey));
                }
                state.Upsert(new SyncedIdentity(targetIdentity, "Destination", changed == "blank-target" ? "" : "target-user",
                    key || changed == "empty-password" ? "" : "target-test",
                    PrivateKey: key ? server.Identity : ""));
                state.Upsert(new SyncedConnection(TargetId, "Target", destination, destinationPort,
                    IdentityId: targetIdentity, ViaId: jump ? gatewayId : null));
                if (changed != "unknown")
                    state.Upsert(new SyncedHost(NewId(), targetHost, "ssh-rsa", "fixture",
                        changed == "target" ? server.JumpKey : server.TargetKey));
            });
            var imported = Client.Import(Encoding.UTF8.GetBytes($$"""
                clusters:
                - name: atlas
                  cluster: {server: 'https://api.unit.invalid:6443', certificate-authority-data: {{server.Authority}}}
                users:
                - name: local
                  user: {token: synthetic-api-token}
                contexts:
                - name: fixture
                  context: {cluster: atlas, user: local, namespace: dev}
                """));
            Edit = new KubeEdit(imported.Id, "Cluster", imported.Context, "dev", Release.Auto)
            {
                SshConnectionId = TargetId, Generation = imported.Generation
            };
            Assert.Equal(TargetId, Assert.Single(Client.Save(Edit)).SshConnectionId);
            Assert.Contains(Client.Routes(), route => route.Id == TargetId);
        }

        public void Dispose()
        {
            channel.Dispose();
            broker.Dispose();
            pair.Dispose();
            directory.Dispose();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SavedRouteCarriesBothVersionAndApiTrafficThroughTheVerifiedHops(bool jump, bool key)
    {
        var host = BrokerKubernetesTests.PackagedEngine();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var peer = await Peer.Start(jump, key, token);
        using var session = new Session(peer.Endpoint, jump, key, null, host);
        await using (var cluster = new WorkspaceClient(session.Client, await session.Client.ConnectAsync(session.Edit, token)))
        {
            if (jump) await peer.Expect("gateway-user authenticated", token);
            await peer.Expect("target-user authenticated", token);
            await peer.Expect("/version", token);
            var result = await cluster.Call("list", new JsonObject
            {
                ["namespace"] = "dev", ["version"] = "v1", ["resource"] = "pods", ["summary"] = true
            }, token);
            await peer.Expect("/api/v1/namespaces/dev/pods", token);
            Assert.Equal("via-ssh", Assert.Single(result.Items())["metadata"].Str("name"));
            Assert.False(session.UnexpectedPrompt);
            Assert.Empty(session.HostPrompts);
        }
        await peer.Expect("closed", token);
    }

    // The test assembly runs serially. Only the current test process uses
    // this PATH, after starting the Python peer and before restoring it.
    private sealed class QueryTools : IDisposable
    {
        private readonly string? original = Environment.GetEnvironmentVariable("PATH");
        private readonly DirectoryInfo bin = Directory.CreateTempSubdirectory("boostssh-query-");

        internal QueryTools()
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "EngineFixture");
            if (OperatingSystem.IsLinux())
                File.CreateSymbolicLink(Path.Combine(bin.FullName, "kubectl"), fixture);
            else
            {
                File.Copy(fixture + ".exe", Path.Combine(bin.FullName, "kubectl.exe"));
                foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
                    File.Copy(fixture + suffix, Path.Combine(bin.FullName, "EngineFixture" + suffix));
            }
            Environment.SetEnvironmentVariable("PATH", bin.FullName, EnvironmentVariableTarget.Process);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("PATH", original, EnvironmentVariableTarget.Process);
            bin.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuickQueryAndConnectionInfoUseOnlyTheSavedRoute(bool pods)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var peer = await Peer.Start(pods, pods, token);
        using var session = new Session(peer.Endpoint, pods, pods, null, null);
        using var tools = new QueryTools();
        var query = new Query(pods ? Operation.Pods : Operation.ConnectionInfo, "dev");
        var result = await session.Client.RunAsync(session.Edit, query, new(_ => { }), token);
        Assert.DoesNotContain("synthetic-api-token", result);
        Assert.False(session.UnexpectedPrompt);
        Assert.Empty(session.HostPrompts);
        if (pods)
        {
            Assert.Equal("via-ssh [redacted]", result.Trim());
            await peer.Expect("gateway-user authenticated", token);
        }
        else
        {
            Assert.Contains("Transport: HTTPS over SSH", result);
            Assert.Contains("Connected (version endpoint)", result);
            Assert.Contains("Server version: v1.37.4", result);
        }
        await peer.Expect("target-user authenticated", token);
        await peer.Expect(pods ? "/api/v1/namespaces/dev/pods" : "/version", token);
        await peer.Expect("closed", token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingRouteOrChangedHostCannotFallBackToDirectQueries(bool pods)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var peer = await Peer.Start(false, false, token);
        int direct = 0;
        using var session = new Session(peer.Endpoint, false, false, "target", null, (_, _, _, _, _) =>
        {
            direct++;
            return Task.FromResult("unexpected direct query");
        });
        var query = new Query(pods ? Operation.Pods : Operation.ConnectionInfo, "dev");
        var missing = session.Edit with { SshConnectionId = NewId() };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.Client.RunAsync(missing, query, new(_ => { }), token));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.Client.RunAsync(session.Edit, query, new(_ => { }), token));
        Assert.DoesNotContain("target-test", error.Message);
        Assert.DoesNotContain("synthetic-api-token", error.Message);
        Assert.Equal(0, direct);
        Assert.Empty(session.HostPrompts);
        Assert.False(session.UnexpectedPrompt);
        await peer.Expect("closed", token);
    }

    [Theory]
    [InlineData(false, "target")]
    [InlineData(true, "target")]
    [InlineData(true, "jump")]
    public async Task ChangedKnownHostStopsBeforeSendingTheSavedLogin(bool jump, string changed)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var peer = await Peer.Start(jump, false, token);
        using var session = new Session(peer.Endpoint, jump, false, changed, null);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.Client.ConnectAsync(session.Edit, token));
        Assert.Contains("host key", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("target-test", error.Message);
        Assert.False(session.UnexpectedPrompt);
        Assert.Empty(session.HostPrompts);
        if (jump && changed == "target") await peer.Expect("gateway-user authenticated", token);
        await peer.Expect("closed", token);
    }

    [Fact]
    public async Task PasswordPromptWithoutASavedValueEndsTheTunnelWithoutSendingAnEmptyPassword()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var peer = await Peer.Start(false, false, token);
        using var session = new Session(peer.Endpoint, false, false, "empty-password", null);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.Client.ConnectAsync(session.Edit, token));
        Assert.Contains("saved login", error.Message);
        Assert.Empty(session.HostPrompts);
        Assert.False(session.UnexpectedPrompt);
        await peer.Expect("closed", token);
    }

    [Fact]
    public async Task UnknownHostAsksBrokerForExplicitTrustBeforeAuthentication()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var peer = await Peer.Start(false, false, token);
        using var session = new Session(peer.Endpoint, false, false, "unknown", null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.Client.ConnectAsync(session.Edit, token));
        var prompt = Assert.Single(session.HostPrompts);
        Assert.Contains(App.Canonical("127.0.0.1", peer.Endpoint.Port), prompt);
        Assert.DoesNotContain("target-test", prompt);
        Assert.False(session.UnexpectedPrompt);
        await peer.Expect("closed", token);
    }

    [Theory]
    [InlineData("blank-target")]
    [InlineData("blank-jump")]
    public async Task MissingSavedUsernameFailsBeforeStartingAnyHop(string missing)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var peer = await Peer.Start(true, false, token);
        using var session = new Session(peer.Endpoint, true, false, missing, null);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.Client.ConnectAsync(session.Edit, token));
        Assert.Contains("username", error.Message);
        Assert.Empty(session.HostPrompts);
        Assert.False(session.UnexpectedPrompt);
    }

    // Each endpoint exists for a single test. The fixture only accepts direct
    // TCP channels and terminates each destination itself, including nested SSH.
    private const string Fixture = """
        import base64, datetime, io, json, logging, os, socket, ssl, sys, tempfile, threading
        import paramiko
        from cryptography import x509
        from cryptography.hazmat.primitives import hashes, serialization
        from cryptography.hazmat.primitives.asymmetric import rsa
        from cryptography.x509.oid import NameOID

        logging.disable(logging.CRITICAL)
        jump = sys.argv[1] == "jump"
        keyed = sys.argv[2] == "key"
        gateway_key, target_key = (paramiko.RSAKey.generate(2048) for _ in range(2))
        output = io.StringIO()
        if keyed:
            identity = paramiko.RSAKey.generate(2048)
            identity.write_private_key(output)

        dns = "api.unit.invalid"
        tls_key = rsa.generate_private_key(65537, 2048)
        name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, dns)])
        now = datetime.datetime.now(datetime.timezone.utc)
        pem = (x509.CertificateBuilder().subject_name(name).issuer_name(name)
            .public_key(tls_key.public_key()).serial_number(x509.random_serial_number())
            .not_valid_before(now - datetime.timedelta(days=1)).not_valid_after(now + datetime.timedelta(days=1))
            .add_extension(x509.BasicConstraints(ca=True, path_length=None), critical=True)
            .add_extension(x509.SubjectAlternativeName([x509.DNSName(dns)]), critical=False)
            .sign(tls_key, hashes.SHA256())).public_bytes(serialization.Encoding.PEM)
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        with tempfile.TemporaryDirectory() as tmp:
            chain = os.path.join(tmp, "cert.pem")
            with open(chain, "wb") as file:
                file.write(tls_key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                            serialization.NoEncryption()) + pem)
            ctx.load_cert_chain(chain)

        def verify_name(connection, name, ctx):
            if name != dns:
                return ssl.ALERT_DESCRIPTION_UNRECOGNIZED_NAME
        ctx.set_servername_callback(verify_name)

        class Peer(paramiko.ServerInterface):
            def __init__(self, gateway):
                self.gateway, self.reported = gateway, False

            def get_allowed_auths(self, username):
                return "publickey" if keyed and not self.gateway else "password"

            def authorized(self, username, valid):
                if not valid:
                    print("wrong identity")
                    return paramiko.AUTH_FAILED
                if not self.reported:
                    print(username + " authenticated")
                    self.reported = True
                return paramiko.AUTH_SUCCESSFUL

            def check_auth_password(self, username, password):
                expected = ("gateway-user", "gateway-test") if self.gateway else ("target-user", "target-test")
                return self.authorized(username, (self.gateway or not keyed) and (username, password) == expected)

            def check_auth_publickey(self, username, key):
                return self.authorized(username, not self.gateway and keyed and username == "target-user" and key == identity)

            def check_channel_direct_tcpip_request(self, chanid, origin, destination):
                expected = ("target.unit.invalid", 2222) if self.gateway else (dns, 6443)
                if destination == expected:
                    return paramiko.OPEN_SUCCEEDED
                return paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

        def api(channel):
            channel.settimeout(20)
            incoming, outgoing = ssl.MemoryBIO(), ssl.MemoryBIO()
            tls = ctx.wrap_bio(incoming, outgoing, server_side=True)

            def flush():
                while outgoing.pending:
                    channel.sendall(outgoing.read())

            def drive(action):
                while True:
                    try:
                        result = action()
                        flush()
                        return result
                    except ssl.SSLWantReadError:
                        flush()
                        data = channel.recv(16384)
                        if not data:
                            raise EOFError()
                        incoming.write(data)

            try:
                drive(tls.do_handshake)
                request = b""
                while b"\r\n\r\n" not in request and len(request) < 65536:
                    request += drive(lambda: tls.read(16384))
                headers = request.lower().split(b"\r\n")
                if b"host: api.unit.invalid:6443" not in headers:
                    raise ValueError("unexpected HTTP host")
                if b"authorization: bearer synthetic-api-token" not in headers:
                    raise ValueError("missing synthetic credential")
                path = request.split(b" ")[1].split(b"?")[0].decode()
                print(path)
                if path == "/version":
                    payload = {"major":"1", "minor":"37", "gitVersion":"v1.37.4"}
                elif path == "/api/v1/namespaces/dev/pods":
                    pod = {"kind":"Pod", "apiVersion":"v1", "metadata":{
                        "uid":"fixture", "name":"via-ssh", "namespace":"dev", "resourceVersion":"9"},
                        "spec":{"containers":[{"name":"web", "image":"test"}]}}
                    payload = {"kind":"PodList", "apiVersion":"v1", "metadata":{"resourceVersion":"10"}, "items":[pod]}
                else:
                    raise ValueError("unexpected path")
                body = json.dumps(payload).encode()
                headers = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: %d\r\nConnection: close\r\n\r\n" % len(body)
                drive(lambda: tls.write(headers.encode() + body))
            finally:
                channel.close()

        def ssh(stream, gateway):
            transport = paramiko.Transport(stream)
            try:
                transport.add_server_key(gateway_key if gateway else target_key)
                transport.start_server(server=Peer(gateway))
                while transport.is_active():
                    channel = transport.accept(0.2)
                    if channel is None:
                        continue
                    if gateway:
                        ssh(channel, False)
                        return
                    threading.Thread(target=api, args=(channel,), daemon=True).start()
            finally:
                transport.close()

        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            print(json.dumps({"Port":listener.getsockname()[1], "TargetKey":target_key.get_base64(),
                "JumpKey":gateway_key.get_base64(), "Identity":output.getvalue(), "Authority":base64.b64encode(pem).decode()}))
            stream, _ = listener.accept()
        try:
            ssh(stream, jump)
        finally:
            print("closed")
        """;
}
