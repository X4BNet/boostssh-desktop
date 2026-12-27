using Microsoft.CommandPalette.Extensions;
using Shmuelie.WinRTServer;
using Shmuelie.WinRTServer.CsWinRT;

namespace BoostSSH.CommandPalette;

internal static class Program
{
    [MTAThread]
    public static int Main(string[] args)
    {
        bool packaged = args is ["-RegisterProcessAsComServer", "--packaged"];
        if (!packaged && args is not ["-RegisterProcessAsComServer"]) return 2;
        using var disposed = new ManualResetEvent(false);
        var server = new ComServer();
        if (packaged)
        {
            var extension = new PackagedExtension(disposed);
            server.RegisterClass<PackagedExtension, IExtension>(() => extension);
        }
        else
        {
            var extension = new Extension(disposed);
            server.RegisterClass<Extension, IExtension>(() => extension);
        }
        server.Start();
        try { disposed.WaitOne(); }
        finally { server.Stop(); server.UnsafeDispose(); }
        return 0;
    }
}
