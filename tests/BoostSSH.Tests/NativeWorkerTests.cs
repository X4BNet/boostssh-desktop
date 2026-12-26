using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using BoostSSH.Sync;
using BoostSSH.Terminal;
using BoostSSH.Transport.Tests;

namespace BoostSSH.Tests;

public sealed class NativeWorkerTests
{
    [Theory]
    [InlineData("password")]
    [InlineData("agent-login")]
    [InlineData("agent")]
    public async Task PublishedWorkerHandlesHostTrustShellAndFiles(string mode)
    {
        string? worker = Environment.GetEnvironmentVariable("BOOSTSSH_TEST_NATIVE_WORKER");
        Assert.SkipUnless(!string.IsNullOrEmpty(worker), "Publish the x64 worker and set BOOSTSSH_TEST_NATIVE_WORKER.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        using var profile = new ProfileFixture();
        if (mode == "agent" && !OperatingSystem.IsWindows()) return;
        using var fixture = await LoopbackServer.StartAsync(mode);
        using var broker = new CredentialBroker(profile.Store) { Confirm = _ => true };
        var identity = new SyncedIdentity(Guid.NewGuid().ToString(), "Temporary", "test", "test-päss",
            mode == "password" ? "" : fixture.Peer.PrivateKey);
        var host = new SyncedConnection(Guid.NewGuid().ToString(), "Fixture", "127.0.0.1", fixture.Peer.Port, "test",
            IdentityId: mode == "agent" ? null : identity.Id);
        broker.Account.Edit(s => { s.Upsert(identity); s.Upsert(host); });
        host = broker.Account.State.Connections.Single();
        if (mode == "agent")
        {
            // The outer server accepts only a password. The inner connection must
            // authenticate through a forwarded key that was not used for login.
            var grant = ForwardGrant.Bind(host, new(AgentMode.Selected, [identity.Id]));
            await broker.Invoke("forward.save", JsonSerializer.SerializeToElement(grant));
        }
        Guid id = Guid.NewGuid();
        string ticket = broker.Issue(new(id, host, broker.View().Revision));
        var start = broker.Redeem(new(Op.Open, id, ticket));
        Assert.Null(start.Start!.PrivateKey);
        Assert.Equal(mode == "agent-login", start.Start.LoginAgent);
        Assert.Equal(mode == "agent", start.Start.ForwardAgent);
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
            await link.Send(start, ct);
            bool trusted = false, loggedIn = false, ready = false;
            Guid listing = Guid.NewGuid();
            while (true)
            {
                var message = (await link.Read(ct)) with { Id = id };
                if (await broker.HandleWorker(link, message))
                {
                    if (message.Kind is Op.Password or Op.AgentLogin)
                    {
                        Assert.True(trusted);
                        loggedIn = true;
                    }
                    continue;
                }
                switch (message.Kind)
                {
                    case Op.AskHost:
                        Assert.Equal(fixture.Peer.HostKey, JsonSerializer.Deserialize<string[]>(message.Data!)![1]);
                        trusted = true;
                        var answer = new Packet(Op.Answer, id, "once", Request: message.Request);
                        Assert.True(broker.DesktopReply(answer));
                        await link.Send(answer, ct);
                        break;
                    case Op.Password:
                        Assert.Equal("agent", mode);
                        Assert.True(trusted);
                        loggedIn = true;
                        await link.Send(new(Op.Answer, Text:"test-päss", Request:message.Request), ct);
                        break;
                    case Op.Ready:
                        Assert.True(loggedIn);
                        ready = true;
                        await link.Send(new(Op.Input, Data:mode == "agent" ? "agent-login"u8.ToArray() : "worker-echo"u8.ToArray()), ct);
                        break;
                    case Op.Frame:
                        var frame = JsonSerializer.Deserialize<TerminalSnapshot>(message.Data!);
                        await link.Send(new(Op.Drawn), ct);
                        if (ready && frame!.VisibleText().Contains(mode == "agent" ? "authenticated" : "worker-echo"))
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
