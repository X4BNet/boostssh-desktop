using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

/// <summary>Each user-approved PowerShell launch gets a fresh, unnamed Windows
/// job. Membership, never the endpoint string or a shell name, establishes trust.
/// No breakaway flags. Close only our handles when trust is revoked.</summary>
internal sealed class TrustedShells : IDisposable
{
    private readonly List<SafeFileHandle> jobs = [];
    private readonly Lock gate = new();
    private bool disposed;

    public void Launch(string pipeName) => Start(pipeName, true).Dispose();

    internal static string EnvironmentBlock(string pipeName)
    {
        const string prefix = @"\\.\pipe\";
        if (pipeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) pipeName = pipeName[prefix.Length..];
        if (string.IsNullOrWhiteSpace(pipeName) || pipeName.IndexOfAny(['\\', '/', '\0']) != -1)
            throw new ArgumentException("The SSH agent needs a local pipe.", nameof(pipeName));
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
        {
            string name = (string)pair.Key;
            if (!name.StartsWith("BOOSTSSH_", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("SSH_AGENT_", StringComparison.OrdinalIgnoreCase))
                variables[name] = (string)pair.Value!;
        }
        variables["SSH_AUTH_SOCK"] = prefix + pipeName;
        return string.Join('\0', variables.Select(p => $"{p.Key}={p.Value}")) + "\0\0";
    }

    internal SafeProcessHandle Start(string pipeName, bool newConsole)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            jobs.RemoveAll(job =>
            {
                if (!QueryInformationJobObject(job, 1, out var info, Marshal.SizeOf<Accounting>(), 0)
                    || info.Active != 0) return false;
                job.Dispose();
                return true;
            });
            if (jobs.Count >= 64) throw new InvalidOperationException("Close a trusted shell before starting another.");

            var job = CreateJobObject(0, null);
            if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
                var command = new StringBuilder($"\"{shell}\" -NoLogo -NoProfile");
                const int suspended = 4, unicodeEnvironment = 1024, createConsole = 16, noWindow = 0x08000000;
                if (!CreateProcess(shell, command, 0, 0, false, suspended | unicodeEnvironment |
                    (newConsole ? createConsole : noWindow), EnvironmentBlock(pipeName),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ref startup, out var child))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var process = new SafeProcessHandle(child.Process, true);
                using var thread = new SafeFileHandle(child.Thread, true);
                // The first user-mode instruction runs only after assignment.
                if (!AssignProcessToJobObject(job, process) || ResumeThread(thread) == uint.MaxValue)
                {
                    int error = Marshal.GetLastWin32Error();
                    TerminateProcess(process, 1);
                    process.Dispose();
                    throw new Win32Exception(error);
                }
                jobs.Add(job);
                return process;
            }
            catch { job.Dispose(); throw; }
        }
    }

    public bool Contains(SafeProcessHandle process)
    {
        lock (gate) return jobs.Any(job => IsProcessInJob(process, job, out bool inJob) && inJob);
    }

    public void Revoke()
    {
        lock (gate)
        {
            foreach (var job in jobs) job.Dispose();
            jobs.Clear();
        }
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; Revoke(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint Faults, Total, Active, Terminated;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, XCount, YCount, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint Reserved2, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Child { public nint Process, Thread; public int Pid, Tid; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(nint security, string? name);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string file, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inherit, int flags, string environment, string directory,
        ref Startup startup, out Child child);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle process, uint exit);
    [DllImport("kernel32.dll")]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool inJob);
    [DllImport("kernel32.dll")]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int type, out Accounting info, int size, nint written);
}
