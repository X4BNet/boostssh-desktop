namespace BoostSSH.Sync.Tests;

public class MappingTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static SyncedConnection Connection(string name = "Main") => new(Id(), name, "host.test");
    private static SyncState Fork(SyncState state) => new(new LocalVault
    {
        Version = 1, Device = Id(), Snapshot = state.Copy().Snapshot
    });

    [Fact]
    public void ProfilesRoundTripIncludingLinkedSettingsAndPrivateLogin()
    {
        var state = SyncState.CreateLocal();
        var snippet = new SyncedSnippet(Id(), "Working directory", "cd /tmp", 4);
        var group = new SyncedGroup(Id(), "Development");
        var host = new SyncedHost(Id(), "host.test", "ed25519", "fixture", "public");
        var identity = new SyncedIdentity(Id(), "Team", "alice", "pw", "private", "pass", snippet.Id);
        var profile = new SyncedConnection(Id(), "Alice", "host.test", 22, "alice", "ssh", identity.Id,
            snippet.Id, GroupId: group.Id, BackspaceMode: 8);
        var forward = new SyncedForward(Id(), "Web", profile.Id, "localhost", 1080, 8080, 1, true, true, true);
        state.Upsert(snippet);
        state.Upsert(group);
        state.Upsert(host);
        state.Upsert(identity);
        state.Upsert(profile);
        state.Upsert(forward);
        state.SetPreference("terminal:type", "linux");
        state.SetPreference("theme:dark", "1");
        state.SetPreference("mosh:mosh-server", "mosh-server");
        Assert.Throws<ArgumentException>(() => state.SetPreference("terminal:FONT_SIZE", "10"));
        Assert.Throws<ArgumentException>(() => state.SetPreference("session:cache", "private"));
        var copy = SyncState.Import(state.Export());
        Assert.Equal(profile, Assert.Single(copy.Connections));
        Assert.Equal(identity, Assert.Single(copy.Identities));
        Assert.Equal(snippet, Assert.Single(copy.Snippets));
        Assert.Equal(group, Assert.Single(copy.Groups));
        Assert.Equal(host, Assert.Single(copy.Hosts));
        Assert.Equal(forward, Assert.Single(copy.Forwards));
        Assert.Equal("linux", copy.GetPreference("terminal:type"));
        Assert.Null(copy.GetPreference("session:cache"));
        Assert.Empty(copy.Conflicts);
        Assert.Empty(copy.BlockedConnections);
        copy.Upsert(profile);
        copy.Upsert(identity);
        copy.SetPreference("theme:dark", "1");
        Assert.Equal(state.Export(), copy.Export());
        copy.Upsert(identity with { Password = "", Passphrase = "new" });
        Assert.Equal("", Assert.Single(copy.Identities).Password);
        Assert.Throws<InvalidOperationException>(() => copy.Upsert(profile with { Protocol = "local" }));
        copy.DeleteConnection(profile.Id);
        copy.DeleteConnection(profile.Id);
        Assert.Empty(copy.Connections);
        Assert.Empty(copy.Forwards);
        Assert.Single(copy.Identities);
        Assert.Single(copy.Groups);
    }

    [Fact]
    public void LoginChangesArePerConnectionAndRespectLegacySignedUuidOrder()
    {
        var state = SyncState.CreateLocal();
        var profile = Connection();
        state.Upsert(profile);
        var first = new SyncedIdentity(Id(), "First", "a");
        var second = new SyncedIdentity(Id(), "Second", "b");
        state.Upsert(first);
        state.Upsert(second);
        void Legacy(string id, string identity) =>
            state.Snapshot.Write("ConnectionIdentity:" + id,
                new(id, 1, new() { ["connection"] = profile.Id, ["identity"] = identity }), state.Data.Device);
        Legacy("00000000-0000-4000-8000-000000000004", second.Id);
        Legacy("FFFFFFFF-0000-4000-8000-000000000003", first.Id);
        Assert.Equal("a", Assert.Single(state.Connections).Username);
        state.Upsert(profile with { IdentityId = second.Id });
        Assert.Equal("b", Assert.Single(state.Connections).Username);
        Assert.Equal(3, state.Snapshot.Rows("ConnectionIdentity").Count());
        state.Upsert(profile);
        Assert.Empty(state.Snapshot.Rows("ConnectionIdentity"));
        Assert.Null(Assert.Single(state.Connections).IdentityId);
        state.Upsert(profile with { Username = "new" });
        Assert.Equal(3, state.Identities.Count);
        Assert.Equal("new", Assert.Single(state.Connections).Username);
    }

    [Fact]
    public void BlocksInvalidProtocolsMissingReferencesAndIncompatibleJumpRoutes()
    {
        var state = SyncState.CreateLocal();
        var origin = Connection();
        var hop = Connection();
        state.Upsert(hop);
        state.Upsert(origin with { ViaId = hop.Id, Protocol = "mosh", MoshCommand = "mosh-server new" });
        Assert.Contains(state.Connections, p => p.Protocol == "mosh" && p.MoshCommand == "mosh-server new");
        Assert.Throws<InvalidOperationException>(() => state.DeleteConnection(hop.Id));
        Assert.Throws<InvalidOperationException>(() => state.Upsert(hop with { Protocol = "telnet" }));
        Assert.Throws<ArgumentException>(() => state.Upsert(origin with { Protocol = "unknown" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => state.Upsert(origin with { Port = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => state.Upsert(origin with { Port = 65536 }));
        Assert.Throws<ArgumentException>(() => state.Upsert(origin with { ViaId = Id() }));
        Assert.Throws<ArgumentException>(() => state.Upsert(origin with { ViaId = origin.Id }));
        Assert.Throws<ArgumentException>(() => state.Upsert(origin with { ViaId = hop.Id, Protocol = "local" }));
        Assert.Throws<ArgumentException>(() => state.Upsert(hop with { ViaId = origin.Id }));
        Assert.Throws<ArgumentException>(() => state.Upsert(origin with { IdentityId = Id() }));
        Assert.Throws<ArgumentException>(() => state.Upsert(origin with { SnippetId = Id() }));
        Assert.Throws<ArgumentException>(() => state.Upsert(origin with { GroupId = Id() }));
        Assert.Throws<InvalidDataException>(() => state.Upsert(new SyncedGroup(hop.Id, "Duplicate")));
        var forward = new SyncedForward(Id(), "Port", origin.Id, "loopback", 1111, 2222);
        Assert.Throws<InvalidDataException>(() => state.Upsert(forward));
        Assert.Throws<InvalidDataException>(() => state.Upsert(forward with { ConnectionId = hop.Id, Mode = -1 }));
        Assert.Throws<InvalidDataException>(() => state.Upsert(forward with { ConnectionId = hop.Id, Mode = 3 }));
        state.Upsert(forward with { ConnectionId = hop.Id });
        Assert.False(Assert.Single(state.Forwards).OpenInBrowser);
        Assert.False(Assert.Single(state.Forwards).AutoStart);
        state.Upsert(origin with { Protocol = "telnet" });
        state.Upsert(Connection() with { Protocol = "local", Port = 0 });
        Assert.Contains(state.Connections, p => p.Protocol == "local");
        Assert.Contains(state.Connections, p => p.Protocol == "telnet");
        for (int i = 0; i < 8; i++)
        {
            var next = Connection() with { ViaId = hop.Id };
            state.Upsert(next);
            hop = next;
        }
        Assert.Throws<ArgumentException>(() => state.Upsert(Connection() with { ViaId = hop.Id }));
    }

    [Fact]
    public void EditingAnUpstreamJumpCannotPushADependentPastEightHops()
    {
        var state = SyncState.CreateLocal();
        var extra = Connection("New entry");
        var first = Connection("Existing entry");
        state.Upsert(extra);
        state.Upsert(first);
        var tail = first;
        for (int i = 0; i < 7; i++)
        {
            tail = Connection() with { ViaId = tail.Id };
            state.Upsert(tail);
        }
        var target = Connection("Destination") with { Protocol = "mosh", ViaId = tail.Id };
        state.Upsert(target);
        var before = state.Export();
        Assert.Throws<ArgumentException>(() => state.Upsert(first with { ViaId = extra.Id }));
        Assert.Equal(before, state.Export());
        Assert.Empty(state.Conflicts);

        state.DeleteConnection(target.Id);
        state.Upsert(first with { ViaId = extra.Id });
        Assert.Empty(state.Conflicts);
        Assert.Contains(first with { ViaId = extra.Id }, state.Connections);
    }

    [Fact]
    public void UnsafeForwardAndHostChangesStayUnavailableUntilReviewed()
    {
        var local = SyncState.CreateLocal();
        var host = new SyncedHost(Id(), "app.test", "ssh", "first", "test-key");
        var profile = Connection();
        var forward = new SyncedForward(Id(), "Site", profile.Id, "localhost", 8090, 80);
        local.Upsert(host);
        local.Upsert(profile);
        local.Upsert(forward);
        var other = Fork(local);
        local.Upsert(host with { Fingerprint = "one" });
        other.Upsert(host with { Fingerprint = "two" });
        local.Upsert(forward with { Host = "app.test" });
        other.Upsert(forward with { AutoStart = true });
        local.Snapshot.Merge(other.Snapshot);
        Assert.Empty(local.Forwards);
        Assert.Empty(local.Hosts);
        foreach (var conflict in local.ReviewConflicts())
            local.Resolve(conflict, conflict.Choices[0].Dot);
        Assert.Single(local.Forwards);
        Assert.Single(local.Hosts);
    }

    [Fact]
    public void ConflictingDestinationsBlockLaunchAndPropagateToDependents()
    {
        var state = SyncState.CreateLocal();
        var root = Connection("Root");
        var child = Connection("Child") with { ViaId = root.Id };
        state.Upsert(root);
        state.Upsert(child);
        var fork = Fork(state);
        fork.Upsert(root with { Host = "new-a.test" });
        state.Upsert(root with { Host = "new-b.test" });
        state.Snapshot.Merge(fork.Snapshot);
        Assert.Single(state.Conflicts);
        Assert.Contains(root.Id, state.BlockedConnections);
        Assert.Contains(child.Id, state.BlockedConnections);
        Assert.Throws<InvalidOperationException>(() => state.Upsert(root));
    }

    [Fact]
    public void ConcurrentCosmeticConflictsStayVisibleAndReadOnly()
    {
        var state = SyncState.CreateLocal();
        var profile = Connection();
        state.Upsert(profile);
        var fork = Fork(state);
        state.Upsert(profile with { Name = "Windows" });
        fork.Upsert(profile with { Name = "Phone" });
        state.Snapshot.Merge(fork.Snapshot);
        Assert.Single(state.Conflicts);
        Assert.Empty(state.BlockedConnections);
        Assert.Throws<InvalidOperationException>(() => state.Upsert(profile));
        fork.Snapshot.Merge(state.Snapshot);
        Assert.Equal(state.Connections, fork.Connections);
    }

    [Fact]
    public void ConflictingPrimaryAssignmentsAndAccountChangesRemainBlocked()
    {
        var state = SyncState.CreateLocal();
        var profile = Connection();
        state.Upsert(profile);
        var fork = Fork(state);
        state.Upsert(profile with { Username = "Alice" });
        fork.Upsert(profile with { Username = "Bob" });
        state.Snapshot.Merge(fork.Snapshot);
        Assert.Equal(profile.Id, Assert.Single(state.BlockedConnections));
        Assert.StartsWith("ConnectionIdentity:", Assert.Single(state.Conflicts));
        var alice = state.Identities.Single(i => i.Username == "Alice");
        var secondary = Connection() with { IdentityId = alice.Id };
        state.Upsert(secondary);
        fork = Fork(state);
        state.Upsert(alice with { Password = "First" });
        fork.Upsert(alice with { Password = "Second" });
        state.Snapshot.Merge(fork.Snapshot);
        Assert.Contains(secondary.Id, state.BlockedConnections);
    }

    [Fact]
    public void OrphansAndConcurrentCyclesAreRetainedForReview()
    {
        var state = SyncState.CreateLocal();
        var root = Connection();
        var child = Connection();
        state.Upsert(root);
        state.Upsert(child);
        var fork = Fork(state);
        state.Upsert(root with { ViaId = child.Id });
        fork.Upsert(child with { ViaId = root.Id });
        state.Snapshot.Merge(fork.Snapshot);
        Assert.Equal(2, state.BlockedConnections.Count);
        Assert.Equal(2, state.Conflicts.Count);
        string missing = Id();
        void Orphan(string type, string field)
        {
            string id = Id();
            state.Snapshot.Write(type + ":" + id, new(id, 0, new() { [field] = missing }), state.Data.Device);
        }
        Orphan("Identity", "snippet");
        Orphan("Connection", "group");
        Orphan("Connection", "snippet");
        Orphan("ConnectionIdentity", "connection");
        Orphan("ConnectionIdentity", "identity");
        Orphan("ConnectionGroupMembership", "connection");
        Orphan("ConnectionGroupMembership", "group");
        Orphan("PortForward", "connection");
        Orphan("ConfigValue", "field");
        Assert.Equal(11, state.Conflicts.Count);
        Assert.Contains(missing, state.BlockedConnections);
    }
}
