using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class KubectlInstallationTests
{
    [Theory]
    [InlineData((int)KubectlPlatform.Windows, "Windows", "winget install -e --id Kubernetes.kubectl", "windows")]
    [InlineData((int)KubectlPlatform.Ubuntu, "Ubuntu Desktop", "sudo snap install kubectl --classic", "linux")]
    [InlineData((int)KubectlPlatform.Linux, "Other Linux", "sha256sum --check", "linux")]
    [InlineData((int)KubectlPlatform.MacOS, "macOS", "brew install kubectl", "macos")]
    public void EachPlatformHasInstructionsAndAFixedOfficialGuide(int platform, string name, string command, string slug)
    {
        var content = KubectlInstallation.For((KubectlPlatform)platform);
        Assert.Equal(name, content.Name);
        Assert.Contains(command, content.Command);
        Assert.NotEmpty(content.Instructions);
        Assert.Equal($"https://kubernetes.io/docs/tasks/tools/install-kubectl-{slug}/", content.Guide.AbsoluteUri);
    }

    [Theory]
    [InlineData("ID=ubuntu", (int)KubectlPlatform.Ubuntu)]
    [InlineData("# comment\nID=\"ubuntu\"\n", (int)KubectlPlatform.Ubuntu)]
    [InlineData("ID='ubuntu'\r\n", (int)KubectlPlatform.Ubuntu)]
    [InlineData("ID=fedora\nID_LIKE=ubuntu", (int)KubectlPlatform.Linux)]
    [InlineData("ID_LIKE=ubuntu", (int)KubectlPlatform.Linux)]
    [InlineData("ID=\"$(echo ubuntu)\"", (int)KubectlPlatform.Linux)]
    [InlineData("ID=\"ubuntu", (int)KubectlPlatform.Linux)]
    [InlineData("ID='ubuntu\"", (int)KubectlPlatform.Linux)]
    [InlineData("", (int)KubectlPlatform.Linux)]
    [InlineData("ID=fedora\nID=ubuntu", (int)KubectlPlatform.Ubuntu)]
    public void LinuxIdentificationUsesOnlyTheDistributionId(string release, int expected) =>
        Assert.Equal((KubectlPlatform)expected, KubectlInstallation.LinuxPlatform(_ => release));

    [Fact]
    public void LinuxIdentificationFallsBackOnlyWhenThePrimaryFileIsAbsent()
    {
        var reads = new List<string>();
        Assert.Equal(KubectlPlatform.Ubuntu, KubectlInstallation.LinuxPlatform(file =>
        {
            reads.Add(file);
            return file == "/etc/os-release" ? throw new FileNotFoundException() : "ID=ubuntu";
        }));
        Assert.Equal(new[] { "/etc/os-release", "/usr/lib/os-release" }, reads);
        foreach (var error in new Exception[] { new IOException(), new UnauthorizedAccessException(), new DirectoryNotFoundException() })
            Assert.Equal(KubectlPlatform.Linux, KubectlInstallation.LinuxPlatform(_ => throw error));
        int count = 0;
        Assert.Equal(KubectlPlatform.Linux, KubectlInstallation.LinuxPlatform(_ => { count++; return "invalid"; }));
        Assert.Equal(1, count);
    }
}
