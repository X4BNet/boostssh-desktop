using System.Text.Json;
using BoostSSH.Protection;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class InstalledToolsTests
{
    [Fact]
    public void EngineLanesStillTrackTheSharedAndroidContract()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "android-matrix.json")));
        var releases = document.RootElement.GetProperty("engines");
        Assert.Equal(Release.All.Length, releases.GetArrayLength());
        foreach (var item in releases.EnumerateArray())
        {
            var release = Release.Pin(item.GetProperty("minor").GetString()!);
            Assert.Equal(item.GetProperty("clientVersion").GetString(), release.Kubectl);
            Assert.Equal(item.GetProperty("helmVersion").GetString(), release.Helm);
        }
        Assert.Throws<InvalidDataException>(() => Release.Pin("1.29"));
        Assert.Throws<InvalidDataException>(() => Release.Closest(2, 2));
        Assert.Throws<InvalidDataException>(() => Release.Closest(1, -1));
        Assert.Equal("1.35", Release.Closest(1, 34).Label);
        Assert.Equal("1.38", Release.Closest(1, 40).Label);
        Assert.Equal("1.36", Release.Closest(1, 36).Label);
    }

    private static string Fixture(string folder, bool helm)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, (helm ? "helm" : "kubectl") + (OperatingSystem.IsWindows() ? ".exe" : ""));
        File.WriteAllText(file, "test");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(file, UnixFileMode.UserExecute | UnixFileMode.UserRead);
        return file;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyExplicitAbsoluteEntriesCanChooseTheClient(bool helm)
    {
        using var folder = new TestFolder();
        var first = Path.Combine(folder.Root, "with spaces");
        var expected = Fixture(first, helm);
        Fixture(folder.Root, helm);
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, folder.Root);
        var path = string.Join(Path.PathSeparator,
            "", ".", relative, "//invalid", Environment.CurrentDirectory,
            Path.Combine(folder.Root, "removed"), OperatingSystem.IsWindows() ? $"\"{first}\"" : first, folder.Root);
        using var file = InstalledTools.Open(helm, path);
        Assert.Equal(expected, file.Name);
        Assert.False(file.CanWrite);
        Assert.Equal("test", File.ReadAllText(VerifiedExecutable.LaunchPath(file)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingEmptyAndNonExecutableClientsHaveActionableErrors(bool helm)
    {
        using var folder = new TestFolder();
        var file = Fixture(folder.Root, helm);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.Throws<ToolUnavailableException>(() => InstalledTools.Open(helm, folder.Root));
        }
        File.WriteAllText(file, "");
        foreach (var path in new[] { null, "", folder.Root, ".", "relative" })
        {
            var error = Assert.Throws<ToolUnavailableException>(() => InstalledTools.Open(helm, path));
            Assert.Contains("PATH", error.Message);
            Assert.Contains(helm ? "helm" : "kubectl", error.Message);
            Assert.DoesNotContain(folder.Root, error.Message);
            Assert.Equal(helm ? InstalledTool.Helm : InstalledTool.Kubectl, error.Failure!.Tool);
            Assert.Equal(path == folder.Root ? ToolFailureReason.CannotStart : ToolFailureReason.NotFound, error.Failure.Reason);
        }
    }

    [Fact]
    public void RegisteredWindowsPathFindsAClientInstalledAfterTheBrokerStarted()
    {
        using var folder = new TestFolder();
        string? registration = null;
        string PathNow() => InstalledTools.WindowsPath(Path.Combine(folder.Root, "old-bin"),
            target => target == EnvironmentVariableTarget.User ? registration : null);
        Assert.Throws<ToolUnavailableException>(() => InstalledTools.Open(false, PathNow()));
        var expected = Fixture(Path.Combine(folder.Root, "new-bin"), false);
        registration = Path.GetDirectoryName(expected);
        using var client = InstalledTools.Open(false, PathNow());
        Assert.Equal(expected, client.Name);
    }

    [Fact]
    public void RegisteredWindowsPathPreservesTheExplicitClientAndHandlesRestrictedRegistryAccess()
    {
        using var folder = new TestFolder();
        var explicitClient = Fixture(Path.Combine(folder.Root, "explicit"), false);
        var registered = Fixture(Path.Combine(folder.Root, "registered"), false);
        using (var client = InstalledTools.Open(false, InstalledTools.WindowsPath(Path.GetDirectoryName(explicitClient),
            _ => Path.GetDirectoryName(registered)))) Assert.Equal(explicitClient, client.Name);
        using (var client = InstalledTools.Open(false, InstalledTools.WindowsPath(Path.GetDirectoryName(explicitClient),
            _ => throw new System.Security.SecurityException()))) Assert.Equal(explicitClient, client.Name);
        using (var client = InstalledTools.Open(false, InstalledTools.WindowsPath(null,
            target => target == EnvironmentVariableTarget.Machine ? throw new UnauthorizedAccessException()
                : Path.GetDirectoryName(registered)))) Assert.Equal(registered, client.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommandLinksUseTheFinalExecutableInsteadOfTheLinkLength(bool helm)
    {
        using var folder = new TestFolder();
        var expected = Fixture(Path.Combine(folder.Root, "package"), helm);
        var bin = Directory.CreateDirectory(Path.Combine(folder.Root, "links")).FullName;
        var link = Path.Combine(bin, Path.GetFileName(expected));
        try { File.CreateSymbolicLink(link, expected); }
        catch (UnauthorizedAccessException) { Assert.Skip("Requires permission to create symbolic links."); }
        using var client = InstalledTools.Open(helm, bin);
        Assert.NotEqual(link, client.Name);
        Assert.EndsWith(Path.Combine("package", Path.GetFileName(expected)), client.Name);
        Assert.Equal("test", File.ReadAllText(VerifiedExecutable.LaunchPath(client)));
    }

    [Theory]
    [InlineData("""{"clientVersion":{"gitVersion":"v1.38.0+k3s1"}}""", false, "v1.38.0+k3s1")]
    [InlineData("""{"clientVersion":{"gitVersion":"v1.37.2-rc.1"}}""", false, "v1.37.2-rc.1")]
    [InlineData("v3.15.0\n", true, "v3.15.0")]
    [InlineData("v4.2.4", true, "v4.2.4")]
    public void ClientVersionsPreserveSafeDistributionSuffixes(string reply, bool helm, string expected) =>
        Assert.Equal(expected, InstalledTools.ParseVersion(reply, helm));

    [Theory]
    [InlineData("unexpected text", false)]
    [InlineData("null", false)]
    [InlineData("{}", false)]
    [InlineData("""{"clientVersion":{"gitVersion":null}}""", false)]
    [InlineData("""{"clientVersion":{}}""", false)]
    [InlineData("""{"clientVersion":{"gitVersion":"v2.0.0"}}""", false)]
    [InlineData("v4.2.0\ninjected", true)]
    [InlineData("v4.1.9.2", true)]
    [InlineData("v2.1.0", true)]
    [InlineData("v3.bad.0", true)]
    [InlineData("3.1.10", true)]
    public void InvalidClientCannotEchoItsOutput(string reply, bool helm)
    {
        var error = Assert.Throws<ToolUnavailableException>(() => InstalledTools.ParseVersion(reply, helm));
        Assert.Contains("PATH", error.Message);
        Assert.DoesNotContain(reply, error.Message);
        Assert.Equal(new(helm ? InstalledTool.Helm : InstalledTool.Kubectl, ToolFailureReason.InvalidClient), error.Failure);
    }

    [Fact]
    public async Task ClientErrorStopsBeforeStagingAnyCredentials()
    {
        using var folder = new TestFolder();
        var path = Fixture(folder.Root, false);
        var ct = TestContext.Current.CancellationToken;
        var profile = KubeConfigTests.Profile();
        async Task<string> Run(Exception failure) => await ClusterActions.RunCore(folder.Root, profile, new(Operation.Pods, "dev"),
            new Progress<string>(), ct, _ => File.OpenRead(path), (start, _) =>
            {
                Assert.False(File.Exists(Path.Combine(start.WorkingDirectory, "config")));
                throw failure;
            });
        foreach (var reason in new Exception[] { new InvalidOperationException("secret"), new OperationCanceledException() })
        {
            var error = await Assert.ThrowsAsync<ToolUnavailableException>(() => Run(reason));
            Assert.DoesNotContain("secret", error.Message);
            Assert.Empty(Directory.GetDirectories(folder.Root));
        }
    }

    [Fact]
    public async Task LinuxLaunchKeepsTheChosenClientIfAPathIsReplaced()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux procfs.");
        using var folder = new TestFolder();
        string path = Path.Combine(folder.Root, "kubectl");
        File.Copy("/bin/true", path);
        using var file = InstalledTools.Open(false, folder.Root);
        File.Move(path, path + "-previous");
        File.Copy("/bin/false", path);
        using var run = new OperationFolder(folder.Root);
        var start = ClusterActions.StartInfo(VerifiedExecutable.LaunchPath(file), run, []);
        Assert.Equal("No results.", await ClusterActions.Execute(start, TestContext.Current.CancellationToken));
    }
}
