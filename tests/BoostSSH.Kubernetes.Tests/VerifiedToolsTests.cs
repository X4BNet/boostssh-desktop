using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

internal sealed class SimulatedHttp(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    internal int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Calls++;
        return Task.FromResult(answer(request));
    }
}

public sealed class VerifiedToolsTests
{
    private static Task<bool> Allow(ToolDownload _, CancellationToken token) => Task.FromResult(true);

    [Fact]
    public void ToolMatrixMatchesAndroidAndTargetsOnlyOfficialSites()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "android-matrix.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var releases = document.RootElement.GetProperty("engines");
        Assert.Equal(Release.All.Length, releases.GetArrayLength());
        foreach (var item in releases.EnumerateArray())
        {
            var release = Release.Pin(item.GetProperty("minor").GetString()!);
            Assert.Equal(item.GetProperty("clientVersion").GetString(), release.Kubectl);
            Assert.Equal(item.GetProperty("helmVersion").GetString(), release.Helm);
            foreach (var (rid, arch) in new[] { (Architecture.X64, "amd64"), (Architecture.Arm64, "arm64") })
            {
                var cli = release.Package(false, rid, ToolPlatform.Windows);
                var helm = release.Package(true, rid, ToolPlatform.Windows);
                Assert.Equal($"https://dl.k8s.io/release/v{release.Kubectl}/bin/windows/{arch}/kubectl.exe", cli.Address.AbsoluteUri);
                Assert.Equal($"https://get.helm.sh/helm-v{release.Helm}-windows-{arch}.zip", helm.Address.AbsoluteUri);
                Assert.Equal($"windows-{arch}/helm.exe", helm.Entry);
                Assert.Null(cli.Entry);
                Assert.Equal(32, Convert.FromHexString(helm.Digest).Length);
                Assert.Equal(32, Convert.FromHexString(cli.Digest).Length);
                var linuxCli = release.Package(false, rid, ToolPlatform.Linux);
                var linuxHelm = release.Package(true, rid, ToolPlatform.Linux);
                Assert.Equal($"https://dl.k8s.io/release/v{release.Kubectl}/bin/linux/{arch}/kubectl", linuxCli.Address.AbsoluteUri);
                Assert.Equal($"https://get.helm.sh/helm-v{release.Helm}-linux-{arch}.tar.gz", linuxHelm.Address.AbsoluteUri);
                Assert.Equal($"linux-{arch}/helm", linuxHelm.Entry);
                Assert.Null(linuxCli.Entry);
                Assert.Equal(32, Convert.FromHexString(linuxHelm.Digest).Length);
                Assert.Equal(32, Convert.FromHexString(linuxCli.Digest).Length);
                Assert.NotEqual(helm.Digest, linuxHelm.Digest);
                Assert.NotEqual(cli.Digest, linuxCli.Digest);
                Assert.Equal(OperatingSystem.IsLinux() ? linuxCli : cli, release.Package(false, rid));
            }
        }
        Assert.Throws<InvalidDataException>(() => Release.Pin("1.29"));
        Assert.Throws<InvalidDataException>(() => Release.Closest(2, 2));
        Assert.Throws<InvalidDataException>(() => Release.Closest(1, -1));
        Assert.Throws<PlatformNotSupportedException>(() => Release.All[0].Package(true, Architecture.X86));
        Assert.Equal("1.35", Release.Closest(1, 34).Label);
        Assert.Equal("1.38", Release.Closest(1, 40).Label);
        Assert.Equal("1.36", Release.Closest(1, 36).Label);
    }

    private static HttpResponseMessage Bytes(byte[] content) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
    private static ToolPackage Fake(byte[] data, bool helm = false, ToolPlatform? platform = null) =>
        Release.All[0].Package(helm, Architecture.X64, platform ?? ToolPlatform.Windows)
            with { Digest = Convert.ToHexString(SHA256.HashData(data)) };
    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Redirect)
    {
        Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) }
    };

    [Fact]
    public async Task WindowsClientDownloadsOnDemandThenReusesOnlyValidatedFiles()
    {
        using var tmp = new TestFolder();
        byte[] bytes = "placeholder only"u8.ToArray();
        var package = Fake(bytes);
        var simulated = new SimulatedHttp(request => request.RequestUri!.Host == "dl.k8s.io"
            ? Redirect("https://cdn.dl.k8s.io/client") : Bytes(bytes));
        using var http = new HttpClient(simulated);
        int prompts = 0;
        var cache = new VerifiedTools(tmp.Root, http, (tool, _) =>
        {
            Assert.Equal(new ToolDownload("kubectl", Release.All[0].Kubectl, "dl.k8s.io"), tool);
            prompts++;
            return Task.FromResult(true);
        });
        Assert.Equal(0, simulated.Calls);

        string name;
        await using (var file = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
        {
            name = file.Name;
            Assert.Equal(0, file.Position);
            if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => File.WriteAllBytes(file.Name, [1]));
        }
        await using (var second = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
            Assert.Equal(name, second.Name);
        Assert.Equal(2, simulated.Calls);
        Assert.Equal(1, prompts);
        File.WriteAllBytes(name, [1]);
        await using (var repaired = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
            Assert.Equal(bytes, File.ReadAllBytes(repaired.Name));
        Assert.Equal(4, simulated.Calls);
        Assert.Equal(2, prompts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DenialOrCancellationDuringApprovalNeverDownloads(bool cancel)
    {
        using var tmp = new TestFolder();
        var simulated = new SimulatedHttp(_ => throw new InvalidOperationException("Unexpected request"));
        using var client = new HttpClient(simulated);
        using var stop = new CancellationTokenSource();
        var cache = new VerifiedTools(tmp.Root, client, (tool, token) =>
        {
            Assert.Equal(0, simulated.Calls);
            Assert.Equal(new ToolDownload("Helm", Release.All[0].Helm, "get.helm.sh"), tool);
            if (cancel) stop.Cancel();
            return Task.FromResult(cancel);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.OpenAsync(Fake([1], true), stop.Token));
        Assert.Empty(Directory.EnumerateFiles(tmp.Root, "*", SearchOption.AllDirectories));
        Assert.Equal(0, simulated.Calls);
    }

    [Fact]
    public async Task HelmExtractsOneMemberAndRepairsTamperedBinaryOffline()
    {
        using var tmp = new TestFolder();
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            archive.CreateEntry("../unwanted");
            archive.CreateEntry("windows-arm64/helm.exe");
            using var entry = archive.CreateEntry("windows-amd64/helm.exe").Open();
            entry.Write("placeholder"u8);
        }
        var package = Fake(bytes.ToArray(), true);
        var simulated = new SimulatedHttp(_ => Bytes(bytes.ToArray()));
        using var http = new HttpClient(simulated);
        var cache = new VerifiedTools(tmp.Root, http, Allow);
        string name;
        await using (var file = await cache.OpenAsync(package, TestContext.Current.CancellationToken)) name = file.Name;
        Assert.Equal("placeholder", File.ReadAllText(name));
        Assert.False(File.Exists(Path.Combine(tmp.Root, "unwanted")));
        await using (var cached = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
            Assert.Equal(name, cached.Name);
        File.WriteAllText(name, "invalid");
        await using (var file = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
            Assert.Equal("placeholder", File.ReadAllText(file.Name));
        foreach (var entry in new[] { "missing", "windows-arm64/helm.exe" })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                cache.OpenAsync(package with { Entry = entry }, TestContext.Current.CancellationToken));
        Assert.Equal("placeholder", File.ReadAllText(name));
        Assert.Equal(1, simulated.Calls);
    }

    [Fact]
    public async Task LinuxHelmReadsOnlyExpectedRegularMemberAndRepairsCachedExecutable()
    {
        using var tmp = new TestFolder();
        using var bytes = new MemoryStream();
        using (var gzip = new GZipStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
        using (var archive = new TarWriter(gzip))
        {
            archive.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../unexpected")
                { DataStream = new MemoryStream("other"u8.ToArray()) });
            archive.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "linux-arm64/helm") { LinkName = "another" });
            archive.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "linux-amd64/helm")
                { DataStream = new MemoryStream("placeholder"u8.ToArray()) });
        }
        var package = Fake(bytes.ToArray(), true, ToolPlatform.Linux);
        var simulated = new SimulatedHttp(_ => Bytes(bytes.ToArray()));
        using var http = new HttpClient(simulated);
        var cache = new VerifiedTools(tmp.Root, http, Allow);
        var token = TestContext.Current.CancellationToken;
        string path;
        await using (var file = await cache.OpenAsync(package, token)) path = file.Name;
        Assert.Equal("helm", Path.GetFileName(path));
        Assert.Equal("placeholder", File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(tmp.Root, "unexpected")));
        await using (var file = await cache.OpenAsync(package, token)) Assert.Equal(path, file.Name);
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
            File.SetUnixFileMode(path, UnixFileMode.UserWrite | UnixFileMode.UserRead);
        }
        File.WriteAllText(path, "invalid");
        await using (var file = await cache.OpenAsync(package, token)) Assert.Equal("placeholder", File.ReadAllText(path));
        foreach (string entry in new[] { "linux-arm64/helm", "missing" })
            await Assert.ThrowsAsync<InvalidDataException>(() => cache.OpenAsync(package with { Entry = entry }, token));
        Assert.Equal(1, simulated.Calls);
    }

    [Fact]
    public async Task LinuxStartsTheVerifiedExecutableEvenIfItsNameIsReplaced()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux procfs.");
        using var tmp = new TestFolder();
        // Some distros ship env as a multicall binary that dispatches by argv[0].
        byte[] content = File.ReadAllBytes("/bin/sh");
        using var http = new HttpClient(new SimulatedHttp(_ => Bytes(content)));
        var cache = new VerifiedTools(tmp.Root, http, Allow);
        var token = TestContext.Current.CancellationToken;
        await using var file = await cache.OpenAsync(Fake(content, platform: ToolPlatform.Linux), token);
        Assert.Equal("kubectl", Path.GetFileName(file.Name));
        File.Move(file.Name, file.Name + ".old");
        File.WriteAllText(file.Name, "replaced");
        using var run = new OperationFolder(tmp.Root);
        run.Write(KubeConfigTests.Profile().Selected, "default");
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(run.Config));
        var start = ClusterActions.StartInfo(BoostSSH.Protection.VerifiedExecutable.LaunchPath(file), run, []);
        start.ArgumentList.Clear();
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("/usr/bin/env");
        string result = await ClusterActions.Execute(start, token);
        Assert.Contains("TMPDIR=" + run.DirectoryName, result);
        Assert.Contains("PATH=/usr/bin:/bin", result);
        Assert.DoesNotContain("SystemRoot", result);
        Assert.DoesNotContain("synthetic-token", result);
    }

    [Fact]
    public async Task MismatchNetworkFailureAndExternalRedirectsNeverInstallAnything()
    {
        using var tmp = new TestFolder();
        var package = Fake([1, 2, 3]);
        async Task Download(HttpResponseMessage reply)
        {
            using var client = new HttpClient(new SimulatedHttp(_ => reply));
            using var file = await new VerifiedTools(tmp.Root, client, Allow).OpenAsync(package, TestContext.Current.CancellationToken);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => Download(Bytes([3, 2, 1])));
        await Assert.ThrowsAsync<HttpRequestException>(() => Download(new(HttpStatusCode.NotFound)));
        await Assert.ThrowsAsync<HttpRequestException>(() => Download(Redirect("/loop")));
        foreach (string url in new[] { "https://mirror.invalid", "http://dl.k8s.io", "https://get.helm.sh:1234",
                     "https://user@dl.k8s.io" })
            await Assert.ThrowsAsync<InvalidDataException>(() => Download(Redirect(url)));
        Assert.Empty(Directory.EnumerateFiles(tmp.Root, "*", SearchOption.AllDirectories));
    }
}
