using System.Net;
using System.Security.Cryptography;

namespace BoostSSH.Sync.Tests;

public class DriveClientTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static string Code() => DriveSyncClient.NewRecoveryCode();

    [Fact]
    public async Task CreatesAndPersistsOfflineEditsWithoutReuploadingUnchangedRows()
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        var local = SyncState.CreateLocal();
        var code = Code();
        Assert.Empty(await client.DiscoverAsync());
        Assert.Throws<InvalidOperationException>(() => local.MergeLocal(local));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SyncAsync(local));
        local.Upsert(new SyncedSnippet(Id(), "A", "echo private"));
        var state = await client.CreateAsync(code, local);
        Assert.False(local.IsLinked);
        Assert.True(state.IsLinked);
        Assert.Equal(2, drive.Uploads);
        Assert.DoesNotContain("echo private", System.Text.Encoding.UTF8.GetString(drive.Items.Last().Body));
        Assert.Throws<InvalidOperationException>(() => state.MergeLocal(state));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CreateAsync(code, state));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CreateAsync(Code()));
        var restored = await client.RestoreAsync(Assert.Single(await client.DiscoverAsync()), code);
        Assert.Equal("echo private", Assert.Single(restored.Snippets).Content);
        state = await client.SyncAsync(SyncState.Import(state.Export()));
        Assert.Equal(2, drive.Uploads);
        restored.MergeLocal(SyncState.CreateLocal());
        Assert.False(restored.HasPendingChanges);
        var additional = SyncState.CreateLocal();
        additional.Upsert(new SyncedGroup(Id(), "offline"));
        restored.MergeLocal(additional);
        Assert.True(restored.HasPendingChanges);
        restored = await client.SyncAsync(restored);
        Assert.Equal(3, drive.Uploads);
        Assert.Equal("offline", Assert.Single(restored.Groups).Name);
        state = await client.SyncAsync(state);
        Assert.Single(state.Groups);
        Assert.Equal(4, drive.Uploads);
        await client.SyncAsync(state);
        Assert.Equal(4, drive.Uploads);
    }

    [Fact]
    public async Task PreservesConcurrentDeleteAndEditWithoutResurrectingConnection()
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        var fixture = drive.Load();
        var vault = Assert.Single(await client.DiscoverAsync());
        var first = await client.RestoreAsync(vault, fixture.Code);
        var second = await client.RestoreAsync(vault, fixture.Code);
        var profile = Assert.Single(first.Connections);
        first.DeleteConnection(profile.Id);
        second.Upsert(profile with { Name = "Edited on desktop" });
        await client.SyncAsync(first);
        var merged = await client.SyncAsync(second);
        Assert.Empty(merged.Connections);
        Assert.Empty(merged.Forwards);
        Assert.Single(merged.Identities);
        Assert.Contains("Connection:" + profile.Id, merged.Conflicts);
        Assert.Throws<InvalidOperationException>(() => merged.Upsert(profile));
        var restored = await client.RestoreAsync(vault, fixture.Code);
        Assert.Equal(merged.Conflicts, restored.Conflicts);
        Assert.Empty(restored.Connections);
    }

    [Fact]
    public async Task LostAcknowledgementCanBeRecoveredBeforeReservingAnotherSequence()
    {
        using var drive = new TestDrive { LoseReceipt = true };
        var client = drive.Client;
        string code = Code();
        var local = SyncState.CreateLocal();
        local.Upsert(new SyncedIdentity(Id(), "Local", "alice"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CreateAsync(code, local));
        Assert.False(local.IsLinked);
        drive.LoseReceipt = false;
        var state = await client.CreateAsync(code, local);
        Assert.Single(state.Identities);
        Assert.Equal(2, drive.Uploads);
        state.Upsert(new SyncedSnippet(Id(), "Test", "echo test"));
        drive.LoseReceipt = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SyncAsync(state));
        Assert.True(state.HasPendingChanges);
        drive.LoseReceipt = false;
        var recovered = await client.SyncAsync(state);
        Assert.False(recovered.HasPendingChanges);
        Assert.Single(recovered.Snippets);
        Assert.Equal(3, drive.Uploads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadRequiresBothChecksumAndReadback(bool corruptChecksum)
    {
        using var drive = new TestDrive { BadChecksum = corruptChecksum, BadReadBack = !corruptChecksum };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.Client.CreateAsync(Code()));
        Assert.Equal(1, drive.Uploads);
    }

    [Fact]
    public async Task ChecksPaginationErrorsAndHttpFailuresBeforeCreatingVault()
    {
        using var drive = new TestDrive { Incomplete = true };
        var client = drive.Client;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CreateAsync(Code()));
        drive.Incomplete = false;
        drive.RepeatToken = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync());
        drive.Fail = HttpStatusCode.Unauthorized;
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.DiscoverAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        drive.Fail = null;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DiscoverAsync(cancellation.Token));
        Assert.Equal(0, drive.Uploads);
    }

    [Fact]
    public async Task RejectsWrongRecoveryCodeAndMalformedHeadersWithoutPublishing()
    {
        using var drive = new TestDrive();
        var fixture = drive.Load();
        var client = drive.Client;
        var vault = Assert.Single(await client.DiscoverAsync());
        await Assert.ThrowsAnyAsync<CryptographicException>(() => client.RestoreAsync(vault, Code()));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.RestoreAsync(vault with { Id = Id() }, fixture.Code));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.RestoreAsync(vault with { Epoch = 2 }, fixture.Code));
        var state = await client.RestoreAsync(vault, fixture.Code);
        drive.Items.RemoveAt(0);
        var header = drive.Add(fixture.Header with { Sequence = 2 });
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SyncAsync(state));
        drive.Add(fixture.Header);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync());
        drive.Add(fixture.Header with { Epoch = 2 });
        Assert.Equal(2, Assert.Single(await client.DiscoverAsync()).Epoch);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SyncAsync(state));
        header.AppProperties["boostssh-snapshot"] = Id();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync());
        Assert.Equal(0, drive.Uploads);
    }

    [Fact]
    public async Task RejectsTamperingEvenForOlderSnapshots()
    {
        using var drive = new TestDrive();
        var fixture = drive.Load();
        var client = drive.Client;
        var vault = Assert.Single(await client.DiscoverAsync());
        drive.Add(fixture.Snapshot with { Epoch = 2 });
        var local = await client.RestoreAsync(vault, fixture.Code);
        var before = local.Export();
        drive.Add(fixture.Snapshot with { Sequence = 1 });
        await Assert.ThrowsAnyAsync<CryptographicException>(() => client.SyncAsync(local));
        Assert.Equal(before, local.Export());
        Assert.Equal(0, drive.Uploads);
    }

    [Fact]
    public async Task RejectsDuplicateAndRolledBackSequencesInEitherOrder()
    {
        using var drive = new TestDrive();
        var fixture = drive.Load();
        var client = drive.Client;
        var vault = Assert.Single(await client.DiscoverAsync());
        var state = await client.RestoreAsync(vault, fixture.Code);
        var prior = drive.Items.Last();
        var initial = fixture.Snapshot;
        Envelope Copy(long sequence) => VaultCrypto.Encrypt(Wire.Encode(state.Snapshot), state.Data.Root!,
            "snapshot", vault.Id, 1, initial.InstallationId, sequence);
        drive.Add(initial);
        drive.Add(Copy(initial.Sequence - 1));
        await client.RestoreAsync(vault, fixture.Code);
        var conflict = drive.Add(Copy(initial.Sequence));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SyncAsync(state));
        drive.Items.Remove(prior);
        drive.Items.RemoveAt(1);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SyncAsync(state));
        drive.Items.Remove(conflict);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SyncAsync(state));
        drive.Items.RemoveAt(1);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SyncAsync(state));
        Assert.Equal(0, drive.Uploads);
    }

    [Fact]
    public async Task ValidatesDownloadedMetadataAndUnwrappedKeyLength()
    {
        using var drive = new TestDrive();
        var code = Code();
        var header = VaultCrypto.Encrypt(new byte[3], VaultCrypto.RecoverySecret(code), "key-wrap", Id(), 1, Id(), 1);
        var item = drive.Add(header);
        var client = drive.Client;
        var vault = Assert.Single(await client.DiscoverAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => client.RestoreAsync(vault, code));
        item.AppProperties["boostssh-vault"] = Id();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync());
        drive.Items[0] = item with { Id = "../malformed" };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync());
        drive.Items[0] = item with { Id = "" };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync());
    }
}
