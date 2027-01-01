namespace BoostSSH.Sync.Tests;

public class ReviewBoundaryTests
{
    private static string Id() => Guid.NewGuid().ToString();

    private static string Add(SyncState state, string type, params (string Name, string Value)[] fields)
    {
        string id = Id();
        state.Snapshot.Write(type + ":" + id, new(id, 0, fields.ToDictionary(p => p.Name, p => (string?)p.Value)),
            state.Data.Device);
        return id;
    }

    private static void Race(SyncState state, string type, string id, VaultRow? alternative)
    {
        var incoming = VaultSnapshot.Empty(state.VaultId);
        incoming.Write(type + ":" + id, alternative, Id());
        state.Snapshot.Merge(incoming);
    }

    [Fact]
    public void OlderSparseRowsGetDesktopDefaultsWithoutGeneratingEdits()
    {
        var state = SyncState.CreateLocal();
        string profile = Add(state, "Connection", ("address", "legacy.test"));
        Add(state, "ConnectionIdentity", ("connection", profile));
        Add(state, "Snippet");
        Add(state, "ConnectionGroup");
        Add(state, "PortForward", ("connection", profile));
        Add(state, "Host");
        Add(state, "Identity", ("username", "legacy"));
        var copy = state.Copy();
        var connection = Assert.Single(copy.Connections);
        Assert.Empty(connection.Name);
        Assert.Equal("legacy.test", connection.Host);
        Assert.Null(connection.IdentityId);
        Assert.Equal("legacy", Assert.Single(copy.Identities).Name);
        Assert.Equal("", Assert.Single(copy.Groups).Name);
        Assert.Equal("", Assert.Single(copy.Snippets).Content);
        var host = Assert.Single(copy.Hosts);
        Assert.Equal(("", "", "", ""), (host.Hostname, host.Type, host.Fingerprint, host.Key));
        var forward = Assert.Single(copy.Forwards);
        Assert.Equal(("", "", false), (forward.Name, forward.Host, forward.AutoStart));
        Assert.Equal(state.Export(), copy.Export());
    }

    [Fact]
    public void EditingTheHostPreservesBothOmittedAndExplicitMatchingNicknames()
    {
        var state = SyncState.CreateLocal();
        string implicitName = Add(state, "Connection", ("address", "before.test"));
        string explicitName = Add(state, "Connection", ("address", "before.test"), ("nickname", "before.test"));
        foreach (var profile in state.Connections) state.Upsert(profile with { Host = "after.test" });

        var copy = state.Copy();
        Assert.Null(copy.Snapshot.Get("Connection:" + implicitName)!.Get("nickname"));
        Assert.Equal("before.test", copy.Snapshot.Get("Connection:" + explicitName)!.Get("nickname"));
        Assert.All(copy.Connections, profile => Assert.Equal("after.test", profile.Host));
    }

    [Fact]
    public async Task RecoveryRetainsLocalCountersButIgnoresDeletionOfAnActiveRemoteRow()
    {
        using var drive = new TestDrive();
        var remote = await drive.Client.CreateAsync(DriveSyncClient.NewRecoveryCode());
        string live = Add(remote, "Connection"), deleted = Add(remote, "Connection");
        remote.DeleteConnection(deleted);
        remote.Data.DeviceRows.Clear();
        var local = SyncState.CreateLocal();
        string absent = Id(), other = Id();
        foreach (var id in new[] { live, deleted, absent })
            local.Data.DeviceRows["DeletedItem:" + id] = new(id, 1, []);
        foreach (var id in new[] { live, other })
        {
            var counter = Id();
            local.Data.DeviceRows["ConnectionCounter:" + counter] = new(counter, 2, new() { ["connection"] = id });
        }
        remote.MergeLocal(local);
        Assert.DoesNotContain("DeletedItem:" + live, remote.Data.DeviceRows.Keys);
        Assert.Contains("DeletedItem:" + deleted, remote.Data.DeviceRows.Keys);
        Assert.Contains("DeletedItem:" + absent, remote.Data.DeviceRows.Keys);
        remote.DeleteConnection(live);
        var retained = Assert.Single(remote.Data.DeviceRows, p => p.Key.StartsWith("ConnectionCounter:"));
        Assert.Equal(other, retained.Value.Get("connection"));
    }

    [Fact]
    public void ReviewLabelsIdentifySettingsGroupsAndCommandsWithoutIncludingPrivateContent()
    {
        var state = SyncState.CreateLocal();
        string snippet = Add(state, "Snippet", ("name", "Greeting"), ("content", "private text"));
        string group = Add(state, "ConnectionGroup", ("name", "Servers"));
        string field = Add(state, "ConfigField", ("name", "terminal:theme"));
        string value = Add(state, "ConfigValue", ("field", field), ("value", "1"));
        string person = Add(state, "Identity", ("username", "First"), ("snippet", snippet));
        Race(state, "Snippet", snippet, new(snippet, 0, new() { ["content"] = "private text" }));
        Race(state, "ConnectionGroup", group, new(group, 0, new() { ["name"] = "Second" }));
        Race(state, "ConfigField", VaultSnapshot.FieldId("terminal:theme"),
            new(VaultSnapshot.FieldId("terminal:theme"), 0,
                new() { ["name"] = "terminal:theme", ["defaultValue"] = "7" }));
        Race(state, "ConfigValue", VaultSnapshot.ValueId("terminal:theme"),
            new(VaultSnapshot.ValueId("terminal:theme"), 0,
                new() { ["field"] = VaultSnapshot.FieldId("terminal:theme"), ["value"] = "2" }));
        Race(state, "Identity", person, new(person, 0, new() { ["username"] = "Second" }));
        var reviews = state.ReviewConflicts();
        Assert.Equal(5, reviews.Count);
        var labels = reviews.SelectMany(r => r.Choices).Select(c => c.Label).ToList();
        Assert.Contains(labels, label => label.StartsWith("Servers"));
        Assert.Contains(labels, label => label.StartsWith("Greeting"));
        Assert.Contains(labels, label => label.StartsWith("terminal:theme"));
        Assert.Contains(labels, label => label.StartsWith("ConfigValue"));
        Assert.DoesNotContain(labels, label => label.Contains("private text"));
        var identity = reviews.Single(r => r.Key == "Identity:" + person);
        state.Resolve(identity, identity.Choices.Single(c => c.Label.StartsWith("First")).Dot);
        Assert.Equal(snippet, Assert.Single(state.Identities).SnippetId);
        Assert.Throws<InvalidOperationException>(() => state.Resolve(new("Snippet:" + value, []), "delete"));
    }

    [Fact]
    public void ChosenRouteKeepsValidJumpAndOptionalParents()
    {
        var state = SyncState.CreateLocal();
        string jump = Add(state, "Connection", ("address", "jump.test"));
        string group = Add(state, "ConnectionGroup");
        string snippet = Add(state, "Snippet");
        string target = Add(state, "Connection", ("address", "app.test"), ("snippet", snippet),
            ("group", group), ("via", jump));
        Race(state, "Connection", target, new(target, 0, new() { ["address"] = "other.test" }));
        var review = Assert.Single(state.ReviewConflicts());
        var selected = review.Choices.Single(c => c.Label.Contains("via jump.test"));
        Assert.Throws<InvalidOperationException>(() => state.PreviewPublication(target));
        state.Resolve(review, selected.Dot);
        var retained = state.Connections.Single(c => c.Id == target);
        Assert.Equal((jump, group, snippet), (retained.ViaId, retained.GroupId, retained.SnippetId));
        Assert.Empty(state.BlockedConnections);
    }

    [Fact]
    public void DeletedProfileRestoresItsOwnMembershipButLeavesUnrelatedChildrenAlone()
    {
        var state = SyncState.CreateLocal();
        string selected = Add(state, "Connection"), other = Add(state, "Connection");
        string group = Add(state, "ConnectionGroup");
        string login = Add(state, "Identity", ("nickname", "Test"));
        Add(state, "ConnectionGroupMembership", ("connection", selected), ("group", group));
        string retained = Add(state, "ConnectionGroupMembership", ("connection", other), ("group", group));
        string link = Add(state, "ConnectionIdentity", ("connection", selected), ("identity", login));
        Race(state, "ConnectionIdentity", link, null);
        Assert.Contains(selected, state.BlockedConnections);
        Race(state, "Connection", selected, null);
        var profile = state.ReviewConflicts().Single(r => r.Key == "Connection:" + selected);
        state.Resolve(profile, profile.Choices.Single(c => !c.Deleted).Dot);
        var recovered = state.Connections.Single(c => c.Id != other);
        Assert.Equal(login, recovered.IdentityId);
        var groups = state.Snapshot.Rows("ConnectionGroupMembership").ToList();
        Assert.Contains(groups, r => r.Id == retained && r.Get("connection") == other);
        Assert.Contains(groups, r => r.Get("connection") == recovered.Id && r.Get("group") == group);
        Assert.Empty(state.Conflicts);
    }

    [Fact]
    public void EquivalentIdentityEditsRemainUsableInTheWindow()
    {
        var state = SyncState.CreateLocal();
        var id = Add(state, "Identity", ("username", "alice"), ("password", "fixture"));
        string host = Add(state, "Connection", ("address", "test.local"));
        Add(state, "ConnectionIdentity", ("connection", host), ("identity", id));
        var row = state.Snapshot.Get("Identity:" + id)!;
        Race(state, "Identity", id, row);
        Assert.Empty(state.Conflicts);

        var window = SyncState.Import(state.WindowProjection().Export());
        Assert.Empty(window.Conflicts);
        Assert.DoesNotContain(host, window.BlockedConnections);
        var draft = Assert.Single(window.Identities);
        Assert.StartsWith(SyncState.Saved, draft.Password);
        Assert.Equal("fixture", state.RestoreFields(draft).Password);

        Race(state, "Identity", id, row with { Values = new(row.Values) { ["password"] = "changed" } });
        var changed = state.WindowProjection();
        Assert.Single(changed.Conflicts);
        Assert.Contains(host, changed.BlockedConnections);
    }

    [Fact]
    public void EmptyAndOmittedFieldsRemainDistinctWhenTheBrokerRequiresReview()
    {
        var state = SyncState.CreateLocal();
        var id = Add(state, "Identity", ("username", "alice"));
        var row = state.Snapshot.Get("Identity:" + id)!;
        Race(state, "Identity", id, row with { Values = new(row.Values) { ["password"] = "" } });
        Assert.Single(state.Conflicts);
        Assert.Equal(state.Conflicts, SyncState.Import(state.WindowProjection().Export()).Conflicts);
    }

    [Fact]
    public void EquivalentTeamLinksStayListedInTheWindow()
    {
        var state = SyncState.CreateLocal();
        var id = Id();
        state.AddLink(new(id, "Team", "folder", 1, "fixture"));
        Race(state, "CollectionLink", id, state.Snapshot.Get("CollectionLink:" + id));
        Assert.Single(state.Collections);
        Assert.Equal(state.Collections, SyncState.Import(state.WindowProjection().Export()).Collections);
    }

    [Fact]
    public void PrivateBindingAndSharedIdentityConflictsBlockDependentHops()
    {
        var personal = SyncState.CreateLocal();
        var team = SyncState.CreateLocal();
        string hop = Add(team, "Connection");
        string target = Add(team, "Connection", ("via", hop));
        string identity = Add(personal, "Identity", ("nickname", "Personal"));
        var binding = new VaultRow(hop, 1, new() { ["identity"] = identity });
        personal.Snapshot.Write("DriveIdentityBinding:" + hop, binding, personal.Data.Device);
        Race(personal, "DriveIdentityBinding", hop, null);
        var folder = new DriveStore.Folder("team", "Team", "application/vnd.google-apps.folder", new(false, false));
        var view = new TeamView(new(team.VaultId, "Team", "team", 1), folder, team, personal);
        Assert.Contains(hop, view.BlockedConnections);
        Assert.Contains(target, view.BlockedConnections);
        Assert.Empty(view.Identities);
    }

    [Fact]
    public void DuplicateRevisionsAndCrossTypeUuidReuseFailBeforeProjection()
    {
        var state = SyncState.CreateLocal();
        string id = Add(state, "Connection");
        var revisions = state.Snapshot.Records["Connection:" + id];
        revisions.Add(revisions[0]);
        Assert.Throws<InvalidDataException>(state.Snapshot.Validate);
        revisions.RemoveAt(1);
        state.Snapshot.Write("Host:" + id, new(id, 0, []), state.Data.Device);
        Assert.Throws<InvalidDataException>(state.Snapshot.Validate);
        var unsupported = new LocalVault { Version = 2, Device = Id(), Snapshot = VaultSnapshot.Empty(Id()) };
        Assert.Throws<InvalidDataException>(() => SyncState.Import(Wire.Encode(unsupported)));
    }
}
