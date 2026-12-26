using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Avalonia;

[assembly: SupportedOSPlatform("windows")]
[assembly: InternalsVisibleTo("BoostSSH.Tests")]

namespace BoostSSH;

internal static class Program
{
    private static string Instance =>
        $"BoostSSH.{Process.GetCurrentProcess().SessionId}.{WindowsIdentity.GetCurrent().User}.{Paths.ProfileId}";

    [STAThread]
    public static int Main(string[] args)
    {
        // Enter the offline viewer before touching Windows identity, the
        // supervisor or a profile. Linux has no DPAPI-backed profile store.
        if (OperatingSystem.IsLinux()) return LinuxPreview.Run(args);
        try
        {
            if (args is ["--worker" or "--desktop", var pipe, var pid] && int.TryParse(pid, out int parent))
            {
                using var link = Link.Connect(pipe, parent);
                return args[0] == "--worker"
                    ? Worker.Run(link, Paths.Root).GetAwaiter().GetResult()
                    : Desktop(link);
            }
            // Named mutex ownership is thread-affine. Keep it on this startup thread.
            using var instance = new Mutex(true, @"Local\" + Instance, out bool first);
            if (!first)
            {
                using var open = new NamedPipeClientStream(".", Instance, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                // The supervisor treats connecting as the launch request. It
                // may already have closed the pipe by the time Connect returns.
                open.Connect(5000);
                return 0;
            }
            try { return new Supervisor(Instance).Run().GetAwaiter().GetResult(); }
            finally { instance.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            Paths.Log(ex);
            return 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Desktop(Link link)
    {
        App.Hub = link;
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
    }
}
