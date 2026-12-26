using System.IO.Pipes;
using System.Text;

namespace BoostSSH.Tests;

public sealed class AgentWslTests
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task RelayUsesSeparateEndpointAndAdvisoryDescription()
    {
        if (!OperatingSystem.IsWindows()) return;
        string? observed = null;
        int count = 0;
        using var endpoint = new AgentEndpoint(true, (peer, frame, _) =>
        {
            Assert.True(peer.Wsl);
            observed = peer.WslInfo;
            count++;
            return Task.FromResult<byte[]>(frame is [11] ? [12, 0, 0, 0, 0] : [5]);
        }, "BoostSSH.WslTest." + Guid.NewGuid().ToString("N"));
        using var client = new NamedPipeClientStream(".", endpoint.Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(5000, ct);
        using var input = new MemoryStream();
        await AgentEndpoint.Write(input, Encoding.UTF8.GetBytes("/usr/bin/ssh\n\u202e"), ct);
        await AgentEndpoint.Write(input, [11], ct);
        await AgentEndpoint.Write(input, [17], ct);
        input.Position = 0;
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<EndOfStreamException>(() => AgentWsl.Relay(input, output, client, ct));
        Assert.Equal("/usr/bin/ssh??", observed);
        Assert.Equal(2, count);
        output.Position = 0;
        Assert.Equal(new byte[] { 12, 0, 0, 0, 0 }, await AgentEndpoint.Read(output, 5, ct));
        Assert.Equal(new byte[] { 5 }, await AgentEndpoint.Read(output, 1, ct));
        endpoint.Dispose();
        await endpoint.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task OnlyLocalRelayMayConnectToWslEndpoint()
    {
        using var input = new MemoryStream();
        var id = Guid.NewGuid().ToString("N")[..16];
        await AgentEndpoint.Write(input, Encoding.ASCII.GetBytes(id), ct);
        await AgentEndpoint.Write(input, "relay"u8.ToArray(), ct);
        await AgentEndpoint.Write(input, [11], ct);
        input.Position = 0;
        using var output = new MemoryStream();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(1, await AgentWsl.RelayAsync(input, output));
            return;
        }
        using var endpoint = new AgentEndpoint(true,
            (_, _, _) => Task.FromResult<byte[]>([12, 0, 0, 0, 0]), AgentEndpoint.PipeName(true, id));
        Assert.Equal(0, await AgentWsl.RelayAsync(input, output));
        output.Position = 0;
        Assert.Equal(new byte[] { 12, 0, 0, 0, 0 }, await AgentEndpoint.Read(output, 5, ct));
        foreach (var bytes in new byte[][] { [255, 255, 255, 255], [0, 0, 0, 1, 42],
            [0, 0, 0, 16, ..Encoding.ASCII.GetBytes("Z" + id[1..])] })
        {
            using var invalid = new MemoryStream(bytes);
            Assert.Equal(1, await AgentWsl.RelayAsync(invalid, output));
        }
        endpoint.Dispose();
        await endpoint.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public void StoreRelayOnlyPublishesTheVerifiedVersion()
    {
        string family = "Example.BoostSSH_abcdefghijklm";
        string package = "Example.BoostSSH_1.2.3.0_x64__abcdefghijklm";
        var root = Directory.CreateTempSubdirectory("BoostSSH-package-");
        try
        {
            string exe = Path.Combine(root.FullName, package, "BoostSSH.exe");
            var version = AgentWsl.PackageVersion(exe, family, package);
            Assert.Equal(new Version(1, 2, 3, 0), version);
            Assert.Throws<IOException>(() => AgentWsl.PackageVersion(exe, family, "unknown"));
            Assert.Throws<IOException>(() => AgentWsl.PackageVersion(exe, family + "a", package));
            Assert.Throws<IOException>(() => AgentWsl.PackageVersion(exe, family, package.Replace("1.2.3.0", "unknown")));
            Assert.Throws<IOException>(() => AgentWsl.PackageVersion(exe, family, package.Replace("1.2.3.0", "1.2")));
            Assert.Throws<IOException>(() => AgentWsl.PackageVersion(exe, family, package.Replace("1.2.3.0", "01.2.3.0")));
            Assert.Throws<IOException>(() => AgentWsl.PackageVersion(exe, family, package.Replace("1.2.3.0", "1.2.4.0")));
            Assert.Throws<IOException>(() => AgentWsl.PackageVersion(exe + ".bak", family, package));
            AgentWsl.PublishVersion(root.FullName, null);
            Assert.Empty(root.GetFiles());
            AgentWsl.PublishVersion(root.FullName, version);
            string marker = Path.Combine(root.FullName, "wsl-version");
            Assert.Equal("1.2.3.0", File.ReadAllText(marker));
            AgentWsl.PublishVersion(root.FullName, new Version(1, 3, 0, 0));
            Assert.Equal("1.3.0.0", File.ReadAllText(marker));
            Assert.Single(root.GetFiles());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void WslHelperUsesOwnerOnlySocketAndNoStartupFile()
    {
        var root = Directory.CreateTempSubdirectory("BoostSSH wsl ' ");
        try
        {
            var command = AgentWsl.Install(root.FullName);
            Assert.Throws<IOException>(() => AgentWsl.Install(Path.Combine(root.FullName, "unsafe\npath")));
            Assert.StartsWith("export SSH_AUTH_SOCK=", command);
            Assert.Contains("'\"'\"'", command);
            var script = Assert.Single(Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories));
            string contents = File.ReadAllText(script);
            Assert.DoesNotContain("__BOOSTSSH_EXECUTABLE__", contents);
            Assert.DoesNotContain("__BOOSTSSH_MSIX__", contents);
            Assert.Contains(Paths.ProfileId, contents);
            Assert.DoesNotContain("\r", contents);
            Assert.Contains("socket.SO_PEERCRED", contents);
            Assert.Contains("uid != os.getuid()", contents);
            Assert.Contains("os.chmod(path, 0o600)", contents);
            Assert.Contains("--wsl-agent", contents);
        }
        finally { root.Delete(true); }
    }
}
