using System.Text;

namespace BoostSSH.Sync.Tests;

public sealed class ReconciliationTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static Envelope Stage(SyncState state, long sequence, string? collection = null) =>
        VaultCrypto.Encrypt(Wire.Encode(state.Snapshot), state.Data.Root ?? new byte[32], "snapshot",
            collection ?? state.VaultId, Math.Max(1, state.Data.Epoch), state.Data.Device, sequence);
    private static Received Receipt(Envelope envelope) => new(envelope.Sequence, envelope.SnapshotId);
    private static SyncState Merge(SyncState baseline, SyncState current, SyncState incoming)
    {
        var inputs = new[] { baseline, current, incoming };
        var before = inputs.Select(s => s.Export()).ToArray();
        var result = SyncState.Reconcile(baseline, current, incoming);
        for (int i = 0; i < inputs.Length; i++) Assert.Equal(before[i], inputs[i].Export());
        return SyncState.Import(result.Export());
    }

    [Fact]
    public void BrokerContentIncludesCredentialsBindingsAndConflictDotsButNotTransferMetadata()
    {
        var state = SyncState.CreateLocal();
        var identity = new SyncedIdentity(Id(), "Login", "demo", "synthetic-password");
        state.Upsert(identity);
        var copy = state.Copy();
        copy.Data.Dirty = false;
        copy.Data.Received[Id()] = new(7, Id());
        copy.Data.PendingUpload = Stage(copy, 8);
        copy.Data.DeviceRows["User:" + Id()] = new(Id(), 1, []);
        Assert.True(SyncState.SameContent(state, state));
        Assert.True(SyncState.SameContent(state, copy));
        Assert.False(SyncState.SameContent(state, SyncState.CreateLocal()));
        copy.LinkedView = true;
        Assert.False(SyncState.SameContent(state, copy));
        copy.LinkedView = false;
        copy.Snapshot.Get("Identity:" + identity.Id)!.Values["password"] = "changed";
        Assert.False(SyncState.SameContent(state, copy));
        copy = state.Copy();
        copy.Snapshot.PrivateBindings[Id()] = Id();
        Assert.False(SyncState.SameContent(state, copy));
        copy = state.Copy();
        copy.Snapshot.CollectionKeys[Id()] = Id();
        Assert.False(SyncState.SameContent(state, copy));
        copy = state.Copy();
        copy.Snapshot.Write("DriveIdentityBinding:" + Id(), null, Id());
        Assert.False(SyncState.SameContent(state, copy));
        copy = state.Copy();
        copy.Snapshot.Write("Identity:" + identity.Id, copy.Snapshot.Get("Identity:" + identity.Id), Id());
        Assert.False(SyncState.SameContent(state, copy));
        var otherKey = state.Copy();
        otherKey.Snapshot.Records.Clear();
        otherKey.Snapshot.Write("Host:" + Id(), null, Id());
        Assert.False(SyncState.SameContent(state, otherKey));
    }

    [Fact]
    public async Task CheckpointKeepsReservedBytesAndFinalAcknowledgementLeavesOnlyUnsyncedEditsDirty()
    {
        using var drive = new TestDrive();
        var initial = SyncState.CreateLocal();
        var connection = new SyncedConnection(Id(), "First", "demo.invalid");
        initial.Upsert(connection);
        var baseline = initial;
        var current = initial.Copy();
        current.Upsert(new SyncedGroup(Id(), "During upload"));
        var client = new DriveSyncClient(new HttpClient(drive, false), checkpoint =>
        {
            current = Merge(baseline, current, checkpoint);
            baseline = checkpoint;
            var envelope = current.Data.PendingUpload!;
            Assert.Equal(checkpoint.Data.PendingUpload, envelope);
            Assert.True(current.HasPendingChanges);
            var clear = VaultCrypto.Decrypt(envelope, current.Data.Root!, "snapshot", current.VaultId, current.Data.Epoch);
            Assert.DoesNotContain("During upload", Encoding.UTF8.GetString(clear));
            Assert.Single(current.Groups);
            current.DeleteConnection(connection.Id);
        });
        var code = DriveSyncClient.NewRecoveryCode();
        var acknowledged = await client.CreateAsync(code, initial);
        current = Merge(baseline, current, acknowledged);
        Assert.True(current.IsLinked);
        Assert.True(current.HasPendingChanges);
        Assert.Null(current.Data.PendingUpload);
        Assert.Single(current.Groups);
        Assert.Empty(current.Connections);
        Assert.Contains("DeletedItem:" + connection.Id, current.Data.DeviceRows.Keys);
        Assert.Equal(1, current.Data.Received[current.Data.Device].Sequence);

        var published = await drive.Client.SyncAsync(current);
        Assert.False(published.HasPendingChanges);
        Assert.False(Merge(current, current.Copy(), published).HasPendingChanges);
        Assert.Equal(2, published.Data.Received[published.Data.Device].Sequence);
        var restored = await drive.Client.RestoreAsync(Assert.Single(await drive.Client.DiscoverAsync()), code);
        Assert.Single(restored.Groups);
        Assert.Empty(restored.Connections);
    }

    [Fact]
    public async Task RestartAfterLostReceiptSkipsReservedSequenceForANewerLocalEdit()
    {
        using var drive = new TestDrive();
        var initial = await drive.Client.CreateAsync(DriveSyncClient.NewRecoveryCode());
        initial.Upsert(new SyncedSnippet(Id(), "staged", "one"));
        var edited = initial.Copy();
        edited.Upsert(new SyncedSnippet(Id(), "pending", "two"));
        SyncState? saved = null;
        var client = new DriveSyncClient(new HttpClient(drive, false), checkpoint =>
            saved = Merge(initial, edited, checkpoint));
        drive.LoseReceipt = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SyncAsync(initial));
        Assert.Equal(2, saved!.Data.PendingUpload!.Sequence);
        Assert.Equal(2, saved.Snippets.Count);
        drive.LoseReceipt = false;
        var recovered = await drive.Client.SyncAsync(saved);
        Assert.Equal(3, recovered.Data.Received[recovered.Data.Device].Sequence);
        Assert.Null(recovered.Data.PendingUpload);
        Assert.False(recovered.HasPendingChanges);
        Assert.Equal(2, recovered.Snippets.Count);
    }

    [Fact]
    public async Task RestoreAndRotationKeepConcurrentChangesButOnlyUseVerifiedEpochMetadata()
    {
        using var drive = new TestDrive();
        var code = DriveSyncClient.NewRecoveryCode();
        var established = await drive.Client.CreateAsync(code);
        var original = SyncState.CreateLocal();
        original.Upsert(new SyncedGroup(Id(), "Before"));
        var changed = original.Copy();
        changed.Upsert(new SyncedGroup(Id(), "During"));
        var restored = await drive.Client.RestoreAsync(Assert.Single(await drive.Client.DiscoverAsync()), code);
        restored.MergeLocal(original);
        var linked = Merge(original, changed, restored);
        Assert.Equal(established.VaultId, linked.VaultId);
        Assert.Equal(restored.Data.Device, linked.Data.Device);
        Assert.Equal(2, linked.Groups.Count);
        Assert.True(linked.HasPendingChanges);
        var rotated = linked.Copy();
        rotated.Data.Epoch++;
        rotated.Data.Received.Clear();
        rotated.Data.PendingUpload = null;
        rotated.Data.Root![0] ^= 1;
        rotated.Data.HeaderDigest = "new epoch";
        var local = linked.Copy();
        local.Data.PendingUpload = Stage(local, 5);
        local.Data.Received[Id()] = new(9, Id());
        local.Upsert(new SyncedGroup(Id(), "Recovering"));
        var combined = Merge(linked, local, rotated);
        Assert.Equal(3, combined.Groups.Count);
        Assert.Equal(rotated.Data.Epoch, combined.Data.Epoch);
        Assert.Equal(rotated.Data.Root, combined.Data.Root);
        Assert.Equal(rotated.Data.HeaderDigest, combined.Data.HeaderDigest);
        Assert.Empty(combined.Data.Received);
        Assert.Null(combined.Data.PendingUpload);
        Assert.Throws<InvalidOperationException>(() => Merge(rotated, rotated, linked));
        Assert.Throws<InvalidOperationException>(() => Merge(linked, rotated, linked));
        Assert.Throws<InvalidOperationException>(() => Merge(linked, original, linked));
        using var unrelated = new TestDrive();
        var different = await unrelated.Client.CreateAsync(DriveSyncClient.NewRecoveryCode());
        Assert.Throws<InvalidOperationException>(() => Merge(linked, linked, different));
        Assert.Throws<InvalidOperationException>(() => Merge(original, original, SyncState.CreateLocal()));
    }

    [Fact]
    public void IndependentRemoteAndLocalChangesKeepReviewAlternativesAndDeletionMetadata()
    {
        var baseline = SyncState.CreateLocal();
        var server = new SyncedConnection(Id(), "Original", "old.invalid");
        baseline.Upsert(server);
        var current = baseline.Copy();
        current.DeleteConnection(server.Id);
        var remote = new SyncState(new LocalVault
        {
            Version = 1, Device = Id(), Snapshot = baseline.Copy().Snapshot
        });
        remote.Upsert(server with { Host = "remote.invalid" });
        remote.Upsert(new SyncedGroup(Id(), "Remote group"));
        remote.Data.Dirty = false;
        var merged = Merge(baseline, current, remote);
        Assert.Empty(merged.Connections);
        Assert.Single(merged.Groups);
        var conflict = Assert.Single(merged.ReviewConflicts());
        Assert.Equal(2, conflict.Choices.Count);
        Assert.Single(conflict.Choices, c => c.Deleted);
        Assert.Contains("DeletedItem:" + server.Id, merged.Data.DeviceRows.Keys);
        Assert.True(merged.HasPendingChanges);
        Assert.False(SyncState.SameContent(remote, merged));
        var reordered = merged.Copy();
        reordered.Snapshot.Records[conflict.Key].Reverse();
        Assert.True(SyncState.SameContent(merged, reordered));
        merged.Resolve(conflict, conflict.Choices.Single(c => !c.Deleted).Dot);
        Assert.Equal("remote.invalid", Assert.Single(merged.Connections).Host);
    }

    [Fact]
    public void SameInstallationConcurrentWritesAreCausallyIndependentAndStableAcrossCheckpoints()
    {
        var original = SyncState.CreateLocal();
        var group = new SyncedGroup(Id(), "Original");
        original.Upsert(group);
        var local = original.Copy();
        local.Upsert(group with { Name = "Local" });
        local.SetPreference("terminal:font", "custom");
        var incoming = original.Copy();
        incoming.Upsert(group with { Name = "Incoming" });
        incoming.Upsert(new SyncedGroup(Id(), "Additional"));
        incoming.Data.Dirty = false;
        var merged = Merge(original, local, incoming);
        Assert.Equal("custom", merged.GetPreference("terminal:font"));
        Assert.Equal(2, merged.Groups.Count);
        var conflict = Assert.Single(merged.ReviewConflicts());
        Assert.Equal(2, conflict.Choices.Count);
        Assert.Contains(conflict.Choices, c => c.Label.StartsWith("Local"));
        Assert.Contains(conflict.Choices, c => c.Label.StartsWith("Incoming"));
        Assert.Equal(incoming.Snapshot.Clock[incoming.Data.Device], merged.Snapshot.Clock[merged.Data.Device]);
        var next = Merge(incoming, merged, incoming.Copy());
        Assert.True(SyncState.SameContent(next, merged));
        next.Resolve(conflict, conflict.Choices.First().Dot);
        next.Snapshot.Merge(incoming.Snapshot);
        Assert.Empty(next.Conflicts);
        Assert.True(SyncState.SameContent(Merge(original, incoming.Copy(), incoming), incoming));
        Assert.False(Merge(original, original, incoming).HasPendingChanges);
    }

    [Fact]
    public void RepeatedRemoteMetadataIsIdempotentAndCannotReplaceExistingBindings()
    {
        var prior = SyncState.CreateLocal();
        var team = prior.Copy();
        var binding = Id();
        team.Snapshot.PrivateBindings[binding] = Id();
        team.Snapshot.CollectionKeys[Id()] = "synthetic-key";
        var combined = Merge(prior, team, prior);
        Assert.True(combined.HasPendingChanges);
        Assert.True(SyncState.SameContent(combined, team));
        var repeated = Merge(prior, team, team.Copy());
        Assert.False(repeated.HasPendingChanges);
        team.Snapshot.PrivateBindings[binding] = Id();
        Assert.Throws<InvalidDataException>(() => Merge(prior, team, combined));
        var otherDevice = new SyncState(new LocalVault { Version = 1, Device = Id(), Snapshot = prior.Snapshot });
        Assert.Throws<InvalidOperationException>(() => Merge(prior, otherDevice, prior));
    }

    [Fact]
    public void DeviceRowsReplayOnlyLocalChangesWithoutDirtyingTheCloud()
    {
        var baseline = SyncState.CreateLocal();
        var id = Id();
        var key = "User:" + id;
        baseline.Data.DeviceRows[key] = new(id, 1, new() { ["name"] = "A" });
        var local = baseline.Copy();
        var incoming = baseline.Copy();
        incoming.Data.DeviceRows[key].Values["name"] = "Network";
        Assert.Equal("Network", Merge(baseline, local, incoming).Data.DeviceRows[key].Get("name"));
        foreach (var row in new[] {
            new VaultRow(id, 2, []), new VaultRow(id, 1, [], Id()), new VaultRow(id, 1, [], null, Id()),
            new VaultRow(id, 1, new() { ["name"] = "Local" }) })
        {
            local.Data.DeviceRows[key] = row;
            var merged = Merge(baseline, local, incoming);
            Assert.False(merged.HasPendingChanges);
            Assert.True(merged.Data.DeviceRows[key].SameValues(row));
        }
        local.Data.DeviceRows.Remove(key);
        Assert.Empty(Merge(baseline, local, incoming).Data.DeviceRows);
    }

    [Fact]
    public void ReceiptFloorsAndReservationsCannotRollBackOrChangeIdentity()
    {
        var baseline = SyncState.CreateLocal();
        var device = baseline.Data.Device;
        var incoming = baseline.Copy();
        var current = baseline.Copy();
        var foreign = Id();
        incoming.Data.Received[foreign] = new(3, Id());
        current.Data.Received[foreign] = new(4, Id());
        current.Data.PendingUpload = Stage(current, 5);
        var merged = Merge(baseline, current, incoming);
        Assert.Equal(4, merged.Data.Received[foreign].Sequence);
        Assert.Equal(current.Data.PendingUpload, merged.Data.PendingUpload);
        Assert.True(merged.HasPendingChanges);
        Assert.Equal(4, Merge(baseline, incoming, current).Data.Received[foreign].Sequence);
        incoming.Data.PendingUpload = Stage(incoming, 6);
        Assert.Equal(6, Merge(baseline, current, incoming).Data.PendingUpload!.Sequence);
        incoming.Data.PendingUpload = Stage(incoming, 5);
        Assert.Throws<InvalidDataException>(() => Merge(baseline, current, incoming));
        incoming.Data.PendingUpload = current.Data.PendingUpload;
        Assert.Equal(5, Merge(baseline, current, incoming).Data.PendingUpload!.Sequence);
        incoming.Data.PendingUpload = null;
        incoming.Data.Received[device] = new(5, Id());
        Assert.Throws<InvalidDataException>(() => Merge(baseline, current, incoming));
        incoming.Data.Received[device] = Receipt(current.Data.PendingUpload);
        Assert.Null(Merge(baseline, current, incoming).Data.PendingUpload);
        current.Data.Received[device] = new(5, Id());
        Assert.Throws<InvalidDataException>(() => Merge(baseline, current, incoming));
        incoming.Data.Received[device] = new(6, Id());
        Assert.Null(Merge(baseline, current, incoming).Data.PendingUpload);
    }

    private static TeamJournal Journal(long epoch = 1) => new() { Folder = "folder", Epoch = epoch, HeaderDigest = "header" };
    private static void Join(SyncState state, string team)
    {
        state.AddLink(new(team, "Shared", "folder", 1, "key"));
        state.Data.Teams.Add(team, Journal());
    }

    [Fact]
    public async Task TeamReadOfAnOverlappingPersonalUploadDoesNotReviveASupersededRevision()
    {
        using var drive = new TestDrive();
        var baseline = await drive.Client.CreateAsync(DriveSyncClient.NewRecoveryCode());
        var personal = baseline.Copy();
        var item = new SyncedGroup(Id(), "Uploaded");
        personal.Upsert(item);
        personal = await drive.Client.SyncAsync(personal);

        // The team pass started with the old baseline but saw the new personal
        // upload on Drive. Both branches then wrote their next local revision.
        var team = await drive.Client.CreateCollectionAsync(baseline, "root", "Team", DriveSyncClient.NewRecoveryCode());
        personal.Upsert(item with { Name = "Newer" });
        var merged = Merge(baseline, team.Copy(), personal);
        Assert.Empty(merged.Conflicts);
        Assert.Equal("Newer", Assert.Single(merged.Groups).Name);
        Assert.Single(merged.Collections);
        Assert.True(merged.HasPendingChanges);
        var uploaded = await drive.Client.SyncAsync(merged);
        Assert.False(uploaded.HasPendingChanges);
        Assert.Empty(uploaded.Conflicts);
        Assert.Equal("Newer", Assert.Single(uploaded.Groups).Name);
    }

    [Fact]
    public void TeamCheckpointsSurvivePersonalProgressAndLeavingRetiresLocalBindings()
    {
        var baseline = SyncState.CreateLocal();
        var current = baseline.Copy();
        var incoming = baseline.Copy();
        var team = Id();
        var member = Id();
        Join(current, team);
        var local = current.Data.Teams[team];
        local.Members.Add(member);
        local.Pending = Stage(current, 1, team);
        local.PendingFingerprint = "review";
        incoming.Upsert(new SyncedGroup(Id(), "Personal"));
        var linked = Merge(baseline, current, incoming);
        Assert.Single(linked.Collections);
        Assert.Single(linked.Groups);
        var upload = linked.Copy();
        upload.Data.Teams[team].Members.Add(Id());
        var personal = linked.Copy();
        personal.Data.Teams[team].Members.Add(Id());
        personal.Data.Teams[team].Pending = null;
        personal.Data.Teams[team].PendingFingerprint = null;
        Assert.Equal("review", Merge(linked, personal, upload).Data.Teams[team].PendingFingerprint);
        var combined = Merge(linked, upload, personal);
        Assert.Equal(3, combined.Data.Teams[team].Members.Count);
        Assert.Equal("review", combined.Data.Teams[team].PendingFingerprint);
        var received = linked.Copy();
        var journal = received.Data.Teams[team];
        journal.Received[current.Data.Device] = Receipt(journal.Pending!);
        journal.Pending = null;
        journal.PendingFingerprint = null;
        var ack = Merge(linked, received, combined);
        Assert.Null(ack.Data.Teams[team].Pending);
        Assert.Null(ack.Data.Teams[team].PendingFingerprint);
        Assert.Equal(3, ack.Data.Teams[team].Members.Count);
        var leave = ack.Copy();
        leave.LeaveCollection(team);
        var assigned = ack.Copy();
        string binding = "DriveIdentityBinding:" + member;
        assigned.Snapshot.Write(binding, new(member, 1, new() { ["identity"] = Id() }), assigned.Data.Device);
        var retired = Merge(ack, assigned, leave);
        Assert.Empty(retired.Collections);
        Assert.Null(retired.Snapshot.Get(binding));
        Assert.Empty(retired.Data.Teams);
        Assert.True(retired.HasPendingChanges);
    }

    [Fact]
    public void TeamRotationKeepsLatestJournalAndRefusesToAbandonUnacknowledgedPublication()
    {
        var baseline = SyncState.CreateLocal();
        var team = Id();
        Join(baseline, team);
        var current = baseline.Copy();
        var incoming = baseline.Copy();
        incoming.Data.Teams[team] = Journal(2);
        Assert.Equal(2, Merge(baseline, current, incoming).Data.Teams[team].Epoch);
        Assert.Equal(2, Merge(baseline, incoming, current).Data.Teams[team].Epoch);
        current.Data.Teams[team].Pending = Stage(current, 1, team);
        Assert.Throws<InvalidOperationException>(() => Merge(baseline, current, incoming));
        current.Data.Teams[team] = new() { Folder = "changed", Epoch = 1, HeaderDigest = "header" };
        Assert.Throws<InvalidDataException>(() => Merge(baseline, current, baseline));
        current.Data.Teams[team] = new() { Folder = "folder", Epoch = 1, HeaderDigest = "other" };
        Assert.Throws<InvalidDataException>(() => Merge(baseline, current, baseline));
    }
}
