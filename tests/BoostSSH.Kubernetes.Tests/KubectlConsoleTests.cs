using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class KubectlConsoleTests
{
    [Theory]
    [InlineData("kubectl get pods", "get pods --namespace demo")]
    [InlineData("get pod/demo -o wide --show-labels", "get pod demo -o wide --show-labels --namespace demo")]
    [InlineData("get deployments.apps -A --selector app=web -o json", "get deployments.apps --selector=app=web -o json --all-namespaces")]
    [InlineData("logs hello --tail 42 -c box --timestamps --previous", "logs hello --tail=42 -c box --timestamps --previous --namespace demo")]
    [InlineData("describe pod hello", "describe pod hello --namespace demo")]
    [InlineData("top nodes", "top nodes --namespace demo")]
    [InlineData("top pods hello", "top pods hello --namespace demo")]
    [InlineData("events -A", "events --all-namespaces")]
    [InlineData("explain pods.spec", "explain pods.spec --namespace demo")]
    [InlineData("api-resources", "api-resources --namespace demo")]
    [InlineData("api-versions", "api-versions --namespace demo")]
    [InlineData("version", "version --namespace demo")]
    public void OnlyValidatedArgumentsReachTheClient(string command, string expected) =>
        Assert.Equal(expected + " --request-timeout=30s", string.Join(" ", KubectlConsoleCommands.Parse(command, "demo")));

    [Theory]
    [InlineData("")]
    [InlineData("kubectl")]
    [InlineData("kubectl config view --raw")]
    [InlineData("get --raw /")]
    [InlineData("get pods --server=https://other.invalid")]
    [InlineData("get pods --kubeconfig file")]
    [InlineData("get pods -o go-template-file=example")]
    [InlineData("get pods -o")]
    [InlineData("get pod/x/y")]
    [InlineData("get pod/")]
    [InlineData("get pods -l test=bad;data")]
    [InlineData("get pods -l --server=x")]
    [InlineData("top jobs")]
    [InlineData("get\npods")]
    [InlineData("logs pod --tail 0")]
    [InlineData("logs pod --tail many")]
    [InlineData("logs pod --tail 10001")]
    [InlineData("logs pod -c --kubeconfig")]
    [InlineData("describe po;service")]
    [InlineData("kubectl apply -f demo.yaml")]
    [InlineData("auth whoami")]
    [InlineData("port-forward pod")]
    [InlineData("proxy")]
    [InlineData("plugin list")]
    [InlineData("exec -it demo -- sh")]
    public void RejectUnknownVerbsFlagsAndContextOverrides(string command)
    {
        Assert.Throws<InvalidDataException>(() => KubectlConsoleCommands.Parse(command, "demo"));
        Assert.Throws<InvalidDataException>(() => KubectlConsoleCommands.Parse("get pods", "--bad"));
    }

    [Fact]
    public void ContainerTerminalArgumentsRemainSeparateFromLocalClientCommands()
    {
        static (string Pod, string Container, string Program, string Args, bool Attach) Parse(string command) =>
            KubectlConsoleCommands.Interactive(KubectlConsoleCommands.Words(command));
        Assert.Equal(("demo", "web", "/bin/sh", "-l", false), Parse("kubectl exec -it demo -c web -- /bin/sh -l"));
        Assert.Equal(("demo", "", "", "", true), Parse("attach -ti demo"));
        Assert.Equal(("demo", "", "sh", "", false), Parse("exec demo -- sh"));
        foreach (var command in new[] { "exec demo", "exec demo --", "exec --server -- sh", "logs x", "attach demo -- sh",
                     "exec demo -- -opt", "exec demo -- sh;test", "exec demo invalid", "attach x --container" })
            Assert.Throws<InvalidDataException>(() => Parse(command));
        Assert.Equal("safe[32m\r\nline", KubectlConsoleCommands.PlainOutput("safe\e[32m\nline"));
    }

    [Fact]
    public async Task UsesOnlyTheExistingForwardAndPreservesTlsAuthority()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        using var forward = new TcpListener(IPAddress.Loopback, 0);
        forward.Start();
        var context = KubeConfigTests.Profile().Selected with { TlsName = "verified.invalid" };
        var api = new Uri(context.Server);
        await using var route = new KubectlRoute(api, forward.LocalEndpoint.ToString()!, ct);
        using var document = JsonDocument.Parse(context.ForClient("demo", route.Url));
        var cluster = document.RootElement.GetProperty("clusters")[0].GetProperty("cluster");
        Assert.Equal(context.Server, cluster.GetProperty("server").GetString());
        Assert.Equal(context.TlsName, cluster.GetProperty("tls-server-name").GetString());
        var proxy = new Uri(cluster.GetProperty("proxy-url").GetString()!);
        string authorization = Convert.ToBase64String(Encoding.ASCII.GetBytes(proxy.UserInfo));
        async Task<TcpClient> Connect(string host, string auth)
        {
            var connection = new TcpClient();
            await connection.ConnectAsync(IPAddress.Loopback, proxy.Port, ct);
            await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"CONNECT {host} HTTP/1.1\r\nProxy-Authorization: Basic {auth}\r\n\r\n"), ct);
            return connection;
        }
        using (var invalid = await Connect("other.invalid:6443", authorization))
            Assert.Equal(0, await invalid.GetStream().ReadAsync(new byte[1], ct));
        using (var invalid = await Connect(api.Authority, "invalid"))
            Assert.Equal(0, await invalid.GetStream().ReadAsync(new byte[1], ct));
        Assert.False(forward.Pending());
        using var valid = await Connect(api.Authority, authorization);
        using var backend = await forward.AcceptTcpClientAsync(ct);
        using var reader = new StreamReader(valid.GetStream(), Encoding.ASCII);
        Assert.Equal("HTTP/1.1 200 Connection Established", await reader.ReadLineAsync(ct));
        Assert.Equal("", await reader.ReadLineAsync(ct));
        await valid.GetStream().WriteAsync("ping"u8.ToArray(), ct);
        var data = new byte[4];
        await backend.GetStream().ReadExactlyAsync(data, ct);
        Assert.Equal("ping", Encoding.ASCII.GetString(data));
        await backend.GetStream().WriteAsync("hello\n"u8.ToArray(), ct);
        Assert.Equal("hello", await reader.ReadLineAsync(ct));
        foreach (var invalid in new[] { "invalid", "127.0.0.1:0", "192.0.2.1:443" })
            Assert.Throws<InvalidDataException>(() => new KubectlRoute(api, invalid, ct));
    }
}
