using System.Diagnostics;
using System.IO.Pipes;

namespace BoostSSH.Tests;

public sealed class ChildStartupTests
{
    [Fact]
    public async Task CancelledResizeLeavesTheLocalTerminalUsable()
    {
        await using var shell = LocalPty.Open(OperatingSystem.IsWindows() ? "cmd" : "sh");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            shell.ResizeAsync(104, 41, new CancellationToken(true)));
        await shell.ResizeAsync(90, 28, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconnectedChildExitsPromptlyOrIsReapedOnCancellation(bool cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var server = new NamedPipeServerStream(Guid.NewGuid().ToString("N"), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-I", "-B", "-c", cancel ? "import time; time.sleep(30)" : "raise SystemExit(7)" }
        };
        using var child = Process.Start(info)!;
        try
        {
            var startup = Link.WaitForChild(server, child, timeout.Token);
            if (cancel)
            {
                timeout.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup);
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => startup);
                Assert.Equal(7, child.ExitCode);
            }
            Assert.True(child.HasExited);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync(CancellationToken.None);
        }
    }
}
