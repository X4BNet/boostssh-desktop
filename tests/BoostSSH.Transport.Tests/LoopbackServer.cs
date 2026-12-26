using System.Diagnostics;
using System.Text.Json;

namespace BoostSSH.Transport.Tests;

internal sealed class LoopbackServer : IDisposable
{
    public sealed record Endpoint(int Port, string HostKey, string PrivateKey);
    private readonly Process process;

    private LoopbackServer(Process process) => this.process = process;
    public Endpoint Peer { get; private set; } = null!;

    public static async Task<LoopbackServer> StartAsync(string mode = "password")
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "loopback.py"), mode }
        };
        var server = new LoopbackServer(Process.Start(start)!);
        try
        {
            var line = await server.process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (line == null) throw new Exception("Could not start SSH fixture. " + await server.process.StandardError.ReadToEndAsync());
            server.Peer = JsonSerializer.Deserialize<Endpoint>(line, JsonSerializerOptions.Web)!;
            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public SshOptions Options() => new("127.0.0.1", Peer.Port, "test") { Timeout = TimeSpan.FromSeconds(8) };

    public Task WaitForStalledSftpAsync(CancellationToken token) => ExpectAsync("sftp-stalled", token);

    public async Task ExpectAsync(string message, CancellationToken token) =>
        Assert.Equal(message, await process.StandardOutput.ReadLineAsync(token));

    public void Disconnect()
    {
        if (!process.HasExited)
        {
            process.Kill();
            process.WaitForExit(5000);
        }
    }

    public void Dispose()
    {
        Disconnect();
        process.Dispose();
    }
}
