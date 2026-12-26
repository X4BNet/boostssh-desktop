using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using BoostSSH.Terminal;
using BoostSSH.Transport.Tests;

namespace BoostSSH.Tests;

public sealed class NativeWorkerTests
{
    [Fact]
    public async Task PublishedWorkerHandlesHostTrustShellAndFiles()
    {
        string? worker = Environment.GetEnvironmentVariable("BOOSTSSH_TEST_NATIVE_WORKER");
        Assert.SkipUnless(!string.IsNullOrEmpty(worker), "Publish the x64 worker and set BOOSTSSH_TEST_NATIVE_WORKER.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        using var profile = new ProfileFixture();
        using var fixture = await LoopbackServer.StartAsync();
        string name = "BoostSSH.Test." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var waiting = server.WaitForConnectionAsync(ct);
        var info = new ProcessStartInfo(worker!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--worker", name, Environment.ProcessId.ToString(), Environment.ProcessPath! }
        };
        info.Environment["BOOSTSSH_DATA_DIR"] = profile.Folder;
        using var child = Process.Start(info)!;
        try
        {
            var exit = child.WaitForExitAsync(ct);
            Assert.Same(waiting, await Task.WhenAny(waiting, exit));
            await waiting;
            Assert.True(ProcessPlatform.Current.IsPeer(server, child.Id));
            using var link = new Link(server);
            await link.Send(new(Op.Open, Start:new("127.0.0.1", fixture.Peer.Port, "test", "ssh")), ct);
            bool trusted = false, loggedIn = false, ready = false;
            Guid listing = Guid.NewGuid();
            while (true)
            {
                var message = await link.Read(ct);
                switch (message.Kind)
                {
                    case Op.AskHost:
                        Assert.Equal(fixture.Peer.HostKey, JsonSerializer.Deserialize<string[]>(message.Data!)![1]);
                        trusted = true;
                        await link.Send(new(Op.Answer, Text:"once", Request:message.Request), ct);
                        break;
                    case Op.Password:
                        Assert.True(trusted);
                        loggedIn = true;
                        await link.Send(new(Op.Answer, Text:"test-päss", Request:message.Request), ct);
                        break;
                    case Op.Ready:
                        Assert.True(loggedIn);
                        ready = true;
                        await link.Send(new(Op.Input, Data:"worker-echo"u8.ToArray()), ct);
                        break;
                    case Op.Frame:
                        var frame = JsonSerializer.Deserialize<TerminalSnapshot>(message.Data!);
                        await link.Send(new(Op.Drawn), ct);
                        if (ready && frame!.VisibleText().Contains("worker-echo"))
                        {
                            ready = false;
                            await link.Send(new(Op.Files, Text:".", Request:listing), ct);
                        }
                        break;
                    case Op.Result:
                        Assert.Equal(listing, message.Request);
                        Assert.Equal(0, message.A);
                        Assert.Contains(JsonSerializer.Deserialize<Transport.SshFileEntry[]>(message.Data!)!,
                            item => item.Name == "seed.txt");
                        await link.Send(new(Op.Close), ct);
                        await exit;
                        Assert.Equal(0, child.ExitCode);
                        return;
                    case Op.Fail: Assert.Fail(message.Text); break;
                }
            }
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree:true);
            await child.WaitForExitAsync(CancellationToken.None);
        }
    }
}
