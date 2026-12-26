using System.IO.Pipes;
using System.Runtime.CompilerServices;
using Avalonia;

[assembly: InternalsVisibleTo("BoostSSH.Tests")]

namespace BoostSSH;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--worker" or "--desktop", var pipe, var pid] && int.TryParse(pid, out int parent))
            {
                using var link = Link.Connect(pipe, parent);
                return args[0] == "--worker"
                    ? Worker.Run(link, Paths.Root).GetAwaiter().GetResult()
                    : Desktop(link);
            }
            if (OperatingSystem.IsLinux())
            {
                if (args is ["--help"])
                {
                    Console.WriteLine("Usage: BoostSSH [--viewer]\nStart the desktop, or open the offline capture viewer.");
                    return 0;
                }
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
                {
                    Console.Error.WriteLine("BoostSSH requires an X11 display or XWayland.");
                    return 1;
                }
                if (args is ["--viewer" or "--smoke-test"])
                    return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
                if (args.Length != 0) return 2;
            }
            Paths.EnsureProfile();
            var platform = ProcessPlatform.Current;
            var name = platform.Instance(Paths.ProfileId);
            // Named mutex ownership is thread-affine. Keep it on this startup thread.
            using var instance = new Mutex(true, platform.MutexName(name), out bool first);
            if (!first)
            {
                using var open = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                // The supervisor treats connecting as the launch request. It
                // may already have closed the pipe by the time Connect returns.
                open.Connect(5000);
                return 0;
            }
            try { return new Supervisor(name).Run().GetAwaiter().GetResult(); }
            finally { instance.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            Paths.Log(ex);
            if (OperatingSystem.IsLinux()) Console.Error.WriteLine($"BoostSSH could not start ({ex.GetType().Name}).");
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
