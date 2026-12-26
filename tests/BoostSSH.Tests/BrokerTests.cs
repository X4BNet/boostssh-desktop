using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class BrokerTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static SyncedIdentity Identity() => AgentCodecTests.Identity with { Id = Id() };
    private static Packet Challenge(Guid id, SyncedConnection target, int hop = 0, string key = "synthetic")
        => new(Op.AskHost, id, target.Host, JsonSerializer.SerializeToUtf8Bytes(new[] { "ssh-ed25519", key, "SHA256:synthetic" }),
            target.Port, hop, Request: Guid.NewGuid());
    private static Packet Approve(Packet host) => new(Op.Answer, host.Id, "once", Request: host.Request);

    private sealed class Clock : TimeProvider
    {
        public long Time;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Time;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ProfileFixture data = new();
        private readonly PipePair pipe = new();
        public readonly BrokerChannel Client;
        public readonly CredentialBroker Broker;
        public readonly Profiles Window;
        public readonly Account Account;
        public readonly Clock Clock = new();
        public bool Accept = true;
        public object? Answer;
        public int Asks;
        public string Folder => data.Folder;
        public Fixture()
        {
            Broker = new(data.Store, Clock) { Confirm = _ => Accept };
            Broker.Attach(new(pipe.A));
            Client = new(pipe.B);
            Client.Listen((_, _) => { Asks++; return Task.FromResult(Answer); });
            Window = new(Client);
            Account = new(Window) { AutoSchedule = false };
            Account.RefreshBroker();
        }

        public SyncedConnection Save(SyncedIdentity login, string? via = null)
        {
            var target = new SyncedConnection(Id(), "Test", Id() + ".invalid", IdentityId: login.Id, ViaId: via);
            Account.Edit(s => { s.Upsert(login); s.Upsert(target); });
            return Account.State.Connections.Single(c => c.Id == target.Id);
        }

        public Packet Ticket(SyncedConnection target, string? team = null)
        {
            var id = Guid.NewGuid();
            var token = Client.Call<string>("issue", new LoginRequest(id, target, Account.Revision, Collection: team));
            return new(Op.Open, id, token);
        }

        public void Dispose()
        {
            Account.Dispose();
            Window.Dispose();
            Client.Dispose();
            Broker.Dispose();
            pipe.Dispose();
            data.Dispose();
        }
    }

    [Fact]
    public async Task SeparateControlPipeValidatesPeersAndMultiplexesCallbacks()
    {
        using var pair = new PipePair();
        using var self = Process.GetCurrentProcess();
        var host = BrokerChannel.Host(pair.A, self, Ct);
        using var client = BrokerChannel.Connect(pair.B, self.Id);
        using var server = await host;
        client.Listen((_, value) => Task.FromResult<object?>(value.GetInt32() + 1));
        server.Listen(async (op, value) => op == "echo" ? await server.Request<int>("nested", value) : throw new FormatException("invalid"));
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => client.Request<int>("echo", i)));
        Assert.Equal(Enumerable.Range(1, 10), results);
        Assert.Equal("invalid", (await Assert.ThrowsAsync<InvalidOperationException>(() => client.Request<string>("bad", token: Ct))).Message);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.Request<bool>("echo", new string('a', Link.Limit), Ct));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Request<int>("echo", 1, cancelled.Token));
        await pair.A.Send(new(Op.Ready), Ct);
        Assert.Throws<InvalidDataException>(() => BrokerChannel.Connect(pair.B, self.Id));
        client.Dispose();
        await Task.Delay(Timeout.InfiniteTimeSpan, server.Closed).ContinueWith(_ => true, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public void EditorRoundTripHidesSavedValuesAndRestrictsStorage()
    {
        using var f = new Fixture();
        var login = Identity() with { Passphrase = "fixture-phrase" };
        var host = f.Save(login);
        var raw = Encoding.UTF8.GetString(f.Broker.View().Data);
        Assert.DoesNotContain(login.Password, raw);
        Assert.DoesNotContain("PRIVATE KEY", raw);
        Assert.DoesNotContain(login.Passphrase, raw);
        var shown = Assert.Single(f.Account.State.Identities);
        Assert.StartsWith(SyncState.Saved, shown.Password);
        Assert.StartsWith(SyncState.Saved, shown.PrivateKey);
        Assert.StartsWith(SyncState.Saved, shown.Passphrase);
        f.Account.Edit(s => s.Upsert(shown with { Name = "Edited" }));
        var stored = Assert.Single(f.Broker.Account.State.Identities);
        Assert.Equal(login with { Name = "Edited" }, stored);
        Assert.Throws<InvalidOperationException>(() => f.Account.Edit(s => s.Upsert(shown)));
        var refreshed = Assert.Single(f.Account.State.Identities);
        f.Account.Edit(s => s.Upsert(refreshed with { Password = "new-password", PrivateKey = "", Passphrase = "" }));
        Assert.Equal(stored with { Password = "new-password", PrivateKey = "", Passphrase = "" },
            Assert.Single(f.Broker.Account.State.Identities));
        Assert.Throws<InvalidOperationException>(() => f.Window.Get<byte[]>("vault"));
        Assert.Throws<InvalidOperationException>(() => f.Window.Remove("ssh-agent"));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("agent.sign"));
        f.Window.Set("options", new Preferences(PqOnly: true));
        Assert.True(f.Window.Get<Preferences>("options")!.PqOnly);
        Assert.True(f.Broker.Redeem(f.Ticket(host)).Start!.PqOnly);
        f.Window.Remove("options");
        Assert.Null(f.Window.Get<Preferences>("options"));
    }

    [Fact]
    public void EditsAreAtomicAndDoNotChangeRevisionForAnEmptyBatch()
    {
        using var f = new Fixture();
        var host = f.Save(Identity());
        var rev = f.Account.Revision;
        f.Account.Edit(_ => { });
        Assert.Equal(rev, f.Account.Revision);
        var forward = new SyncedForward(Id(), "Preview", host.Id, "localhost", 8020, 1234);
        f.Account.Edit(s =>
        {
            s.Upsert(new SyncedGroup(Id(), "Test"));
            s.Upsert(new SyncedSnippet(Id(), "Check", "date"));
            s.Upsert(forward);
        });
        Assert.Single(f.Account.State.Groups);
        Assert.Single(f.Account.State.Snippets);
        Assert.Single(f.Account.State.Forwards);
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<AccountView>("edit", new EditBatch(rev, [])));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<AccountView>("edit", new EditBatch(f.Account.Revision,
            [WindowEdit.Capture(new RecordRemoval("connection", host.Id)), WindowEdit.Capture(7)])));
        Assert.Single(f.Broker.Account.State.Connections);
        f.Account.Edit(s => { s.DeleteForward(forward.Id); s.DeleteConnection(host.Id); });
        Assert.Empty(f.Account.State.Forwards);
        Assert.Empty(f.Account.State.Connections);
    }

    [Fact]
    public async Task TicketIsSingleUseBoundToSessionRevisionAndThirtySeconds()
    {
        using var f = new Fixture();
        var host = f.Save(Identity());
        Packet spend = f.Ticket(host);
        Assert.Equal(64, spend.Text!.Length);
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(spend with { Id = Guid.NewGuid() }));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(spend));
        spend = f.Ticket(host);
        f.Clock.Time = 30;
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(spend));
        spend = f.Ticket(host);
        f.Account.Edit(s => s.Upsert(new SyncedGroup(Id(), "Changed")));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(spend));
        Assert.Throws<InvalidDataException>(() => f.Broker.Issue(new(Guid.Empty, host, f.Account.Revision)));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(f.Ticket(host with { Host = "different.invalid" })));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(f.Ticket(host with { Id = Id() })));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(f.Ticket(host, Id())));
        spend = f.Ticket(host);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
        {
            try { return f.Broker.Redeem(spend); }
            catch (InvalidOperationException) { return null; }
        }, Ct)));
        var result = Assert.Single(attempts.OfType<Packet>());
        Assert.Null(result.Start!.PrivateKey);
        Assert.Null(result.Start.KeyFile);
        Assert.True(result.Start.LoginAgent);
        Assert.False(result.Start.ForwardAgent);
        Assert.True(f.Broker.PermitWorker(result.Id));
        f.Broker.End(result.Id);
        Assert.False(f.Broker.PermitWorker(result.Id));
        Assert.False(f.Broker.DesktopReply(Approve(Challenge(result.Id, host))));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(spend));
        var quick = f.Broker.Redeem(f.Ticket(new(Id(), "Quick", "quick.invalid", Username: "test")));
        Assert.False(quick.Start!.LoginAgent);
    }

    [Fact]
    public void LockRevokesSessionsAndTicketsAndPinMaterialNeverReturns()
    {
        using var f = new Fixture();
        var host = f.Save(Identity());
        var id = f.Broker.Redeem(f.Ticket(host)).Id;
        var unused = f.Ticket(host);
        f.Window.Set("pin", LockCode.Create("123456"));
        f.Client.Call<bool>("lock");
        var blank = f.Window.Get<LockCode>("pin")!;
        Assert.Empty(blank.Salt);
        Assert.Empty(blank.Hash);
        Assert.False(f.Broker.PermitWorker(id));
        Assert.Throws<InvalidOperationException>(() => f.Account.RefreshBroker());
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(unused));
        Assert.Throws<InvalidOperationException>(() => f.Ticket(host));
        Assert.False(f.Client.Call<bool>("unlock", "0000"));
        Assert.True(f.Client.Call<bool>("unlock", "123456"));
        Assert.Throws<InvalidOperationException>(() => f.Window.Remove("pin"));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(unused));
        Assert.False(f.Broker.PermitWorker(id));
        Assert.True(f.Client.Call<bool>("unlock", "123456"));
        f.Window.Remove("pin");
        Assert.Null(f.Window.Get<LockCode>("pin"));
        f.Account.RefreshBroker();
    }

    [Fact]
    public async Task HostTrustAndCredentialsAreIsolatedByHopAndConsumedOnce()
    {
        using var f = new Fixture();
        using var worker = new PipePair();
        var login = Identity();
        var jump = f.Save(login with { Password = "jump-only" });
        var destination = f.Save(Identity(), jump.Id);
        var start = f.Broker.Redeem(f.Ticket(destination));
        var id = start.Id;
        var spec = Assert.Single(start.Start!.JumpHosts!);
        Assert.True(spec.LoginAgent);
        Assert.Null(spec.PrivateKey);
        var password = new Packet(Op.Password, id, Request: Guid.NewGuid());
        async Task<string?> PrivateAnswer(Packet prompt)
        {
            Assert.True(await f.Broker.HandleWorker(worker.A, prompt));
            var reply = await worker.B.Read(Ct);
            Assert.Equal(prompt.Request, reply.Request);
            return reply.Text;
        }
        Assert.Null(await PrivateAnswer(password));
        var ask = Challenge(id, jump, 1);
        Assert.Null(await PrivateAnswer(ask with { A = 5533 }));
        Assert.Null(await PrivateAnswer(ask with { B = -1 }));
        Assert.False(await f.Broker.HandleWorker(worker.A, ask));
        Assert.True(f.Broker.DesktopReply(Approve(ask)));
        Assert.Null(await PrivateAnswer(password));
        Assert.Equal("jump-only", await PrivateAnswer(password with { B = 1 }));
        Assert.Null(await PrivateAnswer(password with { B = 1 }));
        var final = Challenge(id, destination);
        Assert.False(await f.Broker.HandleWorker(worker.A, final));
        Assert.True(f.Broker.DesktopReply(Approve(final)));
        Assert.Equal(login.Password, await PrivateAnswer(password));
        Assert.Null(await PrivateAnswer(password));
        Assert.False(await f.Broker.HandleWorker(worker.A, new(Op.Ready, id)));
        Assert.Null(await PrivateAnswer(password));
        Assert.Null(await PrivateAnswer(final));
        f.Broker.End(id);
        Assert.False(await f.Broker.HandleWorker(worker.A, password));
    }

    [Fact]
    public async Task KeyLoginAndForwardedKeysHaveIndependentPermissions()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        using var worker = new PipePair();
        var key = Identity();
        var target = f.Save(key);
        var choice = new ForwardChoice(AgentMode.Selected, [key.Id]);
        var grant = ForwardGrant.Bind(target, choice);
        AgentPicker Picker() => f.Client.Call<AgentPicker>("forward.get", new RequestForwarding(target.Id));
        Assert.Equal(AgentMode.Off, Picker().Choice.Mode);
        Assert.StartsWith("SHA256:", Assert.Single(Picker().Keys).Fingerprint);
        f.Accept = false;
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save", grant));
        f.Accept = true;
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save", grant with { Host = "other.invalid" }));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save", grant with { Choice = new(AgentMode.Selected, [Id()]) }));
        Assert.True(f.Client.Call<bool>("forward.save", grant));
        Assert.Equal(AgentMode.Selected, Picker().Choice.Mode);
        var start = f.Broker.Redeem(f.Ticket(target));
        Assert.True(start.Start!.ForwardAgent);
        async Task<byte[]> Request(Op kind, byte[] data)
        {
            var request = new Packet(kind, start.Id, Data: data, Request: Guid.NewGuid());
            Assert.True(await f.Broker.HandleWorker(worker.A, request));
            var reply = await worker.B.Read(Ct);
            Assert.Equal(Op.AgentResponse, reply.Kind);
            Assert.Equal(request.Request, reply.Request);
            return reply.Data!;
        }
        Assert.Equal(5, (await Request(Op.AgentLogin, [11]))[0]);
        Assert.Equal(5, (await Request(Op.AgentForward, [11]))[0]);
        var host = Challenge(start.Id, target);
        Assert.False(await f.Broker.HandleWorker(worker.A, host));
        Assert.True(f.Broker.DesktopReply(Approve(host)));
        Assert.Equal(12, (await Request(Op.AgentLogin, [11]))[0]);
        Assert.Equal(5, (await Request(Op.AgentLogin, [11]))[0]);
        Assert.Equal(5, (await Request(Op.AgentLogin, [13]))[0]);
        Assert.Equal(5, (await Request(Op.AgentLogin, [13]))[0]);
        Assert.Equal(5, (await Request(Op.AgentLogin, []))[0]);
        Assert.False(await f.Broker.HandleWorker(worker.A, new(Op.Ready, start.Id)));
        Assert.Equal(5, (await Request(Op.AgentLogin, [11]))[0]);
        Assert.Equal(12, (await Request(Op.AgentForward, [11]))[0]);
        f.Client.Call<bool>("forward.save", grant with { Choice = ForwardChoice.Off });
        Assert.Equal(AgentMode.Off, Picker().Choice.Mode);
        Assert.Equal(new byte[] { 12, 0, 0, 0, 0 }, await Request(Op.AgentForward, [11]));
        f.Client.Call<bool>("forward.save", grant with { Choice = new(AgentMode.All, []) });
        f.Account.Edit(s => s.Upsert(target with { Host = "moved.invalid" }));
        Assert.Equal(AgentMode.Off, Picker().Choice.Mode);
        Assert.Equal(5, (await Request(Op.AgentForward, [11]))[0]);
    }

    [Fact]
    public async Task LocalAgentRequiresExplicitEnrollmentAndRechecksVersions()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var key = Identity();
        f.Save(key);
        var next = new AgentSettings(true, false, [key.Id], [], new(AgentCallerMode.Off));
        Assert.False(f.Client.Call<AgentSettings>("agent.get").Windows);
        var enrolled = Assert.Single(f.Client.Call<AgentIdentity[]>("agent.keys"));
        next = next with { Versions = new() { [key.Id] = enrolled.Version } };
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("shell"));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("wsl.install"));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<AgentSettings>("agent.save", next with { Wsl = true, Policy = new(TrustedOnly: true) }));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<AgentSettings>("agent.save", next with { Keys = [Id()] }));
        f.Accept = false;
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<AgentSettings>("agent.save", next));
        f.Accept = true;
        var enabled = f.Client.Call<AgentSettings>("agent.save", next);
        Assert.True(enabled.Windows);
        Assert.NotEmpty(enabled.Versions![key.Id]);
        using var pipe = new NamedPipeClientStream(".", AgentEndpoint.PipeName(false), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, Ct);
        async Task<byte[]> Send(byte op)
        {
            await AgentEndpoint.Write(pipe, [op], Ct);
            return await AgentEndpoint.Read(pipe, AgentCodec.Limit, Ct);
        }
        Assert.Equal(5, (await Send(17))[0]);
        Assert.Equal(12, (await Send(11))[0]);
        var prompt = f.Client.Call<AgentSettings>("agent.save", enabled with { Policy = new() });
        f.Answer = new AgentCallerAnswer();
        Assert.Equal(5, (await Send(11))[0]);
        Assert.Equal(1, f.Asks);
        var final = f.Client.Call<AgentSettings>("agent.save", next with { Revision = prompt.Revision });
        f.Account.Edit(s => s.Upsert(key with { Name = "Changed" }));
        Assert.Equal(new byte[] { 12, 0, 0, 0, 0 }, await Send(11));
        Assert.False(f.Client.Call<AgentSettings>("agent.save", AgentSettings.Default with { Revision = final.Revision }).Windows);
    }
}
