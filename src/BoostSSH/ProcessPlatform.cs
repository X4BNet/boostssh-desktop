using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

/// <summary>OS identity checks for the two ends of a private supervisor connection.
/// The framing and session protocol in Link are identical on both systems.</summary>
internal abstract class ProcessPlatform
{
    internal static ProcessPlatform Current { get; } =
        OperatingSystem.IsWindows() ? new WindowsProcesses() :
        OperatingSystem.IsLinux() ? new LinuxProcesses() : throw new PlatformNotSupportedException();

    internal abstract string Instance(string profile);
    internal abstract Mutex ClaimInstance(string instance, out bool first);
    internal abstract bool IsParent(int expected);
    internal bool IsPeer(PipeStream pipe, int expected) => expected > 0 && PeerId(pipe) == expected;
    internal abstract int PeerId(PipeStream pipe);
    internal abstract int ParentId(Process child);
    internal abstract bool MatchesImage(int pid, string expected);

    [SupportedOSPlatform("windows")]
    private sealed class WindowsProcesses : ProcessPlatform
    {
        internal override string Instance(string profile)
        {
            using var identity = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            return $"BoostSSH.{process.SessionId}.{identity.User}.{profile}";
        }

        internal override Mutex ClaimInstance(string instance, out bool first) =>
            new(true, @"Local\" + instance, out first);

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            public nint ExitStatus, PebAddress, Affinity, BasePriority, ProcessId, ParentId;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(nint process, int informationClass,
            out ProcessInfo info, int size, out int written);
        [DllImport("kernel32.dll")]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
        [DllImport("kernel32.dll")]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

        internal override bool IsParent(int expected) =>
            NtQueryInformationProcess(-1, 0, out var info, Marshal.SizeOf<ProcessInfo>(), out _) == 0
            && info.ParentId == expected;

        internal override int ParentId(Process child) =>
            NtQueryInformationProcess(child.Handle, 0, out var info, Marshal.SizeOf<ProcessInfo>(), out _) == 0
                ? checked((int)info.ParentId) : 0;

        internal override int PeerId(PipeStream pipe) =>
            pipe is NamedPipeServerStream
                ? (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int client) ? client : 0)
                : (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int server) ? server : 0);

        internal override bool MatchesImage(int pid, string expected)
        {
            using var parent = Process.GetProcessById(pid);
            return string.Equals(parent.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class LinuxProcesses : ProcessPlatform
    {
        // .NET named pipes on Linux are AF_UNIX sockets. Check the kernel's
        // peer credentials before either side can send any session data.
        [StructLayout(LayoutKind.Sequential)]
        private struct Credentials { public int Pid; public uint Uid, Gid; }
        private const int SolSocket = 1, SoPeerCred = 17;

        [DllImport("libc")] private static extern uint geteuid();
        [DllImport("libc")] private static extern int getppid();
        [DllImport("libc")] private static extern int getsockopt(SafePipeHandle socket,
            int level, int option, out Credentials credentials, ref uint length);

        internal override string Instance(string profile) => $"BoostSSH.{geteuid()}.{profile}";
        // A menu launcher and a terminal may have different POSIX session IDs
        // yet open the same user profile. Both must find the same supervisor.
        internal override Mutex ClaimInstance(string instance, out bool first) =>
            new(true, instance, new NamedWaitHandleOptions
            {
                CurrentUserOnly = true, CurrentSessionOnly = false
            }, out first);
        internal override bool IsParent(int expected) => getppid() == expected;

        internal override int ParentId(Process child)
        {
            // The process name between parentheses may itself contain spaces or ')'.
            string stat = File.ReadAllText($"/proc/{child.Id}/stat");
            int index = stat.LastIndexOf(')');
            if (index < 0 || index + 4 >= stat.Length) return 0;
            var fields = stat.AsSpan(index + 4);
            int end = fields.IndexOf(' ');
            return end > 0 && int.TryParse(fields[..end], out int parent) ? parent : 0;
        }

        internal override int PeerId(PipeStream pipe)
        {
            uint size = (uint)Marshal.SizeOf<Credentials>(), length = size;
            return getsockopt(pipe.SafePipeHandle, SolSocket, SoPeerCred, out var peer, ref length) == 0
                && length == size && peer.Uid == geteuid() ? peer.Pid : 0;
        }

        internal override bool MatchesImage(int pid, string expected) =>
            File.ResolveLinkTarget($"/proc/{pid}/exe", false)?.FullName == expected;
    }
}
