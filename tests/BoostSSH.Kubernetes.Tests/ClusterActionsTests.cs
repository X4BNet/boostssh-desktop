using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

internal sealed class SimulatedHttp(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        => Task.FromResult(answer(request));
}

public sealed class ClusterActionsTests
{
    private const string VersionResponse = """{"clientVersion":{"gitVersion":"v1.36.11"}}""";

    [Fact]
    public async Task ConnectionInformationReportsSelectedClientsAndUnavailableFieldsWithoutServerErrors()
    {
        var context = KubeConfigTests.Profile().Selected;
        var ct = TestContext.Current.CancellationToken;
        var auto = await VersionProbe.InformationCore(context, Release.Auto, ct,
            (selected, token) =>
            {
                Assert.Same(context, selected);
                Assert.Equal(ct, token);
                return Task.FromResult(new VersionProbe.ServerDetails(Release.Pin("1.37"), "v1.37.4+k3s1"));
            }, "v1.36.11", "v4.2.0");
        Assert.Contains("Server version: v1.37.4+k3s1", auto);
        Assert.Contains("kubectl on PATH: v1.36.11", auto);
        Assert.Contains("Helm on PATH: v4.2.0", auto);
        Assert.Contains("API compatibility: 1.37", auto);
        Assert.Contains("Connected (version endpoint)", auto);
        Assert.DoesNotContain("latency: Unavailable", auto);
        var pinned = await VersionProbe.InformationCore(context, "1.35", ct,
            (_, _) => Task.FromResult(new VersionProbe.ServerDetails(Release.Pin("1.37"), "v1.37.4")), "v1.36.11", "Unavailable");
        Assert.Contains("API compatibility: 1.35", pinned);
        Assert.Contains("kubectl on PATH: v1.36.11", pinned);
        var failed = await VersionProbe.InformationCore(context, "1.35", ct,
            (_, _) => throw new IOException("SECRET server response"), "v1.36.11", "Unavailable");
        Assert.Contains("Server version: Unavailable", failed);
        Assert.Contains("API compatibility: 1.35", failed);
        Assert.DoesNotContain("SECRET", failed);
        var unresolved = await VersionProbe.InformationCore(context, Release.Auto, ct,
            (_, _) => throw new HttpRequestException("synthetic-token"), "v1.36.11", "Unavailable");
        Assert.Contains("API compatibility: Auto (not resolved)", unresolved);
        Assert.Contains("Helm on PATH: Unavailable", unresolved);
        Assert.Contains("Version request latency: Unavailable", unresolved);
        Assert.DoesNotContain("synthetic-token", unresolved);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VersionProbe.InformationCore(context, Release.Auto, ct,
            (_, _) => throw new OperationCanceledException(), "v1.36.11", "Unavailable"));
    }

    [Theory]
    [InlineData("v1.37.4+k3s1", "v1.37.4+k3s1")]
    [InlineData("", "1.37")]
    [InlineData("private-token\nforged", "1.37")]
    public async Task InformationKeepsExactSafeServerVersionsAndRejectsFreeFormServerText(string version, string expected)
    {
        using var client = new HttpClient(new SimulatedHttp(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { major = "1", minor = "37", gitVersion = version }))
        }));
        var result = await VersionProbe.RequestDetailsAsync(client, KubeConfigTests.Profile().Selected,
            TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Version);
        Assert.Equal("1.37.4", result.Release.Kubectl);
    }

    [Fact]
    public async Task ConnectionInfoChecksNamespaceAndCancellationBeforeProbing()
    {
        using var folder = new TestFolder();
        var profile = KubeConfigTests.Profile();
        var progress = new QueryProgress(_ => throw new InvalidOperationException());
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterActions.RunAsync(folder.Root, profile,
            new Query(Operation.ConnectionInfo, "bad namespace"), progress, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClusterActions.RunAsync(folder.Root, profile,
            new Query(Operation.ConnectionInfo, profile.Namespace), progress, cancelled));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Root));
    }

    [Fact]
    public void OperationsAreFixedArgumentListsWithNamesValidatedBeforeNetwork()
    {
        foreach (var operation in Enum.GetValues<Operation>())
        {
            var query = new Query(operation, "test-space", "app-123", "main");
            var args = query.Arguments();
            Assert.Equal(new[] { "--namespace", "test-space" }, args[^2..]);
            Assert.DoesNotContain("exec", args);
            Assert.Equal(operation is Operation.HelmHistory or Operation.HelmReleases, query.IsHelm);
        }
        var logs = new Query(Operation.Logs, "dev", "instance-1");
        Assert.DoesNotContain("-c", logs.Arguments());
        Assert.DoesNotContain("--previous", logs.Arguments());
        var previous = logs with { Operation = Operation.PreviousLogs, Container = "container" };
        Assert.Contains("--previous", previous.Arguments());
        Assert.Contains("container", previous.Arguments());
        foreach (var invalid in new[] { "", "--selector", "a b", "pod/other", "name&command", new string('a', 254) })
            Assert.Throws<InvalidDataException>(() => (logs with { Name = invalid }).Arguments());
        Assert.Throws<ArgumentOutOfRangeException>(() => (logs with { Operation = (Operation)100 }).Arguments());
    }

    [Theory]
    [InlineData("37+", "1.37", true)]
    [InlineData("36", "1.36", false)]
    [InlineData("41-guest", "1.38", false)]
    public async Task AutoProbesVersionOnceForSelectedContext(string minor, string expected, bool auth)
    {
        var context = KubeConfigTests.Profile().Config.Contexts[auth ? 0 : 1];
        using var client = new HttpClient(new SimulatedHttp(request =>
        {
            Assert.Equal(context.Server + "/version", request.RequestUri!.AbsoluteUri);
            Assert.Equal(auth ? "Bearer synthetic-token" : null, request.Headers.Authorization?.ToString());
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { major = "1", minor }))
            };
        }));
        var result = await VersionProbe.RequestAsync(client, context, TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Label);
    }

    [Fact]
    public async Task CertificateAndTrustSetupCanBeCancelledBeforeAnyRequest()
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=fixture.invalid", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        var context = KubeConfigTests.Profile().Selected;
        Assert.Null(VersionProbe.ClientCertificate(context));
        var certificate = context with
        {
            Token = null, Certificate = Encode(cert.ExportCertificatePem()),
            Key = Encode(key.ExportPkcs8PrivateKeyPem()), Authority = Encode(cert.ExportCertificatePem())
        };
        using var decoded = VersionProbe.ClientCertificate(certificate);
        Assert.True(decoded!.HasPrivateKey);
        Assert.Equal(cert.Thumbprint, decoded.Thumbprint);
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VersionProbe.ResolveAsync(certificate, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            VersionProbe.ResolveAsync(context with { Authority = null }, cancelled));
    }

    [Theory]
    [InlineData("Auto", (int)Operation.Pods)]
    [InlineData("1.35", (int)Operation.HelmReleases)]
    public async Task RunStagesSelectedContextTemporarilyAndNeverPlacesCredentialsOnCommandLine(
        string pin, int operation)
    {
        using var folder = new TestFolder();
        var store = new LocalProfiles(folder.Root);
        var profile = KubeConfigTests.Profile() with { Pin = pin };
        var query = new Query((Operation)operation, profile.Namespace);
        var lookups = new List<bool>();
        string? path = null;

        var result = await ClusterActions.RunCore(store.Folder, profile, query, new Progress<string>(),
            TestContext.Current.CancellationToken, helm =>
            {
                lookups.Add(helm);
                return File.Open(Path.Combine(store.Folder, helm ? "helm" : "kubectl"), FileMode.CreateNew);
            },
            (start, _) =>
            {
                Assert.False(start.UseShellExecute);
                Assert.True(start.CreateNoWindow);
                Assert.DoesNotContain("KUBECONFIG", start.Environment.Keys);
                Assert.DoesNotContain("synthetic-token", string.Join(" ", start.ArgumentList));
                if (start.ArgumentList[0] == "version")
                {
                    Assert.DoesNotContain("--kubeconfig", start.ArgumentList);
                    Assert.False(File.Exists(Path.Combine(start.WorkingDirectory, "config")));
                    return Task.FromResult(start.ArgumentList.Contains("--client") ? VersionResponse : "v3.20.1");
                }
                Assert.Contains("--kubeconfig", start.ArgumentList);
                path = start.ArgumentList[^1];
                var exported = KubeConfig.Parse(File.ReadAllText(path));
                Assert.Equal("synthetic-token", Assert.Single(exported.Contexts).Token);
                Assert.StartsWith(start.WorkingDirectory, start.Environment["HELM_PLUGINS"]);
                return Task.FromResult("done");
            });
        Assert.Equal("done", result);
        Assert.Equal(query.IsHelm ? new[] { false, true } : new[] { false }, lookups);
        Assert.NotNull(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task SshQuickQueryOnlyUsesTheChosenTunnelAndKeepsTheApiAuthority()
    {
        using var folder = new TestFolder();
        var token = TestContext.Current.CancellationToken;
        var profile = KubeConfigTests.Profile() with { SshConnectionId = "via-bastion" };
        var query = new Query(Operation.Pods, profile.Namespace);
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterActions.RunAsync(folder.Root, profile,
            query, new(_ => { }), token));
        Task<string> Run(LocalProfile item, int port) => ClusterActions.RunCore(folder.Root, item, query,
            new Progress<string>(), token, _ => File.Open(Path.Combine(folder.Root, "client"), FileMode.OpenOrCreate),
            (start, _) =>
            {
                if (start.ArgumentList[0] == "version") return Task.FromResult(VersionResponse);
                using var config = System.Text.Json.JsonDocument.Parse(File.ReadAllText(start.ArgumentList[^1]));
                var cluster = config.RootElement.GetProperty("clusters")[0].GetProperty("cluster");
                Assert.Equal(profile.Selected.Server, cluster.GetProperty("server").GetString());
                var proxy = new Uri(cluster.GetProperty("proxy-url").GetString()!);
                Assert.True(proxy.IsLoopback);
                Assert.NotEmpty(proxy.UserInfo);
                Assert.DoesNotContain(proxy.UserInfo, string.Join(' ', start.ArgumentList));
                return Task.FromResult("routed");
            }, port);
        Assert.Equal("routed", await Run(profile, 12345));
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(profile with { SshConnectionId = null }, 12345));
        Assert.Empty(Directory.GetDirectories(folder.Root));
    }

    [Fact]
    public async Task FailureAlwaysRemovesStagedCredentials()
    {
        using var folder = new TestFolder();
        var profile = KubeConfigTests.Profile() with { Pin = "1.38" };
        var query = new Query(Operation.Events, "dev");
        await Assert.ThrowsAsync<IOException>(() => ClusterActions.RunCore(
            folder.Root, profile, query, new Progress<string>(), TestContext.Current.CancellationToken,
            _ => File.Open(Path.Combine(folder.Root, "dummy"), FileMode.CreateNew),
            (info, _) => info.ArgumentList.Contains("--client") ? Task.FromResult(VersionResponse) : throw new IOException()));
        Assert.Empty(Directory.GetDirectories(folder.Root));
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterActions.RunAsync(folder.Root,
            profile, new Query(Operation.Logs, "dev"), new QueryProgress(_ => { }),
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeviceRestrictionsProduceSafeActionableErrorsAndCleanUp(bool policy)
    {
        using var folder = new TestFolder();
        var profile = KubeConfigTests.Profile() with { Pin = "1.38" };
        Exception failure = policy ? new System.ComponentModel.Win32Exception(1260, "synthetic-token")
            : new UnauthorizedAccessException("synthetic-token");
        var error = await Assert.ThrowsAsync<ToolUnavailableException>(() => ClusterActions.RunCore(
            folder.Root, profile, new Query(Operation.Pods, "dev"), new Progress<string>(), TestContext.Current.CancellationToken,
            _ => File.Open(Path.Combine(folder.Root, "dummy"), FileMode.CreateNew),
            (_, _) => throw failure));
        Assert.DoesNotContain("synthetic-token", error.Message);
        Assert.Contains("permissions", error.Message);
        Assert.Empty(Directory.GetDirectories(folder.Root));
    }

    [Fact]
    public void CleanupPreservesLiveOperationsAndUnrelatedFolders()
    {
        using var folder = new TestFolder();
        using var live = new OperationFolder(folder.Root);
        live.Write(KubeConfigTests.Profile().Selected, "dev");
        string unrelated = Directory.CreateDirectory(Path.Combine(folder.Root, "run-not-ours")).FullName;
        string abandoned = Directory.CreateDirectory(Path.Combine(folder.Root, "run-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(abandoned, "lease"), "");
        OperationFolder.CleanInterrupted(folder.Root);
        Assert.True(File.Exists(live.Config));
        Assert.True(Directory.Exists(unrelated));
        Assert.False(Directory.Exists(abandoned));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"minor":"37"}""")]
    [InlineData("{}")]
    [InlineData("not JSON")]
    [InlineData("""{"major":"1","minor":null}""")]
    [InlineData("""{"major":"1","minor":"99999999999999"}""")]
    [InlineData("""{"major":"1","minor":"unknown"}""")]
    [InlineData("""{"major":1,"minor":"35"}""")]
    public async Task InvalidVersionProducesSafeDiagnostic(string body)
    {
        using var client = new HttpClient(new SimulatedHttp(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        }));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            VersionProbe.RequestAsync(client, KubeConfigTests.Profile().Selected, TestContext.Current.CancellationToken));
        Assert.Contains("server version", error.Message);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task OutputLimitKeepsWholeUnicodeCharacters(int remaining, bool truncated)
    {
        string prefix = new('x', 256 * 1024 - remaining);
        using var text = new StringReader(prefix + "🙂");
        var output = await ClusterActions.ReadBounded(text, TestContext.Current.CancellationToken);
        Assert.Equal(prefix + (truncated ? Environment.NewLine + "[Output truncated]" : "🙂"), output);
        Assert.Equal(-1, text.Read());
    }

    [Fact]
    public async Task OutputIsDrainedAndBounded()
    {
        using var text = new StringReader(new string('x', 500000));
        var output = await ClusterActions.ReadBounded(text, TestContext.Current.CancellationToken);
        Assert.EndsWith("[Output truncated]", output);
        Assert.True(output.Length < 270000);
        Assert.Equal(-1, text.Read());
    }

    [Fact]
    public async Task SuccessfulClientWithNoOutputReturnsAnExplicitEmptyResult()
    {
        using var folder = new TestFolder();
        using var run = new OperationFolder(folder.Root);
        var program = OperatingSystem.IsLinux() ? "/bin/true" : Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var info = ClusterActions.StartInfo(program, run, []);
        info.ArgumentList.Clear();
        if (OperatingSystem.IsWindows())
            foreach (var argument in new[] { "/d", "/c", "exit", "0" }) info.ArgumentList.Add(argument);
        Assert.Equal("No results.", await ClusterActions.Execute(info, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProcessRunnerCapturesHelpAndRejectsAnErrorExit()
    {
        using var folder = new TestFolder();
        using var run = new OperationFolder(folder.Root);
        bool linux = OperatingSystem.IsLinux();
        var info = ClusterActions.StartInfo(linux ? "/usr/bin/env" : Path.Combine(Environment.SystemDirectory, "where.exe"), run, []);
        info.ArgumentList.Clear();
        info.ArgumentList.Add(linux ? "--help" : "/?");
        var result = await ClusterActions.Execute(info, TestContext.Current.CancellationToken);
        Assert.NotEmpty(result);
        info.ArgumentList.Clear();
        info.ArgumentList.Add(linux ? "--invalid" : "/invalid");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ClusterActions.Execute(info, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ClusterActions.Execute(info, new CancellationToken(true)));
    }
}
