using System.Security.Cryptography;

namespace BoostSSH.Sync;

public sealed record DriveVault(string Id, long Epoch, string Name);

/// <summary>
/// Personal BoostSSH Drive vaults. Supply an authenticated Google Drive client using the same
/// OAuth project as Android. This class never owns the HTTP client or persists credentials.
/// </summary>
public sealed partial class DriveSyncClient(HttpClient authenticatedClient, Action<SyncState>? checkpoint = null)
{
    private readonly DriveStore store = new(authenticatedClient);

    private DriveSyncClient(HttpClient client, Action<SyncState>? checkpoint, DriveStore scopedStore)
        : this(client, checkpoint) => store = scopedStore;

    public static string NewRecoveryCode()
    {
        Span<byte> secret = stackalloc byte[32];
        RandomNumberGenerator.Fill(secret);
        try { return VaultCrypto.RecoveryCode(secret); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public async Task<IReadOnlyList<DriveVault>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var headers = await HeadersAsync(null, cancellationToken).ConfigureAwait(false);
        return headers.Values.Select(h => new DriveVault(h.Envelope.VaultId, h.Envelope.Epoch,
            "Personal · " + h.Envelope.VaultId[..8])).OrderBy(v => v.Id).ToArray();
    }

    private async Task<Dictionary<string, DriveStore.Object>> HeadersAsync(string? vault, CancellationToken cancellation)
    {
        Dictionary<string, DriveStore.Object> newest = [];
        HashSet<string> duplicates = [];
        await foreach (var entry in store.ListAsync("header", vault, cancellation).ConfigureAwait(false))
        {
            string id = entry.Envelope.VaultId;
            if (!newest.TryGetValue(id, out var previous) || entry.Envelope.Epoch > previous.Envelope.Epoch)
            {
                newest[id] = entry;
                duplicates.Remove(id);
            }
            else if (entry.Envelope.Epoch == previous.Envelope.Epoch) duplicates.Add(id);
        }
        if (duplicates.Count != 0) throw new InvalidDataException("Conflicting Drive recovery headers.");
        return newest;
    }

    private async Task<DriveStore.Object> HeaderAsync(string vaultId, long epoch, CancellationToken cancellation)
    {
        var headers = await HeadersAsync(vaultId, cancellation).ConfigureAwait(false);
        if (!headers.TryGetValue(vaultId, out var header) || header.Envelope.Epoch != epoch)
            throw new InvalidDataException("The vault is missing or its key has changed. Check the Google account and recovery code.");
        return header;
    }

    private static byte[] Unwrap(Envelope header, string recoveryCode)
    {
        byte[] secret = VaultCrypto.RecoverySecret(recoveryCode);
        try
        {
            byte[] root = VaultCrypto.Decrypt(header, secret, "key-wrap", header.VaultId, header.Epoch);
            if (root.Length == 32) return root;
            CryptographicOperations.ZeroMemory(root);
            throw Wire.Invalid();
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public async Task<SyncState> RestoreAsync(DriveVault vault, string recoveryCode,
        CancellationToken cancellationToken = default)
    {
        var header = await HeaderAsync(vault.Id, vault.Epoch, cancellationToken).ConfigureAwait(false);
        byte[] root = Unwrap(header.Envelope, recoveryCode);
        var state = new SyncState(new LocalVault
        {
            Version = 1, Snapshot = VaultSnapshot.Empty(vault.Id), Device = Guid.NewGuid().ToString(),
            Root = root, HeaderDigest = header.Digest, Epoch = vault.Epoch
        });
        try
        {
            await DownloadAsync(state, cancellationToken).ConfigureAwait(false);
            return state;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(root);
            throw;
        }
    }

    /// <summary>Reopen the same vault after a recovery header change. Keep the device and all local edits.</summary>
    public async Task<SyncState> RecoverAsync(SyncState state, string recoveryCode,
        CancellationToken cancellationToken = default)
    {
        if (!state.IsLinked) throw new InvalidOperationException("Use Sync to recover an existing vault.");
        var headers = await HeadersAsync(state.VaultId, cancellationToken).ConfigureAwait(false);
        if (!headers.TryGetValue(state.VaultId, out var header) || header.Envelope.Epoch < state.Data.Epoch)
            throw new InvalidDataException("The current vault is unavailable. Check your Google account.");
        var next = state.Copy();
        var data = next.Data;
        CryptographicOperations.ZeroMemory(data.Root!);
        data.Root = Unwrap(header.Envelope, recoveryCode);
        try
        {
            if (header.Envelope.Epoch == data.Epoch)
            {
                if (!CryptographicOperations.FixedTimeEquals(state.Data.Root!, data.Root))
                    throw new InvalidDataException("A different key claims the same vault version.");
            }
            else
            {
                // Android rotates by re-encrypting the cumulative register. A staged object
                // belongs to the old key, but its edits are already in our local register.
                data.Epoch = header.Envelope.Epoch;
                data.Received.Clear();
                data.PendingUpload = null;
                data.Dirty = true;
            }
            data.HeaderDigest = header.Digest;
            await DownloadAsync(next, cancellationToken).ConfigureAwait(false);
            if (data.Received.Count == 0)
                throw new InvalidDataException("No verified snapshot is available. Local changes were preserved.");
            next.RetireDepartedCollections();
            return next;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(data.Root);
            throw;
        }
    }

    public Task<SyncState> CreateAsync(string recoveryCode, CancellationToken cancellationToken = default) =>
        CreateAsync(recoveryCode, SyncState.CreateLocal(), cancellationToken);

    public async Task<SyncState> CreateAsync(string recoveryCode, SyncState local,
        CancellationToken cancellationToken = default)
    {
        if (local.IsLinked) throw new InvalidOperationException("This device already has a Drive vault.");
        var existing = await DiscoverAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Count > 0)
        {
            // A previous attempt can have succeeded remotely even if the upload receipt was lost.
            if (existing.Count != 1 || existing[0].Id != local.VaultId)
                throw new InvalidOperationException("A personal vault already exists. Recover it before syncing.");
            var restored = await RestoreAsync(existing[0], recoveryCode, cancellationToken).ConfigureAwait(false);
            restored.MergeLocal(local);
            return await SyncAsync(restored, cancellationToken).ConfigureAwait(false);
        }
        var state = local.Copy();
        var data = state.Data;
        data.Epoch = 1;
        var recovery = VaultCrypto.RecoverySecret(recoveryCode);
        data.Root = RandomNumberGenerator.GetBytes(32);
        try
        {
            var header = VaultCrypto.Encrypt(data.Root, recovery, "key-wrap", state.VaultId, 1, data.Device, 1);
            data.HeaderDigest = (await store.CreateAsync(header, cancellationToken).ConfigureAwait(false)).Digest;
            await PublishAsync(state, cancellationToken).ConfigureAwait(false);
            return state;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(data.Root);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(recovery); }
    }

    public async Task<SyncState> SyncAsync(SyncState state, CancellationToken cancellationToken = default)
    {
        if (!state.IsLinked) throw new InvalidOperationException("Connect to a Drive vault first.");
        var next = state.Copy();
        try
        {
            var header = await HeaderAsync(next.VaultId, next.Data.Epoch, cancellationToken).ConfigureAwait(false);
            if (next.Data.HeaderDigest != header.Digest)
                throw new InvalidDataException("Recovery metadata changed. Reopen the vault with its current code.");
            var own = await DownloadAsync(next, cancellationToken).ConfigureAwait(false);
            next.RetireDepartedCollections();
            // If an acknowledgement was lost, the already authenticated cumulative snapshot can
            // satisfy this pass. Never replay a sequence number with a different snapshot ID.
            if (own is null || !Covers(own, next.Snapshot))
                await PublishAsync(next, cancellationToken).ConfigureAwait(false);
            next.Data.PendingUpload = null;
            next.Data.Dirty = false;
            return next;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(next.Data.Root!);
            throw;
        }
    }

    private static bool Covers(VaultSnapshot own, VaultSnapshot merged) =>
        own.Clock.Count == merged.Clock.Count && merged.Clock.All(p => own.Clock.GetValueOrDefault(p.Key) == p.Value)
        && own.CollectionKeys.Count == merged.CollectionKeys.Count && own.PrivateBindings.Count == merged.PrivateBindings.Count
        && own.Records.Count == merged.Records.Count
        && merged.Records.All(p => own.Records.TryGetValue(p.Key, out var prior)
            && p.Value.Select(v => v.Dot).SequenceEqual(prior.Select(v => v.Dot)));

    private async Task<VaultSnapshot?> DownloadAsync(SyncState state, CancellationToken cancellation)
    {
        var data = state.Data;
        var newest = new Dictionary<string, (Received Receipt, VaultSnapshot Snapshot)>();
        var seen = new Dictionary<(string, long), string>();
        await foreach (var entry in store.ListAsync("snapshot", state.VaultId, cancellation).ConfigureAwait(false))
        {
            Envelope e = entry.Envelope;
            if (e.Epoch != data.Epoch) continue;
            // Authenticate every current-epoch envelope before acting on its claimed sequence.
            byte[] clear = VaultCrypto.Decrypt(e, data.Root!, "snapshot", state.VaultId, data.Epoch);
            try
            {
                var key = (e.InstallationId, e.Sequence);
                if (!seen.TryAdd(key, entry.Digest) && seen[key] != entry.Digest)
                    throw new InvalidDataException("Two snapshots claim the same installation sequence.");
                if (newest.TryGetValue(e.InstallationId, out var prior) && prior.Receipt.Sequence >= e.Sequence)
                    continue;
                var incoming = Wire.Decode<VaultSnapshot>(clear);
                if (store.Shared) RequireShared(incoming);
                newest[e.InstallationId] = (new(e.Sequence, e.SnapshotId), incoming);
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        foreach (var (device, prior) in data.Received)
        {
            if (!newest.TryGetValue(device, out var current) || current.Receipt.Sequence < prior.Sequence
                || current.Receipt.Sequence == prior.Sequence && current.Receipt.SnapshotId != prior.SnapshotId)
                throw new InvalidDataException("Drive history is missing or rolled back. Local changes were preserved.");
        }
        foreach (var (device, current) in newest)
        {
            cancellation.ThrowIfCancellationRequested();
            state.Snapshot.Merge(current.Snapshot);
            data.Received[device] = current.Receipt;
        }
        return newest.GetValueOrDefault(data.Device).Snapshot;
    }

    private async Task PublishAsync(SyncState state, CancellationToken cancellation)
    {
        state.Snapshot.Validate();
        if (store.Shared) RequireShared(state.Snapshot);
        var data = state.Data;
        long floor = data.Received.GetValueOrDefault(data.Device)?.Sequence ?? 0;
        byte[] clear = Wire.Encode(state.Snapshot);
        Envelope? envelope = data.PendingUpload;
        try
        {
            if (envelope is not null)
            {
                long reserved = envelope.Sequence;
                // Resume the exact staged bytes, unless new local or remote edits changed the
                // cumulative payload. Never use a reserved sequence for different ciphertext.
                byte[] staged = VaultCrypto.Decrypt(envelope, data.Root!, "snapshot", state.VaultId, data.Epoch);
                try
                {
                    if (envelope.InstallationId != data.Device) throw Wire.Invalid();
                    if (reserved <= floor || !clear.AsSpan().SequenceEqual(staged)) envelope = null;
                    floor = Math.Max(floor, reserved);
                }
                finally { CryptographicOperations.ZeroMemory(staged); }
            }
            envelope ??= VaultCrypto.Encrypt(clear, data.Root!, "snapshot", state.VaultId, data.Epoch, data.Device,
                checked(floor + 1));
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
        cancellation.ThrowIfCancellationRequested();
        data.PendingUpload = envelope;
        data.Dirty = true;
        checkpoint?.Invoke(state.Copy());
        await store.CreateAsync(envelope, cancellation).ConfigureAwait(false);
        data.Received[data.Device] = new(envelope.Sequence, envelope.SnapshotId);
        data.PendingUpload = null;
        data.Dirty = false;
    }
}
