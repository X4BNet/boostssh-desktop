using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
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
        public readonly List<string> Confirmations = [];
        public string Folder => data.Folder;
        public Fixture(Func<AgentOrigin, CancellationToken, Task<NativeAgent>>? connect = null)
        {
            Broker = new(data.Store, Clock)
            {
                Confirm = message => { Confirmations.Add(message); return Accept; },
                ConnectAgent = connect ?? NativeAgent.Connect
            };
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
    public void MalformedPrivateLaunchesDoNotActivateTheDesktop()
    {
        string name = "BoostSSH." + Guid.NewGuid().ToString("N");
        Assert.Equal(2, Program.Main(["--desktop"]));
        Assert.Equal(2, Program.Main(["--desktop", name, "no-pid"]));
        Assert.Equal(2, Program.Main(["--worker", name, "-1"]));
        Assert.Equal(2, Program.Main(["--worker", "unrelated", "1"]));
        Assert.Equal(2, Program.Main(["--desktop", "BoostSSH.Other", "1"]));
        Assert.Equal(2, Program.Main(["--wsl-agent", "invalid"]));
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(2, Program.Main(["--wsl-agent"]));
            Assert.Equal(0, Program.Main(["--help"]));
            Assert.Contains(Program.Main(["--unknown"]), new[] { 1, 2 });
        }
    }

    [Fact]
    public async Task ChildRoleChecksTheLaunchingProcessEvenWhenTheImageMatches()
    {
        string name = "BoostSSH." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var waiting = server.WaitForConnectionAsync(Ct);
        // Same process and same image, but not a parent/child relationship.
        var result = Task.Run(() => Program.Main(["--desktop", name, Environment.ProcessId.ToString()]), Ct);
        await waiting.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        Assert.Equal(1, await result.WaitAsync(TimeSpan.FromSeconds(4), Ct));
    }

    [Fact]
    public async Task ControlLossRevokesTicketsImmediatelyEvenBeforeWorkerExit()
    {
        using var f = new Fixture();
        var profile = f.Save(Identity());
        var first = f.Ticket(profile);
        var pending = f.Ticket(profile);
        f.Broker.Redeem(first);
        f.Client.Dispose();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        while (f.Broker.PermitWorker(first.Id)) await Task.Delay(10, limit.Token);
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(pending));
        using var newGeneration = new PipePair();
        f.Broker.Attach(new(newGeneration.A));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(pending));
        Assert.False(f.Broker.PermitWorker(first.Id));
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

    [Theory]
    [InlineData("password")]
    [InlineData("privatekey")]
    [InlineData("privatekeyPassword")]
    public void RetainedCredentialCopiesRequireApprovalBeforeBindingANewDestination(string field)
    {
        using var f = new Fixture();
        var original = Identity() with { Name = "Original saved login", Passphrase = "fixture-phrase" };
        var existing = f.Save(original);
        var shown = Assert.Single(f.Account.State.Identities);
        var copy = new SyncedIdentity(Id(), "Copy", original.Username,
            Password: field == "password" ? shown.Password : "",
            PrivateKey: field == "privatekey" ? shown.PrivateKey : "",
            Passphrase: field == "privatekeyPassword" ? shown.Passphrase : "");
        var target = new SyncedConnection(Id(), "New destination", "new.invalid", IdentityId: copy.Id);
        var edits = new EditBatch(f.Account.Revision, [WindowEdit.Capture(copy), WindowEdit.Capture(target)]);
        var before = f.Broker.Account.State.Export();
        Assert.Empty(f.Confirmations);
        f.Accept = false;
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<AccountView>("edit", edits));
        Assert.Equal(before, f.Broker.Account.State.Export());
        Assert.Equal(existing, Assert.Single(f.Broker.Account.State.Connections));
        var message = Assert.Single(f.Confirmations);
        Assert.Contains(original.Name, message);
        Assert.Contains(target.Host, message);

        f.Accept = true;
        f.Client.Call<AccountView>("edit", edits);
        var stored = f.Broker.Account.State.Identities.Single(i => i.Id == copy.Id);
        Assert.Equal(copy with
        {
            Password = field == "password" ? original.Password : "",
            PrivateKey = field == "privatekey" ? original.PrivateKey : "",
            Passphrase = field == "privatekeyPassword" ? original.Passphrase : ""
        }, stored);
        Assert.Equal(2, f.Confirmations.Count);
    }

    [Fact]
    public void SavedIdentityCopiesAndSameIdentityRetentionRemainAvailable()
    {
        using var f = new Fixture();
        var original = Identity() with { Passphrase = "fixture-phrase" };
        f.Save(original);
        var shown = Assert.Single(f.Account.State.Identities);
        var copy = shown with { Id = Id(), Name = "Copy" };
        f.Account.Edit(s => s.Upsert(copy));
        Assert.Equal(original with { Id = copy.Id, Name = copy.Name },
            f.Broker.Account.State.Identities.Single(i => i.Id == copy.Id));
        f.Account.Edit(s => s.Upsert(shown with { Name = "Renamed" }));
        Assert.Empty(f.Confirmations);

        f.Accept = false;
        var target = new SyncedConnection(Id(), "Copy destination", "copy.invalid", IdentityId: copy.Id);
        Assert.Throws<InvalidOperationException>(() => f.Account.Edit(s => s.Upsert(target)));
        Assert.Single(f.Confirmations);
        Assert.DoesNotContain(f.Broker.Account.State.Connections, c => c.Id == target.Id);
    }

    [Fact]
    public void IntermediateCopiesCannotHideTheSourceWhenFillingAnExistingBlankLogin()
    {
        using var f = new Fixture();
        var original = Identity() with { Name = "Original saved login" };
        f.Save(original);
        var blank = new SyncedIdentity(Id(), "Blank", original.Username);
        var target = f.Save(blank);
        var shown = f.Account.State.Identities.Single(i => i.Id == original.Id);
        var intermediate = shown with { Id = Id(), Name = "Intermediate" };
        // A desktop can predict a row's next revision from its projected clock.
        // The second marker therefore refers to a row created by this same batch.
        var preview = f.Account.State.Copy();
        preview.Upsert(intermediate);
        var marker = preview.WindowProjection().Identities.Single(i => i.Id == intermediate.Id);
        var edits = new EditBatch(f.Account.Revision,
        [
            WindowEdit.Capture(intermediate),
            WindowEdit.Capture(marker with { Id = blank.Id, Name = blank.Name })
        ]);
        var before = f.Broker.Account.State.Export();
        f.Accept = false;
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<AccountView>("edit", edits));
        Assert.Equal(before, f.Broker.Account.State.Export());
        var message = Assert.Single(f.Confirmations);
        Assert.Contains(original.Name, message);
        Assert.Contains(target.Host, message);

        f.Accept = true;
        f.Client.Call<AccountView>("edit", edits);
        var stored = f.Broker.Account.State.Identities.Single(i => i.Id == blank.Id);
        Assert.Equal(original with { Id = blank.Id, Name = blank.Name }, stored);
        Assert.Equal(2, f.Confirmations.Count);
    }

    [Fact]
    public void ResolvingHiddenCredentialsThenCopyingThemStillRequiresDestinationApproval()
    {
        using var f = new Fixture();
        var original = Identity() with { Name = "Original saved login" };
        f.Save(original);
        string key = "Identity:" + original.Id;
        f.Broker.Account.Edit(s =>
        {
            var secret = s.Snapshot.Get(key)!;
            var blank = secret with { Values = new(secret.Values) { ["nickname"] = "Blank branch" } };
            blank.Values.Remove("password");
            blank.Values.Remove("privatekey");
            blank.Values.Remove("privatekeyPassword");
            const string hiddenDevice = "00000000-0000-0000-0000-000000000001";
            const string visibleDevice = "ffffffff-ffff-ffff-ffff-ffffffffffff";
            s.Snapshot.Clock[hiddenDevice] = s.Snapshot.Clock[visibleDevice] = 1;
            s.Snapshot.Records[key] =
            [
                new(hiddenDevice, 1, [], false, secret),
                new(visibleDevice, 1, [], false, blank)
            ];
        });
        f.Account.RefreshBroker();
        var shown = Assert.Single(f.Account.State.Identities);
        Assert.Empty(shown.Password);
        Assert.Empty(shown.PrivateKey);
        var review = Assert.Single(f.Account.State.ReviewConflicts());
        string chosen = review.Choices.Single(c => c.Label.StartsWith(original.Name, StringComparison.Ordinal)).Dot;
        var preview = f.Account.State.Copy();
        preview.Resolve(review, chosen);
        var copy = Assert.Single(preview.WindowProjection().Identities) with { Id = Id(), Name = "Copy" };
        var target = new SyncedConnection(Id(), "New destination", "new.invalid", IdentityId: copy.Id);
        var edits = new EditBatch(f.Account.Revision,
        [
            WindowEdit.Capture(new ConflictDecision(review, chosen)),
            WindowEdit.Capture(copy),
            WindowEdit.Capture(target)
        ]);
        var before = f.Broker.Account.State.Export();
        f.Accept = false;
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<AccountView>("edit", edits));
        Assert.Equal(before, f.Broker.Account.State.Export());
        var message = Assert.Single(f.Confirmations);
        Assert.Contains(original.Name, message);
        Assert.Contains(target.Host, message);

        f.Accept = true;
        f.Client.Call<AccountView>("edit", edits);
        Assert.Empty(f.Broker.Account.State.Conflicts);
        Assert.Equal(original with { Id = copy.Id, Name = copy.Name },
            f.Broker.Account.State.Identities.Single(i => i.Id == copy.Id));
        Assert.Equal(2, f.Confirmations.Count);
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
        Assert.DoesNotContain("PRIVATE KEY", JsonSerializer.Serialize(result));
        Assert.True(result.Start!.LoginAgent);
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
        Assert.DoesNotContain("jump-only", JsonSerializer.Serialize(spec));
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
        Assert.Equal(new byte[] { 5 }, await Request(Op.AgentForward, [11]));
        f.Client.Call<bool>("forward.save", grant with { Choice = new(AgentMode.All, []) });
        f.Account.Edit(s => s.Upsert(target with { Host = "moved.invalid" }));
        Assert.Equal(AgentMode.Off, Picker().Choice.Mode);
        Assert.Equal(5, (await Request(Op.AgentForward, [11]))[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeAgentSnapshotsArePrivateAndClosingOrRevokingDisposesTheSocket(bool all)
    {
        var key = Identity();
        var signer = AgentCodec.Create([key], _ => key);
        var source = all ? new AgentOrigin(AgentSource.System) : new AgentOrigin(AgentSource.Wsl, "Fixture", "/agent");
        var pipes = new List<FixtureAgent>();
        using var f = new Fixture((origin, ct) =>
        {
            Assert.Equal(source, origin);
            var agent = new FixtureAgent(signer);
            pipes.Add(agent);
            return agent.Connect(ct);
        });
        var target = f.Save(key);
        var request = new RequestForwarding(target.Id);
        var picker = f.Client.Call<AgentPicker>("forward.get", request with { Origin = source });
        var offered = Assert.Single(picker.Keys);
        Assert.Equal(Assert.Single(signer.Keys).Fingerprint, offered.Id);
        Assert.False(pipes.Single().CanRead);
        var choice = all ? new ForwardChoice(AgentMode.All, [], source)
            : new ForwardChoice(AgentMode.Selected, [offered.Id], source);
        var grant = ForwardGrant.Bind(target, choice);
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save",
            grant with { Choice = new(AgentMode.Selected, [key.Id], source) }));
        Assert.True(f.Client.Call<bool>("forward.save", grant));
        var count = pipes.Count;
        Assert.Equal(source, f.Client.Call<AgentPicker>("forward.get", request).Choice.Origin);
        Assert.Equal(count, pipes.Count);
        Assert.All(pipes, p => Assert.False(p.CanRead));

        async Task<Packet> Launch()
        {
            var session = f.Broker.Redeem(f.Ticket(target));
            Assert.True(session.Start!.ForwardAgent);
            await f.Broker.PrepareForward(session.Id, Ct);
            return session;
        }
        var first = await Launch();
        var second = await Launch();
        Assert.True(pipes[^2].CanRead && pipes[^1].CanRead);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Broker.PrepareForward(first.Id, Ct));
        Assert.False(pipes[^1].CanRead);
        f.Broker.End(first.Id);
        Assert.False(pipes[count].CanRead);
        Assert.True(pipes[count + 1].CanRead);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Broker.PrepareForward(first.Id, Ct));
        Assert.True(f.Client.Call<bool>("forward.save", grant with { Choice = ForwardChoice.Off }));
        Assert.All(pipes, p => Assert.False(p.CanRead));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Broker.PrepareForward(second.Id, Ct));
        Assert.True(f.Client.Call<bool>("forward.save", grant));
        var changed = await Launch();
        f.Account.Edit(s => s.Upsert(target with { Host = "replaced.invalid" }));
        Assert.False(pipes[^1].CanRead);
        Assert.True(f.Broker.PermitWorker(changed.Id));
        f.Account.Edit(s => s.Upsert(target));
        Assert.False(f.Broker.Redeem(f.Ticket(target)).Start!.ForwardAgent);
        Assert.True(f.Client.Call<bool>("forward.save", grant));
        var locked = await Launch();
        Assert.True(f.Client.Call<bool>("lock"));
        Assert.False(f.Broker.PermitWorker(locked.Id));
        Assert.False(pipes[^1].CanRead);
    }

    [Fact]
    public async Task AnUnresponsivePreviewCannotBlockRevocationOrAChangeOfSource()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = Identity();
        var signer = AgentCodec.Create([key], _ => key);
        using var f = new Fixture(async (_, ct) =>
        {
            arrived.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return await new FixtureAgent(signer).Connect(ct);
        });
        var host = f.Save(key);
        var read = new RequestForwarding(host.Id, Origin: new(AgentSource.System));
        var preview = f.Client.Request<AgentPicker>("forward.get", read, Ct);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        try
        {
            var hosted = ForwardGrant.Bind(host, new(AgentMode.Selected, [key.Id]));
            Assert.True(f.Client.Call<bool>("forward.save", hosted));
            Assert.True(f.Client.Call<bool>("forward.save", hosted with { Choice = ForwardChoice.Off }));
            Assert.False(f.Broker.Redeem(f.Ticket(host)).Start!.ForwardAgent);
            Assert.True(f.Client.Call<bool>("lock"));
        }
        finally { finish.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => preview);
    }

    [Fact]
    public void HostedAgentRequiresUsableKeysAndBindsTheRoute()
    {
        using var f = new Fixture();
        var blank = f.Save(Identity() with { PrivateKey = "" });
        var all = ForwardGrant.Bind(blank, new(AgentMode.All, []));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save", all));
        var key = Identity();
        var jump = f.Save(key);
        var destination = f.Save(Identity(), jump.Id);
        var grant = ForwardGrant.Bind(destination, new(AgentMode.Selected, [key.Id, destination.IdentityId!]));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save", grant with { Via = null }));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save",
            grant with { Choice = new((AgentMode)77, []) }));
        Assert.True(f.Client.Call<bool>("forward.save", grant));
        Assert.True(f.Broker.Redeem(f.Ticket(destination)).Start!.ForwardAgent);
        var direct = destination with { ViaId = null };
        f.Account.Edit(s => s.Upsert(direct));
        Assert.False(f.Broker.Redeem(f.Ticket(direct)).Start!.ForwardAgent);
    }

    [Fact]
    public void AgentWithNoSupportedKeysCannotBeEnabled()
    {
        var empty = AgentCodec.Create([], _ => null, all: true);
        using var f = new Fixture((_, ct) => new FixtureAgent(empty).Connect(ct));
        var host = f.Save(Identity());
        var grant = ForwardGrant.Bind(host, new(AgentMode.All, [], new(AgentSource.System)));
        var error = Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save", grant));
        Assert.Contains("no supported keys", error.Message);
        Assert.False(f.Broker.Redeem(f.Ticket(host)).Start!.ForwardAgent);
    }

    [Fact]
    public async Task NewDestinationsRequireAnIndependentDecisionAndActiveRoutesAreRechecked()
    {
        using var f = new Fixture();
        var user = Identity();
        var target = f.Save(user);
        var login = new CredentialBroker.BrokerLogin(f.Broker, new(Guid.NewGuid(), target, f.Account.Revision));
        login.Prepare();
        var host = Challenge(Guid.NewGuid(), target);
        Assert.False(login.ObserveHost(host with { Data = "[]"u8.ToArray() }));
        Assert.False(login.ObserveHost(host with { Request = Guid.Empty }));
        Assert.False(login.ObserveHost(host with { Text = "unrelated.invalid" }));
        Assert.True(login.ObserveHost(host));
        Assert.False(login.Approve(Approve(host) with { Request = Guid.Empty }));
        Assert.False(login.Approve(Approve(host) with { Text = "unrecognized" }));
        Assert.True(login.ObserveHost(host));
        Assert.True(login.Approve(Approve(host) with { Text = null }));
        Assert.Null(login.Password(0));
        Assert.True(login.ObserveHost(host));
        Assert.True(login.Approve(Approve(host)));
        f.Accept = false;
        Assert.Throws<InvalidOperationException>(() => f.Account.Edit(s => s.Upsert(target with { Host = "next.invalid" })));
        Assert.Equal(target.Host, Assert.Single(f.Account.State.Connections).Host);
        f.Accept = true;
        f.Account.Edit(s => s.Upsert(target with { Host = "next.invalid" }));
        Assert.Null(login.Password(0));
        f.Account.Edit(s => s.DeleteConnection(target.Id));
        Assert.Null(login.Password(0));
        login.Revoke();
        Assert.False(login.Approve(Approve(host)));
        Assert.Equal(new byte[] { 5 }, await login.Reply(new(Op.AgentLogin, Data: [11])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangingAJumpRequiresApprovalForEverySavedDestination(bool nested)
    {
        using var f = new Fixture();
        var upstream = f.Save(new SyncedIdentity(Id(), "Outer jump", "bridge"));
        var nearest = nested ? f.Save(new SyncedIdentity(Id(), "Inner jump", "bridge"), upstream.Id) : upstream;
        var first = f.Save(Identity(), nearest.Id);
        var second = f.Save(Identity(), nearest.Id);
        var changed = upstream with { Host = "replacement-jump.invalid" };
        var group = new SyncedGroup(Id(), "Must commit with the route");
        var before = f.Broker.Account.State.Export();
        var revision = f.Account.Revision;
        var pending = f.Ticket(first);
        f.Accept = false;

        Assert.Throws<InvalidOperationException>(() => f.Account.Edit(state =>
        {
            state.Upsert(group);
            state.Upsert(changed);
        }));

        var prompt = Assert.Single(f.Confirmations);
        Assert.Contains(changed.Host, prompt);
        Assert.Contains(first.Host, prompt);
        if (nested) Assert.Contains(nearest.Host, prompt);
        Assert.True(prompt.IndexOf(changed.Host, StringComparison.Ordinal) < prompt.IndexOf(first.Host, StringComparison.Ordinal));
        Assert.Equal(before, f.Broker.Account.State.Export());
        Assert.Equal(revision, f.Account.Revision);
        Assert.Empty(f.Broker.Account.State.Groups);
        Assert.Equal(upstream.Host, f.Broker.Redeem(pending).Start!.JumpHosts![0].Host);

        f.Confirmations.Clear();
        f.Accept = true;
        f.Account.Edit(state => { state.Upsert(group); state.Upsert(changed); });

        Assert.Equal(2, f.Confirmations.Count);
        Assert.All(f.Confirmations, message => Assert.Contains(changed.Host, message));
        Assert.Contains(f.Confirmations, message => message.Contains(first.Host, StringComparison.Ordinal));
        Assert.Contains(f.Confirmations, message => message.Contains(second.Host, StringComparison.Ordinal));
        Assert.Equal(first, f.Account.State.Connections.Single(c => c.Id == first.Id));
        Assert.Equal(second, f.Account.State.Connections.Single(c => c.Id == second.Id));
        Assert.Equal(group, Assert.Single(f.Broker.Account.State.Groups));
        Assert.Equal(changed.Host, f.Broker.Redeem(f.Ticket(first)).Start!.JumpHosts![0].Host);
    }

    [Theory]
    [InlineData("port")]
    [InlineData("username")]
    [InlineData("identity")]
    [InlineData("via")]
    public void ChangingAJumpLoginOrRouteAlsoRequiresDestinationApproval(string field)
    {
        using var f = new Fixture();
        var upstream = f.Save(new SyncedIdentity(Id(), "Jump", "bridge"));
        var alternate = f.Save(new SyncedIdentity(Id(), "Other jump", "bridge"));
        var target = f.Save(Identity(), upstream.Id);
        var login = f.Account.State.Identities.Single(i => i.Id == upstream.IdentityId);
        var replacement = new SyncedIdentity(Id(), "Replacement jump login", login.Username);
        var before = f.Broker.Account.State.Export();
        f.Accept = false;

        Assert.Throws<InvalidOperationException>(() => f.Account.Edit(state =>
        {
            switch (field)
            {
                case "port": state.Upsert(upstream with { Port = 2222 }); break;
                case "username": state.Upsert(login with { Username = "other-user" }); break;
                case "identity":
                    state.Upsert(replacement);
                    state.Upsert(upstream with { IdentityId = replacement.Id });
                    break;
                case "via": state.Upsert(upstream with { ViaId = alternate.Id }); break;
            }
        }));

        Assert.Contains(target.Host, Assert.Single(f.Confirmations));
        Assert.Equal(before, f.Broker.Account.State.Export());
    }

    [Fact]
    public void RenamingAndGroupingJumpsDoesNotRequestSavedCredentialAccess()
    {
        using var f = new Fixture();
        var upstream = f.Save(new SyncedIdentity(Id(), "Outer jump", "bridge"));
        var nearest = f.Save(new SyncedIdentity(Id(), "Inner jump", "bridge"), upstream.Id);
        var target = f.Save(Identity(), nearest.Id);
        var group = new SyncedGroup(Id(), "Display group");
        f.Accept = false;

        f.Account.Edit(state =>
        {
            state.Upsert(group);
            state.Upsert(upstream with { Name = "Renamed outer", GroupId = group.Id });
            state.Upsert(nearest with { Name = "Renamed inner", GroupId = group.Id });
            state.Upsert(target with { Name = "Renamed destination", GroupId = group.Id });
        });

        Assert.Empty(f.Confirmations);
        Assert.All(f.Account.State.Connections, connection => Assert.Equal(group.Id, connection.GroupId));
        Assert.Equal("Renamed outer", f.Account.State.Connections.Single(c => c.Id == upstream.Id).Name);
    }

    [Fact]
    public void ABlockedSavedLoginCannotHideAJumpChangeUntilItsConflictIsResolved()
    {
        using var f = new Fixture();
        var upstream = f.Save(new SyncedIdentity(Id(), "Jump", "bridge"));
        var identity = Identity();
        var target = f.Save(identity, upstream.Id);
        f.Broker.Account.Edit(state =>
        {
            string key = "Identity:" + identity.Id;
            var row = state.Snapshot.Get(key)!;
            var fork = VaultSnapshot.Empty(state.VaultId);
            fork.Write(key, row with { Values = new(row.Values) { ["nickname"] = "Concurrent name" } }, Id());
            state.Snapshot.Merge(fork);
        });
        f.Account.RefreshBroker();
        Assert.Contains(target.Id, f.Account.State.BlockedConnections);
        var before = f.Broker.Account.State.Export();
        f.Accept = false;

        Assert.Throws<InvalidOperationException>(() => f.Account.Edit(state =>
            state.Upsert(upstream with { Host = "replacement-jump.invalid" })));

        var prompt = Assert.Single(f.Confirmations);
        Assert.Contains("replacement-jump.invalid", prompt);
        Assert.Contains(target.Host, prompt);
        Assert.Equal(before, f.Broker.Account.State.Export());
    }

    [Fact]
    public void ADeletedJumpCannotBeApprovedAsAnImplicitDirectRoute()
    {
        using var f = new Fixture();
        var upstream = f.Save(new SyncedIdentity(Id(), "Jump", "bridge"));
        var target = f.Save(Identity(), upstream.Id);
        // Model a synchronized deletion without bypassing the ordinary edit
        // checks that prevent deleting a jump while dependents still use it.
        f.Broker.Account.Edit(state => state.Snapshot.Write("Connection:" + upstream.Id, null, state.Data.Device));
        f.Account.RefreshBroker();
        f.Accept = false;
        f.Account.Edit(state => state.Upsert(new SyncedGroup(Id(), "Unrelated safe edit")));
        Assert.Empty(f.Confirmations);
        Assert.Contains(target.Id, f.Broker.Account.State.BlockedConnections);
        Assert.Null(JumpRoute.Capture(target, f.Account.State.Connections));

        var review = f.Account.State.ReviewConflicts().Single(c => c.Key == "Connection:" + target.Id);
        var before = f.Broker.Account.State.Export();
        Assert.Throws<InvalidOperationException>(() => f.Account.Edit(state => state.Resolve(review, review.Choices.Single().Dot)));
        Assert.Contains(target.Host, Assert.Single(f.Confirmations));
        Assert.Equal(before, f.Broker.Account.State.Export());
        Assert.Equal(upstream.Id, f.Broker.Account.State.Connections.Single(c => c.Id == target.Id).ViaId);

        f.Accept = true;
        f.Account.Edit(state => state.Resolve(review, review.Choices.Single().Dot));
        Assert.Null(f.Account.State.Connections.Single(c => c.Id == target.Id).ViaId);
        Assert.DoesNotContain(target.Id, f.Broker.Account.State.BlockedConnections);
    }

    [Fact]
    public void HostChangesAndRevokedIdentitiesPreventAuthentication()
    {
        using var f = new Fixture();
        var key = Identity();
        var target = f.Save(key);
        var session = new CredentialBroker.BrokerLogin(f.Broker, new(Guid.NewGuid(), target, f.Account.Revision));
        session.Prepare();
        var ask = Challenge(Guid.NewGuid(), target);
        Assert.True(session.ObserveHost(ask));
        var saved = new SyncedHost(Id(), target.Host, "ssh-ed25519", "test", "synthetic");
        f.Account.Edit(s => s.Upsert(saved));
        Assert.True(session.Approve(Approve(ask) with { Text = "save" }));
        f.Account.Edit(s => s.Upsert(key with { Password = "rotated" }));
        Assert.Null(session.Password(0));
        f.Account.Edit(s => s.Upsert(saved with { Key = "changed" }));
        Assert.Null(session.Password(0));
        Assert.True(session.ObserveHost(ask));
        Assert.False(session.Approve(Approve(ask)));
        Assert.False(session.Live && session.Password(0) != null);
    }

    [Fact]
    public void PendingGrantLimitExpiresAndUserSpecificForwardingRequiresASavedLogin()
    {
        using var f = new Fixture();
        var empty = new SyncedConnection(Id(), "Ask each time", "example.invalid");
        f.Account.Edit(s => s.Upsert(empty));
        var target = Assert.Single(f.Account.State.Connections);
        {
            var grant = ForwardGrant.Bind(target, new(AgentMode.All, []));
            var error = Assert.Throws<InvalidOperationException>(() => f.Client.Call<bool>("forward.save", grant));
            Assert.Contains("username", error.Message);
        }
        for (int i = 0; i < 128; i++)
            f.Broker.Issue(new(Guid.NewGuid(), target, f.Account.Revision));
        Assert.Throws<InvalidOperationException>(() => f.Ticket(target));
        f.Clock.Time = 31;
        var one = f.Ticket(target with { Username = "temporary" });
        var start = f.Broker.Redeem(one).Start!;
        Assert.False(start.ForwardAgent);
        Assert.Equal("temporary", start.User);
        string again = f.Broker.Issue(new(one.Id, target, f.Account.Revision));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(one with { Text = again }));
        Assert.False(f.Broker.DesktopReply(new(Op.Answer, one.Id)));
        Assert.True(f.Broker.DesktopReply(new(Op.Answer, one.Id, "challenge", Request: Guid.NewGuid())));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(one with { Text = null }));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(f.Ticket(empty with { Id = Id(), SnippetId = Id() })));
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(f.Ticket(empty with { Id = Id(), ViaId = Id() })));
    }

    [Fact]
    public async Task EncryptedLoginKeyPromptsOnlyOncePerApprovedSessionAndNeverSavesTheAnswer()
    {
        using var f = new Fixture();
        using var rsa = RSA.Create(2048);
        var key = Identity() with
        {
            Password = "",
            PrivateKey = rsa.ExportEncryptedPkcs8PrivateKeyPem("disposable",
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 4096))
        };
        var target = f.Save(key);
        var list = new Packet(Op.AgentLogin, Data: [11]);
        CredentialBroker.BrokerLogin Session()
        {
            var login = new CredentialBroker.BrokerLogin(f.Broker, new(Guid.NewGuid(), target, f.Account.Revision));
            Assert.True(login.Prepare().LoginAgent);
            var host = Challenge(Guid.NewGuid(), target);
            Assert.True(login.ObserveHost(host));
            Assert.True(login.Approve(Approve(host)));
            return login;
        }
        var first = Session();
        Assert.Equal(5, (await first.Reply(list))[0]);
        f.Answer = "disposable";
        Assert.Equal(5, (await first.Reply(list))[0]);
        Assert.Equal(1, f.Asks);
        var second = Session();
        Assert.Equal(12, (await second.Reply(list))[0]);
        Assert.Equal(2, f.Asks);
        Assert.Empty(Assert.Single(f.Broker.Account.State.Identities).Passphrase);
        second.Ready();
        Assert.Equal(5, (await second.Reply(list))[0]);
        {
            var picker = f.Client.Call<AgentPicker>("forward.get", new RequestForwarding(target.Id));
            Assert.Contains("unavailable", Assert.Single(picker.Keys).Fingerprint);
            Assert.Throws<InvalidOperationException>(() =>
                f.Client.Call<AgentPicker>("forward.get", new RequestForwarding(target.Id, Id())));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostboundLoginSignsOnlyForTheApprovedServerAndRemainsSingleUse(bool matchingHost)
    {
        using var f = new Fixture();
        var identity = Identity();
        var target = f.Save(identity);
        var login = new CredentialBroker.BrokerLogin(f.Broker, new(Guid.NewGuid(), target, f.Account.Revision));
        Assert.True(login.Prepare().LoginAgent);
        byte[] server = "approved server public key"u8.ToArray();
        var host = Challenge(Guid.NewGuid(), target, key: Convert.ToBase64String(server));
        Assert.True(login.ObserveHost(host));
        Assert.True(login.Approve(Approve(host)));
        Assert.Equal(12, (await login.Reply(new(Op.AgentLogin, Data: [11])))[0]);
        byte[] key = AgentCodec.Create([identity], _ => identity).Keys.Single().Blob;
        static byte[] Field(ReadOnlySpan<byte> value)
        {
            byte[] bytes = new byte[value.Length + 4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, value.Length);
            value.CopyTo(bytes.AsSpan(4));
            return bytes;
        }
        byte[] payload = [..Field(new byte[32]), 50, ..Field("test"u8), ..Field("ssh-connection"u8),
            ..Field("publickey-hostbound-v00@openssh.com"u8), 1, ..Field("rsa-sha2-512"u8), ..Field(key),
            ..Field(matchingHost ? server : "another server public key"u8)];
        var request = new Packet(Op.AgentLogin, Data: AgentCodecTests.Request(key, 4, payload));
        Assert.Equal(matchingHost ? 14 : 5, (await login.Reply(request))[0]);
        Assert.Equal(5, (await login.Reply(request))[0]);
    }

    [Fact]
    public async Task WslApprovalsRemainOneTimeAndIndependentFromWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var key = Identity();
        var target = f.Save(key);
        var reviewed = Assert.Single(f.Client.Call<AgentIdentity[]>("agent.keys"));
        var settings = new AgentSettings(false, true, [], [key.Id], new(),
            Versions: new() { [key.Id] = reviewed.Version });
        var pending = f.Ticket(target);
        var enabled = f.Client.Call<AgentSettings>("agent.save", settings);
        Assert.Throws<InvalidOperationException>(() => f.Broker.Redeem(pending));
        Assert.Contains("wslpath", f.Client.Call<string>("wsl.install"));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<string>("aliases", new ExportAliases(false, [target.Id])));
        string file = f.Client.Call<string>("aliases", new ExportAliases(true, [target.Id]));
        Assert.Contains("ForwardAgent no", await File.ReadAllTextAsync(file, Ct));
        using var pipe = new NamedPipeClientStream(".", AgentEndpoint.PipeName(true), PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000, Ct);
        await AgentEndpoint.Write(pipe, "/usr/bin/ssh"u8.ToArray(), Ct);
        async Task<byte[]> Send(byte[] bytes)
        {
            await AgentEndpoint.Write(pipe, bytes, Ct);
            return await AgentEndpoint.Read(pipe, AgentCodec.Limit, Ct);
        }
        f.Answer = new AgentCallerAnswer(true, 0, true);
        Assert.Equal(12, (await Send([11]))[0]);
        Assert.Equal(12, (await Send([11]))[0]);
        Assert.Equal(2, f.Asks);
        var blob = AgentCodec.Create([key], _ => key).Keys.Single().Blob;
        Assert.Equal(14, (await Send(AgentCodecTests.Request(blob, 4)))[0]);
        Assert.Equal(3, f.Asks);
        Assert.Equal(5, (await Send(AgentCodecTests.Request([1, 2, 3], 4)))[0]);
        Assert.Equal(3, f.Asks);
        Assert.Null(f.Client.Call<AgentSettings>("agent.get").Policy.Rules);
        f.Account.Edit(s => s.Upsert(key with { Name = "stale" }));
        Assert.Throws<InvalidOperationException>(() => f.Client.Call<string>("aliases", new ExportAliases(true, [target.Id])));
        f.Client.Call<AgentSettings>("agent.save", AgentSettings.Default with { Revision = enabled.Revision });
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
