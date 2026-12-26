namespace BoostSSH.Sync.Tests;

public class SnapshotTests
{
    private static string Id() => Guid.NewGuid().ToString();

    [Fact]
    public void RejectsUnknownOrInvalidPayloadBeforeMerging()
    {
        var target = VaultSnapshot.Empty(Id());
        Assert.Throws<InvalidDataException>(() => target.Merge(VaultSnapshot.Empty(Id())));
        var source = VaultSnapshot.Empty(target.VaultId);
        string device = Id(), row = Id(), key = "Snippet:" + row;
        source.Write(key, new(row, 0, []), device);
        var original = source.Records[key][0];
        void Invalid(List<Revision> versions)
        {
            source.Records[key] = versions;
            Assert.Throws<InvalidDataException>(source.Validate);
        }
        Invalid([]);
        Invalid(null!);
        Invalid([null!]);
        Invalid(Enumerable.Repeat(original, 101).ToList());
        Invalid([original with { Counter = 0 }]);
        Invalid([original with { Counter = 2 }]);
        Invalid([original with { Record = null }]);
        Invalid([original with { Context = new() { [device] = 1 } }]);
        Invalid([original with { Context = new() { [Id()] = 2 } }]);
        Invalid([original with { Record = original.Record! with { Modified = -1 } }]);
        Invalid([original with { Record = original.Record! with { Id = Id() } }]);
        foreach (string type in new[] { "Unknown", "User", "ConnectionCounter", "DeletedItem", "ConfigField" })
        {
            source.Records = new() { [type + ":" + row] = [original] };
            Assert.Throws<InvalidDataException>(source.Validate);
        }
        source.Records = new() { ["malformed"] = [original] };
        Assert.Throws<InvalidDataException>(source.Validate);
        source.Records.Clear();
        source.Clock[device] = -1;
        Assert.Throws<InvalidDataException>(source.Validate);
        for (int i = 0; i < 4096; i++) source.Clock[Id()] = 1;
        Assert.Throws<InvalidDataException>(source.Validate);
        var unsupported = new VaultSnapshot { Clock = [], PayloadVersion = 3, Records = [], VaultId = Id() };
        Assert.Throws<InvalidDataException>(unsupported.Validate);
    }

    [Fact]
    public void SameDotMustHaveExactlyTheSameContentAndContext()
    {
        var source = VaultSnapshot.Empty(Id());
        string id = Id(), device = Id(), peer = Id(), key = "Snippet:" + id;
        source.Clock[peer] = 1;
        source.Write(key, new(id, 0, new() { ["name"] = "initial" }), device);
        var v = source.Records[key][0];
        foreach (var invalid in new[]
        {
            v with { Context = [] }, v with { Context = new() { [peer] = 0 } },
            v with { Record = v.Record! with { Modified = 4 } },
            v with { Record = v.Record! with { LastUpdatedById = Id() } },
            v with { Record = v.Record! with { OwnerId = Id() } },
            v with { Record = v.Record! with { Values = new() { ["name"] = "changed" } } },
            v with { Record = null, Deleted = true }
        })
        {
            var duplicate = Wire.Decode<VaultSnapshot>(Wire.Encode(source));
            duplicate.Records[key] = [invalid];
            Assert.Throws<InvalidDataException>(() => source.Merge(duplicate));
        }
        var omitted = Wire.Decode<VaultSnapshot>(Wire.Encode(source));
        omitted.Records[key][0].Record!.Values["content"] = null;
        source.Merge(omitted);
        Assert.Single(source.Records[key]);
    }

    [Fact]
    public void PreservesPrivateBindingsAndRejectsConflictingRecoveryMetadata()
    {
        var state = SyncState.CreateLocal();
        var incoming = VaultSnapshot.Empty(state.VaultId);
        string connection = Id(), collection = Id(), identity = Id();
        incoming.PrivateBindings.Add(connection, identity);
        incoming.CollectionKeys.Add(collection, "synthetic");
        incoming.Write("DriveIdentityBinding:" + connection, new(connection, 0, new() { ["identity"] = identity }), Id());
        incoming.Write("CollectionLink:" + collection, new(collection, 0, new() { ["json"] = "{}" }), Id());
        state.Snapshot.Merge(incoming);
        state.Snapshot.Merge(incoming);
        var copy = state.Copy();
        Assert.Equal("synthetic", copy.Snapshot.CollectionKeys[collection]);
        Assert.Equal(identity, copy.Snapshot.PrivateBindings[connection]);
        var peer = VaultSnapshot.Empty(state.VaultId);
        peer.Write("DriveIdentityBinding:" + connection, null, Id());
        copy.Snapshot.Merge(peer);
        Assert.Contains(connection, copy.BlockedConnections);
        incoming.CollectionKeys[collection] = "other";
        Assert.Throws<InvalidDataException>(() => copy.Snapshot.Merge(incoming));
    }

    [Fact]
    public void NormalizesLegacyPreferenceTombstoneAcrossBothHistories()
    {
        var state = SyncState.CreateLocal();
        var legacy = VaultSnapshot.Empty(state.VaultId);
        string device = Id(), field = Id(), value = Id(), name = "terminal:theme";
        legacy.Write("ConfigField:" + field, new(field, 0, new() { ["name"] = name }), device);
        legacy.Write("ConfigValue:" + value, new(value, 0, new() { ["field"] = field, ["value"] = "dark" }), device);
        state.Snapshot.Clock[device] = 2;
        state.Snapshot.Write("ConfigValue:" + value, null, device);
        state.Snapshot.Merge(legacy);
        Assert.Null(state.GetPreference(name));
        Assert.Single(state.Snapshot.Records["ConfigValue:" + VaultSnapshot.ValueId(name)]);
        Assert.DoesNotContain("ConfigValue:" + value, state.Snapshot.Records.Keys);
        string alias = Id();
        legacy.Write("ConfigField:" + alias, new(alias, 0, new() { ["name"] = name }), device);
        state.Snapshot.Merge(legacy);
        Assert.Single(state.Snapshot.Rows("ConfigField"));
        string canonical = VaultSnapshot.FieldId(name);
        legacy.Write("ConfigField:" + canonical, new(canonical, 0, new() { ["name"] = "terminal:type" }), device);
        Assert.Throws<InvalidDataException>(() => state.Snapshot.Merge(legacy));
    }

    [Fact]
    public async Task ResumesStagedEnvelopeAndAdvancesReservationForLaterEdits()
    {
        using var drive = new TestDrive();
        var local = await drive.Client.CreateAsync(DriveSyncClient.NewRecoveryCode());
        local.Upsert(new SyncedSnippet(Id(), "A", "echo hello"));
        SyncState? checkpoint = null;
        var failing = new DriveSyncClient(new HttpClient(drive, false), state =>
        {
            checkpoint = SyncState.Import(state.Export());
            throw new IOException("Interrupted before post");
        });
        await Assert.ThrowsAsync<IOException>(() => failing.SyncAsync(local));
        Assert.Equal(2, drive.Uploads);
        Assert.NotNull(checkpoint);
        var staged = checkpoint.Data.PendingUpload;
        Assert.NotNull(staged);
        Assert.True(checkpoint.HasPendingChanges);
        await Assert.ThrowsAsync<IOException>(() => failing.SyncAsync(checkpoint));
        Assert.Equal(staged, checkpoint.Data.PendingUpload);
        checkpoint.Upsert(new SyncedGroup(Id(), "new edit"));
        await Assert.ThrowsAsync<IOException>(() => failing.SyncAsync(checkpoint));
        Assert.Equal(staged.Sequence + 1, checkpoint.Data.PendingUpload!.Sequence);
        var result = await drive.Client.SyncAsync(checkpoint);
        Assert.Equal(checkpoint.Data.PendingUpload, drive.Items.Last().Envelope);
        Assert.Null(result.Data.PendingUpload);
        Assert.False(result.HasPendingChanges);
        Assert.Single(result.Snippets);
        Assert.Single(result.Groups);
    }
}
