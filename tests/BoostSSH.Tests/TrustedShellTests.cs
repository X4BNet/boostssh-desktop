using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH.Tests;

public sealed class TrustedShellTests
{
    [Fact]
    public void AgentEndpointIsLocalAndChildScoped()
    {
        string? initial = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        string test = "BoostSSH." + Guid.NewGuid().ToString("N");
        string endpoint = @"\\.\pipe\" + test;
        foreach (string name in new [] { test, endpoint })
        {
            string block = TrustedShells.EnvironmentBlock(name);
            Assert.EndsWith("\0\0", block);
            var lines = block.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains("SSH_AUTH_SOCK=" + endpoint, lines);
            Assert.DoesNotContain(lines, s => s.StartsWith("BOOSTSSH_", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(lines, s => s.StartsWith("SSH_AGENT_", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(initial, Environment.GetEnvironmentVariable("SSH_AUTH_SOCK"));
        }
        Assert.Throws<ArgumentException>(() => TrustedShells.EnvironmentBlock(@"\\server\pipe\test"));
        Assert.Throws<ArgumentException>(() => TrustedShells.EnvironmentBlock(" "));
        Assert.Throws<ArgumentException>(() => TrustedShells.EnvironmentBlock("bad\0path"));
    }

    [Fact]
    public void ARealShellIsAssignedBeforeStartAndLosesTrustOnRevocation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var shells = new TrustedShells();
        using var self = Process.GetCurrentProcess();
        Assert.False(shells.Contains(self.SafeHandle));
        Assert.Throws<ArgumentException>(() => shells.Start("", false));
        using var first = shells.Start("BoostSSH." + Guid.NewGuid().ToString("N"), false);
        try
        {
            Assert.False(shells.Contains(self.SafeHandle));
            Assert.True(shells.Contains(first));
            using var process = Process.GetProcessById(GetProcessId(first));
            using var peer = AgentCaller.Open(process.Id, process.StartTime.ToFileTimeUtc(), shells);
            Assert.True(peer.IsAlive);
            shells.Revoke();
            Assert.False(peer.IsAlive);
            Assert.False(shells.Contains(first));
        }
        finally { End(first); }

        using var second = shells.Start("BoostSSH.Test", false);
        using var third = shells.Start("BoostSSH.Test", false);
        try
        {
            Assert.True(shells.Contains(third));
            Assert.True(shells.Contains(second));
        }
        finally { End(second); End(third); }
        using var last = shells.Start("BoostSSH.Test", false);
        End(last);
        shells.Dispose();
        Assert.Throws<ObjectDisposedException>(() => shells.Start("BoostSSH.Test", false));
    }

    private static void End(SafeProcessHandle owned)
    {
        TerminateProcess(owned, 0);
        Assert.Equal(0u, WaitForSingleObject(owned, 5000));
    }

    [DllImport("kernel32.dll")] private static extern int GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle process, uint exit);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
