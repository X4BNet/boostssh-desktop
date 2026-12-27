using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

// Test only. Mimic a kubectl pod query through the command-scoped HTTP CONNECT
// proxy. All sockets go to loopback, even if the config is wrong.
internal static class RoutedPods
{
    public static async Task<int> Run(string path)
    {
        var config = JsonNode.Parse(File.ReadAllText(path))!;
        var cluster = config["clusters"]![0]!["cluster"]!;
        if (cluster["server"]?.ToString() != "https://api.unit.invalid:6443" ||
            config["contexts"]![0]!["context"]!["namespace"]?.ToString() != "dev" ||
            config["users"]![0]!["user"]!["token"]?.ToString() != "synthetic-api-token" ||
            !Uri.TryCreate(cluster["proxy-url"]?.ToString(), UriKind.Absolute, out var proxy) ||
            proxy.Scheme != "http" || proxy.Host != "127.0.0.1" ||
            !proxy.UserInfo.StartsWith("broker:", StringComparison.Ordinal)) return 1;

        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true };
        var authority = Convert.FromBase64String(cluster["certificate-authority-data"]!.ToString());
        policy.CustomTrustStore.ImportFromPem(Encoding.UTF8.GetString(authority));
        using var connection = new TcpClient();
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, SslOptions = { CertificateChainPolicy = policy },
            ConnectCallback = async (_, token) =>
            {
                await connection.ConnectAsync(IPAddress.Loopback, proxy.Port, token);
                var stream = connection.GetStream();
                var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes(proxy.UserInfo));
                await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT api.unit.invalid:6443 HTTP/1.1\r\n" +
                    $"Host: api.unit.invalid:6443\r\nProxy-Authorization: Basic {basic}\r\n\r\n"), token);
                var reply = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
                var buffer = new byte[reply.Length];
                await stream.ReadExactlyAsync(buffer, token);
                if (!reply.SequenceEqual(buffer)) throw new IOException();
                return stream;
            }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 16384 };
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-api-token");
        var result = await client.GetStringAsync("https://api.unit.invalid:6443/api/v1/namespaces/dev/pods");
        if (JsonNode.Parse(result)?["items"]?[0]?["metadata"]?["name"]?.ToString() != "via-ssh") return 1;
        Console.WriteLine("via-ssh synthetic-api-token");
        return 0;
    }
}
