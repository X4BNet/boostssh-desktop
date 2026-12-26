using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Sync.Tests;

public class TeamBoundaryTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static string Code() => DriveSyncClient.NewRecoveryCode();

    private static void ReplaceLink(SyncState state, string id, CollectionLink link) =>
        state.Snapshot.Write("CollectionLink:" + id,
            new(id, 0, new() { ["json"] = Encoding.UTF8.GetString(Wire.Encode(link)) }), state.Data.Device);

    [Fact]
    public void LinkMetadataCannotRedirectToAnotherVaultOrDowngradeAnEpoch()
    {
        var state = SyncState.CreateLocal();
        string id = Id();
        var valid = new CollectionLink(id, "Team", "folder", 2, "synthetic");
        foreach (var candidate in new[]
        {
            valid with { Id = Id() }, valid with { Epoch = 0 }, valid with { Parent = "appDataFolder" }
        })
        {
            ReplaceLink(state, id, candidate);
            Assert.Throws<InvalidDataException>(() => state.ReadLink(id));
        }
        ReplaceLink(state, state.VaultId, valid with { Id = state.VaultId });
        Assert.Throws<InvalidDataException>(() => state.ReadLink(state.VaultId));
        ReplaceLink(state, id, valid);
        Assert.Throws<InvalidDataException>(() => state.AddLink(valid with { Key = "different" }));
        Assert.Throws<InvalidDataException>(() => state.AddLink(valid with { Parent = "unrelated" }));
        Assert.Throws<InvalidDataException>(() => state.AddLink(valid with { Epoch = 1 }));
        state.AddLink(valid);
        state.AddLink(valid with { Epoch = 3, Key = "updated" });
        Assert.Equal(3, state.ReadLink(id).Epoch);
    }

    [Fact]
    public async Task WrongGoogleAccountOrMalformedRecoveredKeyFailsBeforeCopy()
    {
        using var drive = new TestDrive();
        var api = drive.Client;
        string code = Code();
        var state = await api.CreateCollectionAsync(await api.CreateAsync(Code()), "root", "Work", code);
        var team = Assert.Single(state.Collections);
        var link = state.ReadLink(team.Id);
        state = await api.JoinCollectionAsync(state, team.FolderId, code);
        Assert.Single(state.Collections);
        int before = drive.Uploads;
        foreach (int length in new[] { 16, 32 })
        {
            var altered = state.Copy();
            ReplaceLink(altered, team.Id, link with { Key = Convert.ToBase64String(new byte[length]) });
            await Assert.ThrowsAsync<InvalidDataException>(() => api.OpenCollectionAsync(altered, team.Id));
        }
        var malformed = VaultCrypto.Encrypt(new byte[2], VaultCrypto.RecoverySecret(code),
            "key-wrap", Id(), 1, Id(), 1);
        drive.Add(malformed, "root");
        await Assert.ThrowsAsync<InvalidDataException>(() => api.JoinCollectionAsync(state, "root", code));
        state.Data.HeaderDigest = "other account";
        await Assert.ThrowsAsync<InvalidDataException>(() => api.OpenCollectionAsync(state, team.Id));
        Assert.Equal(before, drive.Uploads);
    }

    [Fact]
    public async Task TeamJournalChecksFolderEpochAndHeaderBeforeReusingPriorState()
    {
        using var drive = new TestDrive();
        var api = drive.Client;
        var state = await api.CreateCollectionAsync(await api.CreateAsync(Code()), "root", "One", Code());
        var team = Assert.Single(state.Collections);
        state = await api.CreateCollectionAsync(state, "root", "Two", Code());
        var valid = state.Data.Teams[team.Id];
        TeamJournal Journal(string folder, long epoch, string digest) =>
            new() { Folder = folder, Epoch = epoch, HeaderDigest = digest };
        foreach (var replaced in new[]
        {
            Journal("wrong", valid.Epoch, valid.HeaderDigest), Journal(valid.Folder, 2, valid.HeaderDigest),
            Journal(valid.Folder, valid.Epoch, "different")
        })
        {
            state.Data.Teams[team.Id] = replaced;
            await Assert.ThrowsAsync<InvalidDataException>(() => api.OpenCollectionAsync(state, team.Id));
        }
        state.Data.Teams[team.Id] = valid;
        Assert.Equal(team, (await api.OpenCollectionAsync(state, team.Id)).Collection);

        // A newly shared key cannot erase an unpublished encrypted copy under the old key.
        string nextCode = Code();
        var nextKey = RandomNumberGenerator.GetBytes(32);
        var header = VaultCrypto.Encrypt(nextKey, VaultCrypto.RecoverySecret(nextCode), "key-wrap", team.Id, 2, Id(), 1);
        drive.Add(header, team.FolderId);
        valid.Pending = VaultCrypto.Encrypt("pending"u8, Convert.FromBase64String(state.ReadLink(team.Id).Key),
            "snapshot", team.Id, 1, state.Data.Device, 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.JoinCollectionAsync(state, team.FolderId, nextCode));
        valid.Pending = null;
        var changed = await api.JoinCollectionAsync(state, team.FolderId, nextCode);
        Assert.Equal(2, changed.ReadLink(team.Id).Epoch);
        Assert.Equal(1, state.ReadLink(team.Id).Epoch);
    }

    [Fact]
    public async Task ConflictingPublicationReceiptDoesNotCauseAnotherUpload()
    {
        using var drive = new TestDrive();
        var state = await drive.Client.CreateCollectionAsync(await drive.Client.CreateAsync(Code()), "root", "Group", Code());
        var team = Assert.Single(state.Collections);
        var profile = new SyncedConnection(Id(), "Saved", "fixture.test");
        state.Upsert(profile);
        var preview = state.PreviewPublication(profile.Id);
        using var http = new HttpClient(drive, false);
        var client = new DriveSyncClient(http, saved => state = saved);
        drive.LoseReceipt = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PublishConnectionAsync(state, team.Id, preview));
        int count = drive.Uploads;
        var journal = state.Data.Teams[team.Id];
        journal.Pending = journal.Pending! with { SnapshotId = Id() };
        drive.LoseReceipt = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.PublishConnectionAsync(state, team.Id, preview));
        Assert.Equal(count, drive.Uploads);
    }

    [Fact]
    public async Task PendingSnapshotFromDifferentInstallationCannotBeReplayed()
    {
        using var drive = new TestDrive();
        var state = await drive.Client.CreateAsync(Code());
        state.Upsert(new SyncedGroup(Id(), "Local"));
        state.Data.PendingUpload = VaultCrypto.Encrypt(Wire.Encode(state.Snapshot), state.Data.Root!,
            "snapshot", state.VaultId, state.Data.Epoch, Id(), 2);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.Client.SyncAsync(state));
        Assert.Equal(2, drive.Uploads);
        Assert.True(state.HasPendingChanges);
    }
}
