using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using BoostSSH.Launching;

[assembly: InternalsVisibleTo("BoostSSH.Tests")]

namespace BoostSSH;

internal static class Program
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(uint process);

    [STAThread]
    public static int Main(string[] args)
    {
        // MCP clients own the process and its standard streams. Never enter the
        // GUI, profile or normal instance-activation path for an adapter launch.
        if (args is ["--mcp", ..])
            return args.Length == 1 ? McpStdio.Run().GetAwaiter().GetResult() : 2;

        try
        {
            if (args is ["--kube-query", ..])
                return KubernetesBash.QueryAsync(args).GetAwaiter().GetResult();
            if (args is ["--wsl-agent", ..])
            {
                if (!OperatingSystem.IsWindows() || args.Length != 1) return 2;
                return AgentWsl.RelayAsync().GetAwaiter().GetResult();
            }
            // Internal child modes never enter the public command parser.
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
            if (args is ["--viewer" or "--smoke-test"])
                return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
            if (OperatingSystem.IsWindows() && args.Length != 0) _ = AttachConsole(uint.MaxValue);
            var parsed = CommandLine.Parse(args);
            // Help and parser errors must not create a profile or start a broker.
            if (parsed.Code != 0 || parsed.Request == null) return parsed.Code;
            if (OperatingSystem.IsLinux() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
            {
                if (args is ["--help"])
                {
                    Console.WriteLine("Usage: BoostSSH [--viewer | --mcp]\nStart the desktop, open the offline capture viewer or serve MCP over standard input and output.");
                    return 0;
                }
                if (args is ["--viewer" or "--smoke-test"])
                    return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
                if (args.Length != 0) return 2;
                Console.Error.WriteLine("BoostSSH requires an X11 display or XWayland.");
                return 1;
            }
            Paths.EnsureProfile();
            var platform = ProcessPlatform.Current;
            var name = platform.Instance(Paths.ProfileId);
            using var instance = platform.ClaimInstance(name, out bool first);
            if (!first)
            {
                using var open = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                open.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
                LaunchRequest.Write(open, parsed.Request, timeout.Token).GetAwaiter().GetResult();
                var ack = new byte[1];
                open.ReadExactlyAsync(ack, timeout.Token).AsTask().GetAwaiter().GetResult();
                return ack[0] == 1 ? 0 : 1;
            }
            try
            {
                using var broker = BrokerConfirmation.Open(() => new Profiles(Paths.Root));
                if (broker == null) return 1;
                return new Supervisor(name, broker).Run(parsed.Request).GetAwaiter().GetResult();
            }
            finally { instance.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            Paths.Log(ex);
            Console.Error.WriteLine($"BoostSSH could not start ({ex.GetType().Name}).");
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
