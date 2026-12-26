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
                var cli = release.Package(false, rid);
                var helm = release.Package(true, rid);
                Assert.Equal($"https://dl.k8s.io/release/v{release.Kubectl}/bin/windows/{arch}/kubectl.exe", cli.Address.AbsoluteUri);
                Assert.Equal($"https://get.helm.sh/helm-v{release.Helm}-windows-{arch}.zip", helm.Address.AbsoluteUri);
                Assert.Equal($"windows-{arch}/helm.exe", helm.Entry);
                Assert.Null(cli.Entry);
                Assert.Equal(32, Convert.FromHexString(helm.Digest).Length);
                Assert.Equal(32, Convert.FromHexString(cli.Digest).Length);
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
    private static ToolPackage Fake(byte[] data, bool zip = false) =>
        Release.All[0].Package(zip, Architecture.X64) with { Digest = Convert.ToHexString(SHA256.HashData(data)) };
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
        var cache = new VerifiedTools(tmp.Root, http);
        Assert.Equal(0, simulated.Calls);

        string name;
        await using (var file = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
        {
            name = file.Name;
            Assert.Equal(0, file.Position);
            Assert.Throws<IOException>(() => File.WriteAllBytes(file.Name, [1]));
        }
        await using (var second = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
            Assert.Equal(name, second.Name);
        Assert.Equal(2, simulated.Calls);
        File.WriteAllBytes(name, [1]);
        await using (var repaired = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
            Assert.Equal(bytes, File.ReadAllBytes(repaired.Name));
        Assert.Equal(4, simulated.Calls);
    }

    [Fact]
    public async Task HelmExtractsOneMemberAndRepairsTamperedBinaryOffline()
    {
        using var tmp = new TestFolder();
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            archive.CreateEntry("../unwanted");
            using var entry = archive.CreateEntry("windows-amd64/helm.exe").Open();
            entry.Write("placeholder"u8);
        }
        var package = Fake(bytes.ToArray(), true);
        var simulated = new SimulatedHttp(_ => Bytes(bytes.ToArray()));
        using var http = new HttpClient(simulated);
        var cache = new VerifiedTools(tmp.Root, http);
        string name;
        await using (var file = await cache.OpenAsync(package, TestContext.Current.CancellationToken)) name = file.Name;
        Assert.Equal("placeholder", File.ReadAllText(name));
        Assert.False(File.Exists(Path.Combine(tmp.Root, "unwanted")));
        await using (var cached = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
            Assert.Equal(name, cached.Name);
        File.WriteAllText(name, "invalid");
        await using (var file = await cache.OpenAsync(package, TestContext.Current.CancellationToken))
            Assert.Equal("placeholder", File.ReadAllText(file.Name));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            cache.OpenAsync(package with { Entry = "missing" }, TestContext.Current.CancellationToken));
        Assert.Equal(1, simulated.Calls);
    }

    [Fact]
    public async Task MismatchNetworkFailureAndExternalRedirectsNeverInstallAnything()
    {
        using var tmp = new TestFolder();
        var package = Fake([1, 2, 3]);
        async Task Download(HttpResponseMessage reply)
        {
            using var client = new HttpClient(new SimulatedHttp(_ => reply));
            using var file = await new VerifiedTools(tmp.Root, client).OpenAsync(package, TestContext.Current.CancellationToken);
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
