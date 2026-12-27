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
        // MCP clients own the process and its standard streams. Never enter the
        // GUI, profile or normal instance-activation path for an adapter launch.
        if (args is ["--mcp", ..])
            return args.Length == 1 ? McpStdio.Run().GetAwaiter().GetResult() : 2;

        try
        {
            if (args is ["--wsl-agent", ..])
            {
                if (!OperatingSystem.IsWindows() || args.Length != 1) return 2;
                return AgentWsl.RelayAsync().GetAwaiter().GetResult();
            }
            // A malformed child launch must never activate a user's normal profile.
            if (args is ["--worker" or "--desktop" or "--confirm", ..])
            {
                if (args is not [_, var pipe, var pid] || !int.TryParse(pid, out int parent) || parent <= 0 ||
                    !pipe.StartsWith("BoostSSH.", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(pipe.AsSpan("BoostSSH.".Length), "N", out _)) return 2;
                using var link = Link.Connect(pipe, parent, Environment.ProcessPath!);
                return args[0] switch
                {
                    "--worker" => Worker.Run(link, Paths.Root).GetAwaiter().GetResult(),
                    "--confirm" => BrokerConfirmation.Run(link),
                    _ => Desktop(link, parent)
                };
            }
            if (OperatingSystem.IsLinux())
            {
                if (args is ["--help"])
                {
                    Console.WriteLine("Usage: BoostSSH [--viewer | --mcp]\nStart the desktop, open the offline capture viewer or serve MCP over standard input and output.");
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
            using var instance = platform.ClaimInstance(name, out bool first);
            if (!first)
            {
                using var open = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
                // The supervisor treats connecting as the launch request. A duplex
                // handle allows .NET to verify the server owner on Windows.
                open.Connect(5000);
                return 0;
            }
            try
            {
                using var broker = BrokerConfirmation.Open(() => new Profiles(Paths.Root));
                if (broker == null) return 1;
                return new Supervisor(name, broker).Run().GetAwaiter().GetResult();
            }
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
    private static int Desktop(Link link, int parent)
    {
        using var broker = BrokerChannel.Connect(link, parent);
        App.Control = broker;
        App.Hub = link;
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
    }
}
