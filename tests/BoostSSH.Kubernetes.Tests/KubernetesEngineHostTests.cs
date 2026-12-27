using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

/// <summary>Use the packaged host against a private HTTPS fixture, never the user's kubeconfig.</summary>
public sealed class KubernetesEngineHostTests
{
    private const string Pod = """
        {"apiVersion":"v1","kind":"Pod","metadata":{"name":"demo","namespace":"atlas","uid":"test-id","resourceVersion":"42"},
         "spec":{"containers":[{"name":"web","image":"example.invalid/web"}]}}
        """;

    [Fact]
    public async Task PackagedHostPreservesAuthorityAndStreamsFromTheSelectedPod()
    {
        var project = new DirectoryInfo(AppContext.BaseDirectory);
        while (project != null && !File.Exists(Path.Combine(project.FullName, "BoostSSH.sln"))) project = project.Parent;
        var path = Environment.GetEnvironmentVariable("BOOSTSSH_TEST_KUBE_HOST") ??
            Path.Combine(project?.FullName ?? AppContext.BaseDirectory, "artifacts/kubernetes",
                RuntimeInformation.RuntimeIdentifier, "boostssh-kube-engine-1.37" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        if (Environment.GetEnvironmentVariable("BOOSTSSH_TEST_NATIVE_WORKER") != null)
            Assert.True(File.Exists(path), "Published applications must include the pinned Kubernetes engine.");
        Assert.SkipUnless(Path.IsPathFullyQualified(path) && File.Exists(path),
            "Publish the 1.37 desktop engine or set BOOSTSSH_TEST_KUBE_HOST to its absolute path.");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(35));
        var token = stop.Token;
        using var api = new TcpListener(IPAddress.Loopback, 0);
        api.Start();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=api.example.invalid", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("api.example.invalid");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Schannel cannot serve an ephemeral RSA key. Load this fixture with
        // a temporary key container and leave the system trust store untouched.
        using var imported = OperatingSystem.IsWindows()
            ? X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet)
            : null;
        var cert = imported ?? selfSigned;
        var ca = Convert.ToBase64String(Encoding.ASCII.GetBytes(cert.ExportCertificatePem()));
        var context = new ClusterContext("example", "atlas", "https://api.example.invalid:6443", ca, "fixture-only", null, null);
        var profile = new LocalProfile(Guid.NewGuid(), "Test", new([context], context.Name), context.Name, "atlas", "1.37");
        using var folder = new TestFolder();
        using var image = File.OpenRead(path);
        using var session = await EngineSession.Start(image, folder.Root, profile, api.LocalEndpoint.ToString(), null, token);
        var connection = Guid.NewGuid();

        async Task<WorkspaceFrame> Call(string operation, JsonObject args, Guid? id = null) =>
            (await session.Exchange(new(connection, id ?? Guid.NewGuid(), operation, args), token)).Checked();

        var info = await Call("info", new());
        Assert.Equal("v0.37.4", info.Result.Str("k8s.io/client-go"));
        var listing = Serve(api, cert, "/api/v1/namespaces/atlas/pods", "application/json",
            """{"apiVersion":"v1","kind":"PodList","items":[""" + Pod + "]}", token);
        var pending = Call("list", new() { ["namespace"] = "atlas", ["resource"] = "pods", ["summary"] = true });
        if (await Task.WhenAny(pending, listing) == listing) await listing;
        var pods = await pending;
        await listing;
        Assert.Equal("demo", Assert.Single(pods.Result.Items())["metadata"].Str("name"));

        async Task SendLogs()
        {
            await Serve(api, cert, "/api/v1/namespaces/atlas/pods/demo", "application/json", Pod, token);
            await Serve(api, cert, "/api/v1/namespaces/atlas/pods/demo/log", "text/plain", "ready\n", token);
        }
        var logs = SendLogs();
        var stream = Guid.NewGuid();
        var args = new JsonObject { ["namespace"] = "atlas", ["pod"] = "demo", ["uid"] = "test-id", ["container"] = "web" };
        Assert.Equal("open", (await Call("logs", args, stream)).Event);
        using var output = new MemoryStream();
        while (true)
        {
            var next = await Call("next", new(), stream);
            if (next.Complete) break;
            Assert.Equal("data", next.Event);
            output.Write(next.Data!);
        }
        await logs;
        Assert.Equal("ready\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    private static async Task Serve(TcpListener server, X509Certificate2 certificate, string path, string type,
        string payload, CancellationToken token)
    {
        using var socket = await server.AcceptTcpClientAsync(token);
        await using var tls = new SslStream(socket.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
        using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
        string? line = await reader.ReadLineAsync(token);
        Assert.Equal(path, line?.Split(' ')[1].Split('?')[0]);
        var headers = new List<string>();
        while (await reader.ReadLineAsync(token) is { Length: > 0 } header) headers.Add(header);
        Assert.Contains("Host: api.example.invalid:6443", headers);
        Assert.Contains("Authorization: Bearer fixture-only", headers);
        string response = $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {Encoding.UTF8.GetByteCount(payload)}\r\nConnection: close\r\n\r\n{payload}";
        await tls.WriteAsync(Encoding.UTF8.GetBytes(response), token);
    }
}
