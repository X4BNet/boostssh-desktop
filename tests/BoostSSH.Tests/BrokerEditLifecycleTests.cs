using System.Collections.Concurrent;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class BrokerEditLifecycleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private const string Pin = "482913";
    private static string Id() => Guid.NewGuid().ToString();

    private sealed class Peer : IDisposable
    {
        private readonly PipePair pipe = new();
        internal readonly BrokerChannel Control;
        internal readonly BrokerChannel Client;
        internal Peer()
        {
            Control = new(pipe.A);
            Client = new(pipe.B);
            Client.Listen((_, _) => throw new InvalidOperationException("Unexpected desktop callback."));
        }
        public void Dispose() { Client.Dispose(); Control.Dispose(); pipe.Dispose(); }
    }

    private sealed class Approval
    {
        internal readonly TaskCompletionSource<string> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Ask(string message)
        {
            Entered.TrySetResult(message);
            return Decision.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct).GetAwaiter().GetResult();
        }
    }

    private sealed class Desktop : IAsyncDisposable
    {
        private readonly ProfileFixture profile = new();
        private readonly List<Peer> peers = [];
        private readonly Profiles window;
        internal readonly CredentialBroker Broker;
        internal readonly Peer Original;
        internal readonly Account Account;
        internal readonly ConcurrentQueue<string> Confirmations = new();
        internal Approval? Pending;
        internal Peer Current { get; private set; } = null!;
        internal SyncState Stored => Broker.Account.State;
        internal byte[] Durable => profile.Store.Get<byte[]>("vault")!;

        internal Desktop()
        {
            Broker = new(profile.Store)
            {
                Confirm = message =>
                {
                    Confirmations.Enqueue(message);
                    return Pending?.Ask(message) ?? true;
                }
            };
            Original = Replace();
            window = new(Original.Client);
            Account = new(window) { AutoSchedule = false };
            Account.RefreshBroker();
        }
        internal Peer Replace()
        {
            var peer = new Peer();
            peers.Add(peer);
            Broker.Attach(peer.Control);
            return Current = peer;
        }
        internal SyncedConnection Save()
        {
            var identity = new SyncedIdentity(Id(), "Saved login", "tester", Password: "synthetic-edit-secret");
            var target = new SyncedConnection(Id(), "Saved destination", "trusted.invalid", IdentityId: identity.Id);
            Account.Edit(state => { state.Upsert(identity); state.Upsert(target); });
            window.Set("pin", LockCode.Create(Pin));
            Assert.Empty(Confirmations);
            return Assert.Single(Account.State.Connections);
        }
        internal async Task<Task<AccountView>> BeginEdit(SyncedConnection target)
        {
            Pending = new();
            var operation = Original.Client.Request<AccountView>("edit", new EditBatch(Account.Revision,
                [WindowEdit.Capture(new SyncedGroup(Id(), "Part of the same edit")),
                 WindowEdit.Capture(target with { Host = "changed.invalid" })]), Ct);
            var prompt = await Pending.Entered.Task.WaitAsync(Limit, Ct);
            Assert.Contains("changed.invalid", prompt);
            Assert.DoesNotContain("synthetic-edit-secret", prompt);
            return operation;
        }
        internal async Task WaitForIdle(CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Limit);
            while (true)
            {
                var view = await Current.Client.Request<AccountView>("view", token: deadline.Token);
                try
                {
                    // This invalid edit never publishes or invalidates tickets.
                    // Reaching validation means the prior edit left the serial
                    // operation gate, even if its wire reply was canceled.
                    await Current.Client.Request<AccountView>("edit",
                        new EditBatch(view.Revision, [WindowEdit.Capture(0)]), deadline.Token);
                    Assert.Fail("The broker accepted an unknown edit type.");
                }
                catch (InvalidOperationException error) when (error.Message == "Unknown profile edit.") { return; }
                catch (InvalidOperationException error) when (error.Message.StartsWith("Sync in progress.", StringComparison.Ordinal)
                    || error.Message.StartsWith("The address book changed.", StringComparison.Ordinal)) { }
                await Task.Delay(10, deadline.Token);
            }
        }
        public async ValueTask DisposeAsync()
        {
            Pending?.Decision.TrySetResult(false);
            if (Current.Client.Closed.IsCancellationRequested) Replace();
            Assert.True(await Current.Client.Request<bool>("unlock", Pin).WaitAsync(Limit));
            await WaitForIdle(CancellationToken.None);
            Account.Dispose();
            window.Dispose();
            Broker.Dispose();
            foreach (var peer in peers) peer.Dispose();
            profile.Dispose();
        }
    }

    private static async Task<T> Request<T>(Peer peer, string method, object? value = null) =>
        await peer.Client.Request<T>(method, value, Ct).WaitAsync(Limit, Ct);

    [Theory]
    [InlineData("none", false)]
    [InlineData("lock", false)]
    [InlineData("lock", true)]
    [InlineData("lock-unlock", false)]
    [InlineData("lock-unlock", true)]
    [InlineData("replace", false)]
    [InlineData("replace", true)]
    [InlineData("replace-unlock", true)]
    [InlineData("close", false)]
    [InlineData("close", true)]
    public async Task RevocationOrDenialLeavesThePendingWireEditUncommitted(string lifecycle, bool approve)
    {
        await using var desktop = new Desktop();
        var target = desktop.Save();
        var before = desktop.Stored.Export();
        var durable = desktop.Durable;
        var revision = desktop.Account.Revision;
        var session = Guid.NewGuid();
        var ticket = await Request<string>(desktop.Original, "issue", new LoginRequest(session, target, revision));
        var operation = await desktop.BeginEdit(target);
        var current = desktop.Original;
        (Guid Session, string Ticket)? fresh = null;

        if (lifecycle.StartsWith("lock", StringComparison.Ordinal))
            Assert.True(await Request<bool>(current, "lock"));
        else if (lifecycle.StartsWith("replace", StringComparison.Ordinal))
        {
            current = desktop.Replace();
            Assert.True(desktop.Original.Control.Closed.IsCancellationRequested);
        }
        else if (lifecycle == "close")
        {
            desktop.Original.Client.Dispose();
            await WaitForLock(desktop.Broker);
        }

        if (lifecycle != "none")
            Assert.Throws<InvalidOperationException>(() => desktop.Broker.View());
        if (lifecycle.EndsWith("-unlock", StringComparison.Ordinal))
        {
            Assert.True(await Request<bool>(current, "unlock", Pin));
            var freshSession = Guid.NewGuid();
            fresh = (freshSession, await Request<string>(current, "issue", new LoginRequest(freshSession, target, revision)));
        }
        Assert.Equal(durable, desktop.Durable);
        desktop.Pending!.Decision.SetResult(approve);

        var error = await Record.ExceptionAsync(() => operation.WaitAsync(Limit, Ct));
        if (lifecycle.StartsWith("replace", StringComparison.Ordinal) || lifecycle == "close")
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.IsType<InvalidOperationException>(error);

        // A canceled wire wait can precede handler completion. Establish a
        // current observer and drain using rejected, nonmutating wire work.
        if (lifecycle == "close") current = desktop.Replace();
        if (lifecycle != "none" && !lifecycle.EndsWith("-unlock", StringComparison.Ordinal))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Request<AccountView>(current, "view"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Request<string>(current, "issue",
                new LoginRequest(Guid.NewGuid(), target, revision)));
            Assert.True(await Request<bool>(current, "unlock", Pin));
        }
        await desktop.WaitForIdle(Ct);

        Assert.Single(desktop.Confirmations);
        Assert.Equal(before, desktop.Stored.Export());
        Assert.Equal(durable, desktop.Durable);
        Assert.Equal(target, Assert.Single(desktop.Stored.Connections));
        Assert.Empty(desktop.Stored.Groups);
        Assert.Equal(revision, (await Request<AccountView>(current, "view")).Revision);
        if (lifecycle == "none")
            Assert.Equal(target.Host, desktop.Broker.Redeem(new(Op.Open, session, ticket)).Start!.Host);
        else
            Assert.Throws<InvalidOperationException>(() => desktop.Broker.Redeem(new(Op.Open, session, ticket)));
        if (fresh is { } valid)
            Assert.Equal(target.Host, desktop.Broker.Redeem(new(Op.Open, valid.Session, valid.Ticket)).Start!.Host);
    }

    [Fact]
    public async Task AnUnrevokedApprovalCommitsTheWholeEditAndInvalidatesOldTickets()
    {
        await using var desktop = new Desktop();
        var target = desktop.Save();
        var revision = desktop.Account.Revision;
        var session = Guid.NewGuid();
        var ticket = await Request<string>(desktop.Original, "issue", new LoginRequest(session, target, revision));
        var operation = await desktop.BeginEdit(target);
        desktop.Pending!.Decision.SetResult(true);

        var view = await operation.WaitAsync(Limit, Ct);

        Assert.True(view.Revision > revision);
        Assert.Equal(target with { Host = "changed.invalid" }, Assert.Single(desktop.Stored.Connections));
        Assert.Single(desktop.Stored.Groups);
        Assert.Equal("synthetic-edit-secret", Assert.Single(desktop.Stored.Identities).Password);
        var durable = SyncState.Import(desktop.Durable);
        Assert.Equal(desktop.Stored.Export(), durable.Export());
        Assert.Throws<InvalidOperationException>(() => desktop.Broker.Redeem(new(Op.Open, session, ticket)));
    }

    [Fact]
    public async Task AChangedStartingStateCannotBeOverwrittenByThePendingApproval()
    {
        await using var desktop = new Desktop();
        var target = desktop.Save();
        var operation = await desktop.BeginEdit(target);
        var concurrent = new SyncedGroup(Id(), "Trusted update while approval is pending");
        desktop.Broker.Account.Edit(state => state.Upsert(concurrent));
        var before = desktop.Stored.Export();
        var durable = desktop.Durable;
        var revision = desktop.Broker.View().Revision;
        desktop.Pending!.Decision.SetResult(true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => operation.WaitAsync(Limit, Ct));

        Assert.Equal(before, desktop.Stored.Export());
        Assert.Equal(durable, desktop.Durable);
        Assert.Equal(target, Assert.Single(desktop.Stored.Connections));
        Assert.Equal(concurrent, Assert.Single(desktop.Stored.Groups));
        Assert.Equal(revision, (await Request<AccountView>(desktop.Original, "view")).Revision);
    }

    [Fact]
    public async Task AnEmptyDesktopEditDoesNotPromptOrInvalidateTickets()
    {
        await using var desktop = new Desktop();
        var target = desktop.Save();
        var durable = desktop.Durable;
        var revision = desktop.Account.Revision;
        var session = Guid.NewGuid();
        var ticket = await Request<string>(desktop.Original, "issue", new LoginRequest(session, target, revision));

        desktop.Account.Edit(_ => { });

        Assert.Empty(desktop.Confirmations);
        Assert.Equal(durable, desktop.Durable);
        Assert.Equal(revision, desktop.Account.Revision);
        Assert.Equal(target.Host, desktop.Broker.Redeem(new(Op.Open, session, ticket)).Start!.Host);
    }

    private static async Task WaitForLock(CredentialBroker broker)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(Limit);
        while (true)
        {
            try { broker.View(); }
            catch (InvalidOperationException) { return; }
            await Task.Delay(10, deadline.Token);
        }
    }
}
