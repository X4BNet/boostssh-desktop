using System.IO.Pipes;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;

[assembly: AvaloniaTestApplication(typeof(BoostSSH.Tests.Headless))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace BoostSSH.Tests;

public static class Headless
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void IsolateProfile()
    {
        // Existing UI assertions use English unless a test selects another culture.
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        Environment.SetEnvironmentVariable("BOOSTSSH_DATA_DIR",
            Path.Combine(Path.GetTempPath(), "BoostSSH.Tests-" + Guid.NewGuid().ToString("N")));
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

internal sealed class ProfileFixture : IDisposable
{
    public readonly string Folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    public readonly Profiles Store;
    public ProfileFixture() => Store = new Profiles(Folder);
    public void Dispose()
    {
        Store.Dispose();
        Directory.Delete(Folder, true);
    }
}

internal sealed class PipePair : IDisposable
{
    public Link A { get; }
    public Link B { get; }
    public PipePair()
    {
        string name = Guid.NewGuid().ToString();
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var wait = server.WaitForConnectionAsync();
        client.Connect(3000);
        wait.GetAwaiter().GetResult();
        A = new Link(server);
        B = new Link(client);
    }

    public void Dispose() { A.Dispose(); B.Dispose(); }
}
