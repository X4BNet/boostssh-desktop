namespace BoostSSH.Sync.Tests;

public class ConflictTests
{
    private static string Id() => Guid.NewGuid().ToString();

    private static void Concurrent(SyncState state, string key, VaultRow? row)
    {
        var fork = VaultSnapshot.Empty(state.VaultId);
        fork.Write(key, row, Id());
        state.Snapshot.Merge(fork);
    }

    [Fact]
    public void RejectsStaleReviewAndDoesNotExposeIdentitySecrets()
    {
        var state = SyncState.CreateLocal();
        var login = new SyncedIdentity(Id(), "Known login", "Name", "sensitive", "private", "passphrase");
        state.Upsert(login);
        var key = "Identity:" + login.Id;
        Concurrent(state, key, new(login.Id, 0, new() { ["username"] = "Other", ["password"] = "sensitive" }));
        var reviewed = Assert.Single(state.ReviewConflicts());
        Assert.All(reviewed.Choices, c => Assert.DoesNotContain("sensitive", c.Label));
        Assert.Throws<InvalidOperationException>(() => state.Resolve(reviewed, "absent"));
        Concurrent(state, key, null);
        Assert.Throws<InvalidOperationException>(() => state.Resolve(reviewed, "delete"));
        var latest = Assert.Single(state.ReviewConflicts());
        state.Resolve(latest, latest.Choices.Single(c => c.Deleted).Dot);
        Assert.Empty(state.Identities);
        Assert.Empty(state.Conflicts);
        Assert.Throws<InvalidOperationException>(() => state.Resolve(latest, "delete"));
    }

    [Fact]
    public void RestoresDeletedProfileWithItsLiveLoginAndForwardUsingFreshIds()
    {
        var state = SyncState.CreateLocal();
        var profile = new SyncedConnection(Id(), "Work", "a.test", Username: "A");
        state.Upsert(profile);
        state.Upsert(new SyncedForward(Id(), "Web", profile.Id, "localhost", 8000, 80));
        Concurrent(state, "Connection:" + profile.Id, null);
        var conflict = state.ReviewConflicts().Single(c => c.Key.StartsWith("Connection:", StringComparison.Ordinal));
        Assert.Empty(state.Connections);
        state.Resolve(conflict, conflict.Choices.Single(c => !c.Deleted).Dot);
        var restored = Assert.Single(state.Connections);
        Assert.NotEqual(profile.Id, restored.Id);
        Assert.Equal(profile.Username, restored.Username);
        Assert.Equal(restored.Id, Assert.Single(state.Forwards).ConnectionId);
        Assert.Equal(VaultSnapshot.PrimaryId(restored.Id), Assert.Single(state.Snapshot.Rows("ConnectionIdentity")).Id);
        Assert.Empty(state.Conflicts);
        state.Snapshot.Validate();
    }

    [Fact]
    public void ExplicitlyRepairsOptionalJumpButRequiresMissingMandatoryParents()
    {
        var state = SyncState.CreateLocal();
        string id = Id(), orphan = Id();
        state.Snapshot.Write("Connection:" + id, new(id, 0, new() { ["via"] = Id() }), state.Data.Device);
        var review = Assert.Single(state.ReviewConflicts());
        var branch = Assert.Single(review.Choices);
        Assert.Contains("remove invalid jump", branch.Label);
        state.Resolve(review, branch.Dot);
        Assert.Null(Assert.Single(state.Connections).ViaId);
        state.Snapshot.Write("ConnectionIdentity:" + orphan, new(orphan, 0, new()
            { ["connection"] = id, ["identity"] = Id() }), state.Data.Device);
        review = Assert.Single(state.ReviewConflicts());
        Assert.Throws<InvalidOperationException>(() => state.Resolve(review, review.Choices[0].Dot));
        state.Resolve(review, "delete");
        Assert.Empty(state.Conflicts);
    }

    [Fact]
    public void RestoringACollectionLinkKeepsItsTeamId()
    {
        var state = SyncState.CreateLocal();
        var link = new CollectionLink(Id(), "Shared", "folder", 1, "synthetic");
        state.AddLink(link);
        Concurrent(state, "CollectionLink:" + link.Id, null);
        var review = Assert.Single(state.ReviewConflicts());
        state.Resolve(review, review.Choices.Single(c => !c.Deleted).Dot);

        Assert.Equal(link.Id, Assert.Single(state.Copy().Collections).Id);
        Assert.Empty(state.Conflicts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CollectionDepartureOnlyRetiresPrivateAssignmentsAfterReview(bool keep)
    {
        var state = SyncState.CreateLocal();
        var link = new CollectionLink(Id(), "Shared", "folder", 1, "synthetic");
        string connection = Id(), login = Id(), binding = "DriveIdentityBinding:" + connection;
        state.AddLink(link);
        state.Upsert(new SyncedIdentity(login, "Personal", "alice"));
        state.Snapshot.Write(binding, new(connection, 0, new() { ["identity"] = login }), state.Data.Device);
        state.Data.Teams[link.Id] = new TeamJournal
        {
            Folder = link.Parent, Epoch = link.Epoch, HeaderDigest = "saved", Members = [connection]
        };
        Concurrent(state, "CollectionLink:" + link.Id, null);
        state.RetireDepartedCollections();
        Assert.Empty(state.Collections);
        Assert.Equal(login, state.Snapshot.Get(binding)?.Get("identity"));
        Assert.True(state.Data.Teams.ContainsKey(link.Id));

        var review = Assert.Single(state.ReviewConflicts());
        state.Resolve(review, review.Choices.Single(c => c.Deleted != keep).Dot);
        var saved = state.Copy();
        Assert.Equal(keep, saved.Collections.Any(c => c.Id == link.Id));
        Assert.Equal(keep, saved.Data.Teams.ContainsKey(link.Id));
        Assert.Equal(keep ? login : null, saved.Snapshot.Get(binding)?.Get("identity"));
        Assert.Empty(saved.Conflicts);
    }

    [Fact]
    public void RestoringADeletedPreferenceKeepsItsFieldAndValueAddressable()
    {
        var state = SyncState.CreateLocal();
        string profile = Id(), name = SyncState.ConnectionIconKey(profile);
        state.SetPreference(name, "server|⭐");
        var field = Assert.Single(state.Snapshot.Rows("ConfigField"));
        var value = Assert.Single(state.Snapshot.Rows("ConfigValue"));
        state.RemoveConnectionIcon(profile);
        Concurrent(state, "ConfigField:" + field.Id, field);
        Concurrent(state, "ConfigValue:" + value.Id, value);

        var reviews = state.ReviewConflicts();
        Assert.Equal(2, reviews.Count);
        foreach (var review in reviews)
            state.Resolve(review, review.Choices.Single(c => !c.Deleted).Dot);
        Assert.Equal("server|⭐", state.Copy().GetPreference(name));
        Assert.Empty(state.Data.DeviceRows);
        Assert.Empty(state.Conflicts);
    }

    [Fact]
    public void RestoredPrivateLoginStaysBoundToOriginalTeamConnection()
    {
        var state = SyncState.CreateLocal();
        string connection = Id(), identity = Id(), key = "DriveIdentityBinding:" + connection;
        state.Snapshot.Write(key, new(connection, 0, new() { ["identity"] = identity }), state.Data.Device);
        Concurrent(state, key, null);
        var review = Assert.Single(state.ReviewConflicts());
        string dot = review.Choices.Single(c => !c.Deleted).Dot;
        Assert.Throws<InvalidOperationException>(() => state.Resolve(review, dot));
        state.Upsert(new SyncedIdentity(identity, "Personal", "alice"));
        state.Resolve(review, dot);
        Assert.Equal(identity, state.Snapshot.Get(key)?.Get("identity"));
        Assert.Empty(state.Conflicts);
    }
}
