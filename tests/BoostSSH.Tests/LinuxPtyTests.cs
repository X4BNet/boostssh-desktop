using System.Text;

namespace BoostSSH.Tests;

public sealed class LinuxPtyTests
{
    public static bool Linux => OperatingSystem.IsLinux();

    [Theory]
    [InlineData("sh -c whoami")]
    [InlineData("/bin/bash")]
    [InlineData("../bash")]
    [InlineData("bash;id")]
    [InlineData("")]
    public void SyncedNamesCannotBecomeCommands(string value)
    {
        Assert.False(LocalPty.IsSupported(value));
        Assert.Throws<NotSupportedException>(() => LocalPty.Resolve(value));
    }

    [Fact(SkipUnless = nameof(Linux), Skip = "Requires a Linux controlling terminal.")]
    public async Task ShellHasAControllingTerminalWithLiveSizeAndUtf8Output()
    {
        Assert.Equal(["bash", "sh"], LocalPty.Choices);
        Assert.Equal("/bin/bash", LocalPty.Resolve("BASH"));
        Assert.Throws<NotSupportedException>(() => LocalPty.Resolve("cmd"));
        using var timeout = Deadline();
        await using var shell = LocalPty.Open("sh");
        await shell.WriteAsync("stty -echo; stty size; test -t 0 && test -t 1 && test -t 2 && printf '<%s>' \"$TERM\"; read x\r"u8.ToArray(), timeout.Token);
        string result = await Read(shell, "<xterm-256color>", timeout.Token);
        Assert.Contains("28 90", result);
        await shell.ResizeAsync(104, 41, timeout.Token);
        await shell.WriteAsync("continue\rstty size; printf '✓ %s' 'ready'; exit\r"u8.ToArray(), timeout.Token);
        string tail = await Read(shell, null, timeout.Token);
        Assert.Contains("41 104", tail);
        Assert.Contains("✓ ready", tail);
    }

    [Fact(SkipUnless = nameof(Linux), Skip = "Requires a Linux controlling terminal.")]
    public async Task CancellingAPendingReadKeepsTerminalUsableAndDisposalWakesNextReader()
    {
        using var timeout = Deadline();
        await using var shell = LocalPty.Open("sh");
        await shell.WriteAsync("stty -echo; printf 'waiting-%d' 1; read x; printf 'again-%s' \"$x\"; read y\r"u8.ToArray(), timeout.Token);
        await Read(shell, "waiting-1", timeout.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task<int> pending = shell.ReadAsync(new byte[64], cancel.Token);
        Assert.False(pending.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await shell.WriteAsync("ok\r"u8.ToArray(), timeout.Token);
        await Read(shell, "again-ok", timeout.Token);
        pending = shell.ReadAsync(new byte[64], timeout.Token);
        await shell.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact(SkipUnless = nameof(Linux), Skip = "Requires a Linux controlling terminal.")]
    public async Task WritesRespectBackpressureAndCanBeInterrupted()
    {
        using var timeout = Deadline();
        await using var shell = LocalPty.Open("sh");
        await shell.WriteAsync("stty raw -echo; printf 'hold-%d' 1; exec /bin/sleep 15\r"u8.ToArray(), timeout.Token);
        await Read(shell, "hold-1", timeout.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task pending = shell.WriteAsync(new byte[1024 * 1024], cancel.Token);
        Assert.False(pending.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shell.ResizeAsync(90, 28, cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shell.ReadAsync(new byte[16], cancel.Token));
        Assert.Equal(0, await shell.ReadAsync(Memory<byte>.Empty, timeout.Token));
        Assert.False(timeout.IsCancellationRequested);
    }

    private static CancellationTokenSource Deadline()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    private static async Task<string> Read(IShell shell, string? marker, CancellationToken token)
    {
        byte[] buffer = new byte[16384];
        int used = 0;
        while (used < buffer.Length)
        {
            int count = await shell.ReadAsync(buffer.AsMemory(used), token);
            if (count == 0) break;
            used += count;
            if (marker != null && Encoding.UTF8.GetString(buffer, 0, used).Contains(marker)) break;
        }
        string result = Encoding.UTF8.GetString(buffer, 0, used);
        if (marker != null) Assert.Contains(marker, result);
        return result;
    }
}
