using System.IO.Pipes;
using System.Security.Cryptography;

namespace BoostSSH.Tests;

public sealed class WorkerImageTests
{
    [Fact]
    public void VerifyWorkerImageAndHoldItReadOnlyUntilLaunch()
    {
        using var fixture = new ProfileFixture();
        var path = Path.Combine(fixture.Folder, "candidate.bin");
        byte[] image = [0x11, 0x22, 0x33];
        string pin = Convert.ToHexString(SHA256.HashData(image));
        File.WriteAllBytes(path, image);
        Assert.Null(WorkerImage.OpenBundled());
        Assert.Throws<InvalidDataException>(() => WorkerImage.OpenVerified(path, null));
        using (var opened = WorkerImage.OpenVerified(path, pin))
        {
            Assert.Equal(path, opened.Name);
            if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => File.WriteAllBytes(path, [0x44]));
        }
        File.WriteAllBytes(path, [0x55]);
        Assert.Throws<InvalidDataException>(() => WorkerImage.OpenVerified(path, pin));
        File.Delete(path);
        Assert.Throws<FileNotFoundException>(() => WorkerImage.OpenVerified(path, pin));
    }

    [Fact]
    public void AWorkerRequiresAnExplicitParentAndAbsolutePath()
    {
        Assert.Equal(1, WorkerHost.Main([]));
        Assert.Equal(1, WorkerHost.Main(["--desktop", "test", "1", Environment.ProcessPath!]));
        Assert.Equal(1, WorkerHost.Main(["--worker", "test", "invalid", Environment.ProcessPath!]));
        Assert.Equal(1, WorkerHost.Main(["--worker", "test", "1", "app.exe"]));
        Assert.False(WorkerHost.IsParent(Environment.ProcessId));
    }

    [Fact]
    public async Task RejectARealPipeWithoutTheLaunchRelation()
    {
        string name = "BoostSSH.Test." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accepted = server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, WorkerHost.Main(["--worker", name, Environment.ProcessId.ToString(), Environment.ProcessPath!]));
        await accepted;
    }
}
