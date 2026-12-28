using System.Text.Json;
using BoostSSH.Sync;
using BoostSSH.Sync.Tests;

namespace BoostSSH.Tests;

public sealed class ForwardRouteTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Desktop : IDisposable
    {
        private readonly ProfileFixture profile = new();
        private readonly PipePair pipe = new();
        private readonly Profiles window;
        internal readonly CredentialBroker Broker;
        internal readonly BrokerChannel Client;
        internal readonly Account Account;
        internal readonly SyncedIdentity Key = AgentCodecTests.Identity with { Id = Id(), Password = "" };
        internal readonly List<string> Confirmations = [];
        internal bool Accept = true;
        internal Func<bool>? DuringConfirmation;
        internal int NativeCalls;
        internal SyncedConnection Outer, Jump, Target;
        internal string PolicyKey => "ssh-agent.forward.personal." + Guid.Parse(Target.Id).ToString("N");
        internal ForwardGrant? Persisted => profile.Store.Get<ForwardGrant>(PolicyKey);
        internal ForwardChoice Choice => new(AgentMode.Selected, [Key.Id]);

        internal Desktop(bool routed = true, Func<AgentOrigin, CancellationToken, Task<NativeAgent>>? connect = null)
        {
            Broker = new(profile.Store)
            {
                Confirm = text => { Confirmations.Add(text); return DuringConfirmation?.Invoke() ?? Accept; },
                ConnectAgent = (origin, token) =>
                {
                    NativeCalls++;
                    return connect?.Invoke(origin, token) ??
                        Task.FromException<NativeAgent>(new IOException("Synthetic unavailable agent."));
                }
            };
            Broker.Attach(new(pipe.A));
            Client = new(pipe.B);
            window = new(Client);
            Account = new(window) { AutoSchedule = false };
            Client.Listen(async (operation, data) =>
            {
                if (operation != "vaults" || Account.ChooseVault == null)
                    throw new InvalidOperationException("Unexpected desktop callback.");
                var selection = await Account.ChooseVault(data.Deserialize<DriveVault[]>()!);
                return selection is { } pair ? new VaultSelection(pair.Vault, pair.Code) : null;
            });
            Account.RefreshBroker();
            Outer = new(Id(), "Outer", "outer.invalid", Username: "jumpuser");
            Jump = new(Id(), "Inner", "inner.invalid", Username: "jumpuser", ViaId: Outer.Id);
            Target = new(Id(), "Final", "database.internal", Username: "tester", ViaId: routed ? Jump.Id : null);
            // The forwarded key is separate from the credential-free route logins.
            // Route changes therefore exercise forwarding grants independently.
            Account.Edit(state => { state.Upsert(Key); state.Upsert(Outer); state.Upsert(Jump); state.Upsert(Target); });
            Outer = Current(Outer.Id);
            Jump = Current(Jump.Id);
            Target = Current(Target.Id);
        }

        internal SyncedConnection Current(string id) => Account.State.Connections.Single(c => c.Id == id);
        internal ForwardGrant GrantInput => ForwardGrant.Bind(Current(Target.Id), Choice);
        internal void Save(ForwardGrant? input = null) => Assert.True(Client.Call<bool>("forward.save", input ?? GrantInput));
        internal AgentPicker Picker() => Client.Call<AgentPicker>("forward.get", new RequestForwarding(Target.Id));
        internal void StoreLegacy(ForwardGrant grant) => profile.Store.Set(PolicyKey, grant);
        internal ForwardGrant? ReadGrant(ForwardGrant grant) => profile.Store.Get<ForwardGrant>(
            "ssh-agent.forward." + (grant.Collection == null ? "personal" : Guid.Parse(grant.Collection).ToString("N")) +
            "." + Guid.Parse(grant.Connection).ToString("N"));

        internal Packet Launch(SyncedConnection? target = null, string? collection = null)
        {
            var session = Guid.NewGuid();
            var ticket = Client.Call<string>("issue", new LoginRequest(session, target ?? Current(Target.Id),
                Account.Revision, Collection: collection));
            return Broker.Redeem(new(Op.Open, session, ticket));
        }

        internal async Task Approve(PipePair worker, Packet start, SyncedConnection? target = null)
        {
            target ??= Current(Target.Id);
            var host = new Packet(Op.AskHost, start.Id, target.Host, JsonSerializer.SerializeToUtf8Bytes(
                new[] { "ssh-ed25519", "synthetic-host", "SHA256:synthetic" }), target.Port, Request: Guid.NewGuid());
            Assert.False(await Broker.HandleWorker(worker.A, host));
            Assert.True(Broker.DesktopReply(new(Op.Answer, start.Id, "once", Request: host.Request)));
        }

        internal async Task<byte[]> Forward(PipePair worker, Packet start, byte[] data)
        {
            var request = new Packet(Op.AgentForward, start.Id, Data: data, Request: Guid.NewGuid());
            Assert.True(await Broker.HandleWorker(worker.A, request));
            var answer = await worker.B.Read(Ct);
            Assert.Equal(Op.AgentResponse, answer.Kind);
            Assert.Equal(request.Request, answer.Request);
            return answer.Data!;
        }

        internal byte[] SignRequest => AgentCodecTests.Request(
            AgentCodec.Create([Key], _ => Key).Keys.Single().Blob, 4);

        public void Dispose()
        {
            Account.Dispose();
            window.Dispose();
            Client.Dispose();
            Broker.Dispose();
            pipe.Dispose();
            profile.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyGrantsWithoutAReviewedRouteRequireApprovalAgain(bool routed)
    {
        using var desktop = new Desktop(routed);
        desktop.StoreLegacy(desktop.GrantInput);

        Assert.False(desktop.Launch().Start!.ForwardAgent);
        Assert.Null(desktop.Persisted);
        Assert.Equal(AgentMode.Off, desktop.Picker().Choice.Mode);
        Assert.Empty(desktop.Confirmations);

        desktop.Save();
        Assert.NotNull(desktop.Persisted!.Route);
        Assert.Equal(routed ? 2 : 0, desktop.Persisted.Route!.Length);
        Assert.True(desktop.Launch().Start!.ForwardAgent);
        Assert.Single(desktop.Confirmations);
    }

    [Theory]
    [InlineData("immediate")]
    [InlineData("nested")]
    [InlineData("relinked")]
    public async Task AChangedJumpRouteRevokesActiveAndFutureForwardingUntilReviewedAgain(string change)
    {
        using var desktop = new Desktop();
        using var worker = new PipePair();
        // A client-provided route is never the authoritative grant snapshot.
        desktop.Save(desktop.GrantInput with { Route = [] });
        var reviewed = desktop.Persisted!;
        Assert.Equal(new[] { desktop.Outer.Id, desktop.Jump.Id }, reviewed.Route!.Select(hop => hop.Id));
        var prompt = Assert.Single(desktop.Confirmations);
        Assert.Contains(desktop.Outer.Host, prompt);
        Assert.Contains(desktop.Jump.Host, prompt);
        Assert.Contains(desktop.Target.Host, prompt);
        Assert.True(prompt.IndexOf(desktop.Outer.Host, StringComparison.Ordinal) <
            prompt.IndexOf(desktop.Jump.Host, StringComparison.Ordinal));
        var active = desktop.Launch();
        Assert.True(active.Start!.ForwardAgent);
        await desktop.Approve(worker, active);
        Assert.Equal(14, (await desktop.Forward(worker, active, desktop.SignRequest))[0]);
        desktop.Accept = false;

        desktop.Account.Edit(state => state.Upsert(change switch
        {
            "immediate" => desktop.Jump with { Host = "changed-inner.invalid" },
            "nested" => desktop.Outer with { Host = "changed-outer.invalid" },
            _ => desktop.Jump with { ViaId = null }
        }));

        Assert.Null(desktop.Persisted);
        Assert.Equal(AgentMode.Off, desktop.Picker().Choice.Mode);
        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, active, desktop.SignRequest));
        var unapproved = desktop.Launch();
        Assert.False(unapproved.Start!.ForwardAgent);
        await desktop.Approve(worker, unapproved);
        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, unapproved, [11]));
        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, unapproved, desktop.SignRequest));
        Assert.Single(desktop.Confirmations);

        desktop.Accept = true;
        desktop.Save();
        var approved = desktop.Launch();
        Assert.True(approved.Start!.ForwardAgent);
        await desktop.Approve(worker, approved);
        Assert.Equal(14, (await desktop.Forward(worker, approved, desktop.SignRequest))[0]);
        Assert.Equal(2, desktop.Confirmations.Count);
    }

    [Fact]
    public async Task NamesAndGroupsDoNotInvalidateThePersistedRoute()
    {
        using var desktop = new Desktop();
        using var worker = new PipePair();
        desktop.Save();
        var reviewed = desktop.Persisted!.Route;
        var group = new SyncedGroup(Id(), "Cosmetic group");
        desktop.Accept = false;

        desktop.Account.Edit(state =>
        {
            state.Upsert(group);
            state.Upsert(desktop.Outer with { Name = "Renamed outer", GroupId = group.Id });
            state.Upsert(desktop.Jump with { Name = "Renamed inner", GroupId = group.Id });
            state.Upsert(desktop.Target with { Name = "Renamed final", GroupId = group.Id });
        });

        Assert.True(JumpRoute.Same(reviewed, desktop.Persisted!.Route));
        Assert.Equal(AgentMode.Selected, desktop.Picker().Choice.Mode);
        var fresh = desktop.Launch();
        Assert.True(fresh.Start!.ForwardAgent);
        await desktop.Approve(worker, fresh);
        Assert.Equal(14, (await desktop.Forward(worker, fresh, desktop.SignRequest))[0]);
        Assert.Single(desktop.Confirmations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARouteEditOrLockDuringApprovalCannotPersistAStaleGrant(bool lockDuringApproval)
    {
        using var desktop = new Desktop();
        bool changedDuringApproval = false;
        desktop.DuringConfirmation = () =>
        {
            if (lockDuringApproval)
            {
                Assert.True(desktop.Client.Request<bool>("lock", token: Ct)
                    .WaitAsync(TimeSpan.FromSeconds(5), Ct).GetAwaiter().GetResult());
                Assert.True(desktop.Client.Request<bool>("unlock", "", Ct)
                    .WaitAsync(TimeSpan.FromSeconds(5), Ct).GetAwaiter().GetResult());
            }
            else desktop.Broker.Account.Edit(state => state.Upsert(desktop.Outer with { Host = "changed-during-review.invalid" }));
            changedDuringApproval = true;
            return true;
        };

        Assert.Throws<InvalidOperationException>(() => desktop.Save());

        Assert.True(changedDuringApproval);
        desktop.Account.RefreshBroker();
        Assert.Null(desktop.Persisted);
        Assert.False(desktop.Launch().Start!.ForwardAgent);
        Assert.Single(desktop.Confirmations);
    }

    [Fact]
    public void TurningForwardingOffDoesNotRequireTheSavedRouteOrAgentSource()
    {
        using var desktop = new Desktop();
        desktop.Save();
        var saved = desktop.Persisted!;
        desktop.Account.Edit(state => state.DeleteConnection(desktop.Target.Id));
        // Simulate a stale durable grant whose destination is already gone.
        desktop.StoreLegacy(saved);
        desktop.Accept = false;

        desktop.Save(saved with { Choice = new(AgentMode.Off, [], new(AgentSource.System)) });

        Assert.Null(desktop.Persisted);
        Assert.Equal(0, desktop.NativeCalls);
        Assert.Single(desktop.Confirmations);
    }

    [Fact]
    public async Task RefreshedSharedRoutesCannotReuseAnOlderForwardingGrant()
    {
        using var desktop = new Desktop();
        using var worker = new PipePair();
        using var drive = new TestDrive();
        using var http = new HttpClient(drive);
        desktop.Broker.Account.ClientFactory = (_, checkpoint) => new DriveSyncClient(http, checkpoint);
        await desktop.Account.Run(true, _ => Task.FromResult<(DriveVault?, string)?>(
            (null, DriveSyncClient.NewRecoveryCode())), null, Ct);
        await desktop.Account.Team(new("create", "root", "Synthetic team", DriveSyncClient.NewRecoveryCode()));
        var collection = Assert.Single(desktop.Account.State.Collections);
        var view = (await desktop.Account.Team(new("publish", collection.Id, desktop.Target.Id, Include: true)))!;
        var target = view.Connections.Single(c => c.Host == desktop.Target.Host);
        var grant = ForwardGrant.Bind(target, desktop.Choice, collection.Id);
        desktop.Save(grant);
        var active = desktop.Launch(target, collection.Id);
        Assert.True(active.Start!.ForwardAgent);
        await desktop.Approve(worker, active, target);
        Assert.Equal(14, (await desktop.Forward(worker, active, desktop.SignRequest))[0]);

        // A synthetic team member publishes the next authenticated cumulative
        // snapshot. Only the nested jump's address changes.
        var item = drive.Items.Single(i => i.Parent == collection.FolderId && i.Kind == "snapshot");
        var envelope = item.Envelope;
        byte[] root = Convert.FromBase64String(desktop.Broker.Account.State.ReadLink(collection.Id).Key);
        var snapshot = Wire.Decode<VaultSnapshot>(VaultCrypto.Decrypt(envelope, root, "snapshot", collection.Id, collection.Epoch));
        var outer = view.Connections.Single(c => c.Host == desktop.Outer.Host);
        var row = snapshot.Get("Connection:" + outer.Id)!;
        snapshot.Write("Connection:" + outer.Id, row with
        {
            Values = new(row.Values) { ["address"] = "changed-shared-outer.invalid" }
        }, envelope.InstallationId);
        drive.Add(VaultCrypto.Encrypt(Wire.Encode(snapshot), root, "snapshot", collection.Id, collection.Epoch,
            envelope.InstallationId, envelope.Sequence + 1), collection.FolderId);
        var refreshed = (await desktop.Account.Team(new("read", collection.Id)))!;

        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, active, desktop.SignRequest));
        var freshTarget = refreshed.Connections.Single(c => c.Id == target.Id);
        var fresh = desktop.Launch(freshTarget, collection.Id);
        Assert.False(fresh.Start!.ForwardAgent);
        var picker = desktop.Client.Call<AgentPicker>("forward.get", new RequestForwarding(target.Id, collection.Id));
        Assert.Equal(AgentMode.Off, picker.Choice.Mode);
        await desktop.Approve(worker, fresh, freshTarget);
        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, fresh, desktop.SignRequest));
    }

    private static async Task<(TeamCollection Collection, CollectionView View)> ShareRoute(
        Desktop desktop, HttpClient http)
    {
        desktop.Broker.Account.ClientFactory = (_, checkpoint) => new DriveSyncClient(http, checkpoint);
        await desktop.Account.Run(true, _ => Task.FromResult<(DriveVault?, string)?>(
            (null, DriveSyncClient.NewRecoveryCode())), null, Ct);
        await desktop.Account.Team(new("create", "root", "Forwarding lifecycle team", DriveSyncClient.NewRecoveryCode()));
        var collection = Assert.Single(desktop.Account.State.Collections);
        var view = (await desktop.Account.Team(new("publish", collection.Id, desktop.Target.Id, Include: true)))!;
        return (collection, view);
    }

    [Fact]
    public void DisablingForwardingTakesEffectDuringAnOlderApproval()
    {
        using var desktop = new Desktop();
        desktop.Save();
        var disabled = false;
        desktop.DuringConfirmation = () =>
        {
            var revoke = desktop.GrantInput with { Choice = ForwardChoice.Off };
            disabled = desktop.Client.Request<bool>("forward.save", revoke, Ct)
                .WaitAsync(TimeSpan.FromSeconds(5), Ct).GetAwaiter().GetResult();
            return true;
        };

        Assert.Throws<InvalidOperationException>(() => desktop.Save());
        Assert.True(disabled);
        Assert.Null(desktop.Persisted);
        Assert.False(desktop.Launch().Start!.ForwardAgent);
    }

    [Fact]
    public void RemovingTheDestinationDuringReviewCannotPersistItsGrant()
    {
        using var desktop = new Desktop();
        desktop.DuringConfirmation = () =>
        {
            desktop.Broker.Account.Edit(state => state.DeleteConnection(desktop.Target.Id));
            return true;
        };

        Assert.Throws<InvalidOperationException>(() => desktop.Save());

        desktop.Account.RefreshBroker();
        Assert.DoesNotContain(desktop.Account.State.Connections, c => c.Id == desktop.Target.Id);
        Assert.Null(desktop.Persisted);
        Assert.Single(desktop.Confirmations);
    }

    [Fact]
    public async Task LeavingASharedCollectionDuringReviewCannotPersistItsGrant()
    {
        using var desktop = new Desktop();
        using var drive = new TestDrive();
        using var http = new HttpClient(drive);
        var (collection, view) = await ShareRoute(desktop, http);
        var target = view.Connections.Single(c => c.Host == desktop.Target.Host);
        var grant = ForwardGrant.Bind(target, desktop.Choice, collection.Id);
        desktop.Confirmations.Clear();
        desktop.DuringConfirmation = () =>
        {
            desktop.Broker.Account.Edit(state => state.LeaveCollection(collection.Id));
            return true;
        };

        Assert.Throws<InvalidOperationException>(() => desktop.Save(grant));

        desktop.Account.RefreshBroker();
        Assert.Empty(desktop.Account.State.Collections);
        Assert.Null(desktop.ReadGrant(grant));
        Assert.Single(desktop.Confirmations);
        Assert.Throws<InvalidOperationException>(() => desktop.Launch(target, collection.Id));
    }

    [Fact]
    public async Task ASharedGrantCannotBeUsedOfflineAfterLockingEvenWhenThePersonalVaultChanges()
    {
        using var desktop = new Desktop();
        using var worker = new PipePair();
        using var drive = new TestDrive();
        using var http = new HttpClient(drive);
        var (collection, view) = await ShareRoute(desktop, http);
        var target = view.Connections.Single(c => c.Host == desktop.Target.Host);
        var grant = ForwardGrant.Bind(target, desktop.Choice, collection.Id);
        desktop.Save(grant);
        var reviewed = desktop.ReadGrant(grant)!.Route;
        desktop.Confirmations.Clear();
        Assert.True(desktop.Client.Call<bool>("lock"));
        Assert.True(desktop.Client.Call<bool>("unlock", ""));
        desktop.Account.Edit(state => state.Upsert(new SyncedGroup(Id(), "Unrelated personal edit")));

        Assert.True(JumpRoute.Same(reviewed, desktop.ReadGrant(grant)!.Route));
        Assert.Throws<InvalidOperationException>(() => desktop.Client.Call<AgentPicker>("forward.get",
            new RequestForwarding(target.Id, collection.Id)));
        Assert.Throws<InvalidOperationException>(() => desktop.Launch(target, collection.Id));

        var refreshed = (await desktop.Account.Team(new("read", collection.Id)))!;
        var freshTarget = refreshed.Connections.Single(c => c.Id == target.Id);
        var approved = desktop.Launch(freshTarget, collection.Id);
        Assert.True(approved.Start!.ForwardAgent);
        await desktop.Approve(worker, approved, freshTarget);
        Assert.Equal(14, (await desktop.Forward(worker, approved, desktop.SignRequest))[0]);
        Assert.Empty(desktop.Confirmations);

        desktop.Account.Edit(state => state.LeaveCollection(collection.Id));
        Assert.Null(desktop.ReadGrant(grant));
        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, approved, desktop.SignRequest));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MissingOrConflictingForwardedKeysCannotSignOrStartANewForward(bool all, bool deleted)
    {
        using var desktop = new Desktop();
        using var worker = new PipePair();
        desktop.Save(desktop.GrantInput with { Choice = all ? new(AgentMode.All, []) : desktop.Choice });
        var active = desktop.Launch();
        await desktop.Approve(worker, active);
        Assert.Equal(14, (await desktop.Forward(worker, active, desktop.SignRequest))[0]);

        desktop.Broker.Account.Edit(state =>
        {
            string key = "Identity:" + desktop.Key.Id;
            if (deleted) state.Snapshot.Write(key, null, state.Data.Device);
            else
            {
                var competing = VaultSnapshot.Empty(state.VaultId);
                var row = state.Snapshot.Get(key)!;
                competing.Write(key, row with
                {
                    Values = new(row.Values) { ["privatekey"] = "unreviewed conflicting key" }
                }, Id());
                state.Snapshot.Merge(competing);
            }
            state.Data.Dirty = true;
        });

        desktop.Account.RefreshBroker();
        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, active, desktop.SignRequest));
        Assert.Throws<InvalidOperationException>(() => desktop.Launch());
        Assert.DoesNotContain(desktop.Picker().Keys, key => key.Id == desktop.Key.Id);
        Assert.Single(desktop.Confirmations);
    }

    [Fact]
    public async Task NativeForwardingCannotSignBeforeItsOwnAgentConnectionIsPrepared()
    {
        var key = AgentCodecTests.Identity with { Id = Id() };
        var signer = AgentCodec.Create([key], _ => key);
        var streams = new List<FixtureAgent>();
        using var desktop = new Desktop(connect: (_, token) =>
        {
            var stream = new FixtureAgent(signer);
            streams.Add(stream);
            return stream.Connect(token);
        });
        using var worker = new PipePair();
        var choice = new ForwardChoice(AgentMode.Selected, [signer.Keys.Single().Fingerprint], new(AgentSource.System));
        desktop.Save(desktop.GrantInput with { Choice = choice });
        var active = desktop.Launch();
        await desktop.Approve(worker, active);

        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, active, [11]));
        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, active, desktop.SignRequest));

        await desktop.Broker.PrepareForward(active.Id, Ct);
        Assert.Equal(14, (await desktop.Forward(worker, active, desktop.SignRequest))[0]);
        desktop.Save(desktop.GrantInput with { Choice = ForwardChoice.Off });
        Assert.All(streams, stream => Assert.False(stream.CanRead));
        Assert.Equal(new byte[] { 5 }, await desktop.Forward(worker, active, desktop.SignRequest));
    }

    [Fact]
    public async Task RevokingWhileANativeAgentConnectsDisposesTheLateConnection()
    {
        var key = AgentCodecTests.Identity with { Id = Id() };
        var signer = AgentCodec.Create([key], _ => key);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streams = new List<FixtureAgent>();
        using var desktop = new Desktop(connect: async (_, token) =>
        {
            var stream = new FixtureAgent(signer);
            streams.Add(stream);
            var agent = await stream.Connect(token);
            if (streams.Count == 2)
            {
                arrived.TrySetResult();
                // Model a provider that returns after cancellation. The broker
                // must dispose that late result instead of adopting it.
                await release.Task.WaitAsync(Ct);
            }
            return agent;
        });
        var choice = new ForwardChoice(AgentMode.Selected, [signer.Keys.Single().Fingerprint], new(AgentSource.System));
        desktop.Save(desktop.GrantInput with { Choice = choice });
        var active = desktop.Launch();
        var preparing = desktop.Broker.PrepareForward(active.Id, Ct);
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            desktop.Save(desktop.GrantInput with { Choice = ForwardChoice.Off });
        }
        finally { release.TrySetResult(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
        Assert.All(streams, stream => Assert.False(stream.CanRead));
        Assert.False(desktop.Launch().Start!.ForwardAgent);
    }
}
