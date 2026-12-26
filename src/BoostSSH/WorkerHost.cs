using System.Runtime.InteropServices;

namespace BoostSSH;

/// <summary>Entry point for the packaged worker. The managed build also compiles this code for testing.</summary>
internal static class WorkerHost
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint ExitStatus, PebAddress, Affinity, BasePriority, ProcessId, ParentId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int informationClass,
        out ProcessInfo info, int size, out int written);

    // The worker is a different image to the supervisor. Require the server of the
    // private pipe to be our actual launch parent in addition to checking its image path.
    internal static bool IsParent(int expected) =>
        NtQueryInformationProcess(-1, 0, out var info, Marshal.SizeOf<ProcessInfo>(), out _) == 0
        && info.ParentId == expected;

    public static int Main(string[] args)
    {
        if (args is not ["--worker", var pipe, var pid, var launcher]
            || !int.TryParse(pid, out int parent) || !Path.IsPathFullyQualified(launcher)) return 1;
        try
        {
            using var link = Link.Connect(pipe, parent, launcher);
            return Worker.Run(link, Paths.Root).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Paths.Log(ex);
            return 1;
        }
    }
}
