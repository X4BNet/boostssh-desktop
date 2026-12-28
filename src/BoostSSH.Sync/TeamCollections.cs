using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Sync;

public sealed record TeamCollection(string Id, string Name, string FolderId, long Epoch);

// Deliberately separate from SyncState. A team view cannot be exported as a personal vault or
// silently used offline after permissions have changed. Reopen a collection before launching.
public sealed class TeamView
{
    public TeamCollection Collection { get; }
    public bool CanEdit { get; }
    public bool CanShare { get; }
    public IReadOnlyList<SyncedConnection> Connections { get; }
    public IReadOnlyList<SyncedIdentity> Identities { get; }
    public IReadOnlyList<SyncedSnippet> Snippets { get; }
    public IReadOnlyList<SyncedForward> Forwards { get; }
    public IReadOnlySet<string> BlockedConnections { get; }
    internal IReadOnlyList<SyncState.ClusterRecord> KubernetesProfiles { get; }

    internal TeamView(TeamCollection collection, DriveStore.Folder folder, SyncState team, SyncState personal)
    {
        KubernetesProfiles = team.KubernetesProfiles().ToArray();
        Collection = collection;
        CanEdit = folder.Capabilities.CanAddChildren;
        CanShare = folder.Capabilities.CanShare;
        var blocked = team.BlockedConnections.ToHashSet();
        var conflicts = personal.Conflicts.ToHashSet();
        var identities = team.Identities.ToDictionary(i => i.Id);
        var snippets = team.Snippets.ToDictionary(s => s.Id);
        List<SyncedConnection> connections = [];
        foreach (var connection in team.Connections)
        {
            string binding = "DriveIdentityBinding:" + connection.Id;
            if (conflicts.Contains(binding)) blocked.Add(connection.Id);
            if (personal.Snapshot.Get(binding)?.Get("identity") is not { } identityId)
            {
                connections.Add(connection);
                continue;
            }
            var identity = personal.Identities.FirstOrDefault(i => i.Id == identityId);
            if (identity is null || conflicts.Contains("Identity:" + identityId) ||
                conflicts.Contains("Snippet:" + identity.SnippetId))
            {
                blocked.Add(connection.Id);
                connections.Add(connection);
                continue;
            }
            // Private assignments affect this projection only. Never add them to the shared snapshot.
            identities[identity.Id] = identity;
            if (personal.Snippets.FirstOrDefault(s => s.Id == identity.SnippetId) is { } snippet)
                snippets[snippet.Id] = snippet;
            connections.Add(connection with { IdentityId = identityId, Username = identity.Username });
        }
        for (int i = 0; i < 8; i++)
            foreach (var c in connections)
                if (c.ViaId is not null && blocked.Contains(c.ViaId)) blocked.Add(c.Id);
        Connections = connections;
        Identities = identities.Values.ToList();
        Snippets = snippets.Values.ToList();
        Forwards = team.Forwards;
        BlockedConnections = blocked;
    }
}

internal sealed record CollectionLink(string Id, string Name, string Parent, long Epoch,
    string Key, string? Code = null, string? HeaderId = null)
{
    internal TeamCollection Public => new(Id, Name, Parent, Epoch);
    public override string ToString() => Name;
}

// Only the personal snapshot carries CollectionLink and DriveIdentityBinding. This separate
// local journal tracks per-folder replay boundaries and an encrypted unacknowledged copy.
internal sealed class TeamJournal
{
    public required string Folder { get; init; }
    public long Epoch { get; init; }
    public required string HeaderDigest { get; init; }
    public Dictionary<string, Received> Received { get; set; } = [];
    public HashSet<string> Members { get; set; } = [];
    public Envelope? Pending { get; set; }
    public string? PendingFingerprint { get; set; }
}

public sealed partial class SyncState
{
    public IReadOnlyList<TeamCollection> Collections
    {
        get
        {
            var conflicts = Conflicts.ToHashSet();
            return Snapshot.Rows("CollectionLink").Where(row => !conflicts.Contains("CollectionLink:" + row.Id))
                .Select(row => ReadLink(row.Id).Public).ToList();
        }
    }

    internal CollectionLink ReadLink(string id)
    {
        string key = "CollectionLink:" + id;
        CheckEditable(key);
        if (Snapshot.Get(key)?.Get("json") is not { } raw) throw new InvalidOperationException("Collection unavailable.");
        var link = Wire.Decode<CollectionLink>(Encoding.UTF8.GetBytes(raw));
        if (link.Id != id || link.Id == VaultId || link.Epoch < 1 || link.Parent == "appDataFolder") throw Wire.Invalid();
        return link;
    }

    internal void AddLink(CollectionLink link)
    {
        string key = "CollectionLink:" + link.Id;
        CheckEditable(key);
        if (Snapshot.Get(key) is not null)
        {
            var existing = ReadLink(link.Id);
            if (existing.Parent != link.Parent || existing.Epoch > link.Epoch ||
                existing.Epoch == link.Epoch && existing.Key != link.Key) throw Wire.Invalid();
        }
        Snapshot.Write(key, new(link.Id, 0, new() { ["json"] = Encoding.UTF8.GetString(Wire.Encode(link)) }), Data.Device);
        Data.Dirty = true;
    }

    public void LeaveCollection(string collectionId)
    {
        Capture?.Invoke(new RecordRemoval("collection", collectionId));
        _ = ReadLink(collectionId);
        Snapshot.Write("CollectionLink:" + collectionId, null, Data.Device);
        Data.Dirty = true;
        RetireDepartedCollections();
    }

    internal void RetireDepartedCollections()
    {
        foreach (var (id, journal) in Data.Teams.ToArray())
        {
            // A concurrent deletion hides a link while the user can still keep
            // it. Retain its journal and personal assignments until then.
            if (Snapshot.Records.TryGetValue("CollectionLink:" + id, out var versions)
                && versions.Any(v => !v.Deleted)) continue;
            foreach (string connection in journal.Members)
            {
                string binding = "DriveIdentityBinding:" + connection;
                if (Snapshot.Get(binding) is null) continue;
                Snapshot.Write(binding, null, Data.Device);
                Data.Dirty = true;
            }
            Data.Teams.Remove(id);
        }
    }
}

public sealed partial class DriveSyncClient
{
    private static void RequireShared(VaultSnapshot snapshot)
    {
        if (snapshot.CollectionKeys.Count != 0 || snapshot.PrivateBindings.Count != 0 ||
            snapshot.Records.Keys.Any(k => VaultSnapshot.Kind(k) is "ConfigField" or "ConfigValue" or "Host"
                or "CollectionLink" or "DriveIdentityBinding"))
            throw new InvalidDataException("Private configuration is not allowed in a shared collection.");
    }

    private async Task<SyncState> VerifyPersonalAsync(SyncState personal, CancellationToken cancellation)
    {
        if (!personal.IsLinked) throw new InvalidOperationException("Connect your personal vault before using collections.");
        var header = await HeaderAsync(personal.VaultId, personal.Data.Epoch, cancellation).ConfigureAwait(false);
        if (header.Digest != personal.Data.HeaderDigest) throw Wire.Invalid();
        var latest = personal.Copy();
        await DownloadAsync(latest, cancellation).ConfigureAwait(false);
        latest.VerifiedDeviceCounter = latest.Snapshot.Clock.GetValueOrDefault(latest.Data.Device);
        latest.RetireDepartedCollections();
        return latest;
    }

    private DriveSyncClient Scoped(DriveStore.Folder folder, Action<SyncState>? save = null)
    {
        if (folder.Id == "appDataFolder" || folder.Trashed ||
            folder.MimeType != "application/vnd.google-apps.folder") throw Wire.Invalid();
        return new DriveSyncClient(authenticatedClient, save, new DriveStore(authenticatedClient, folder.Id, folder.DriveId));
    }

    public async Task<SyncState> CreateCollectionAsync(SyncState personal, string parentFolderId, string name,
        string recoveryCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120)
            throw new ArgumentException("Enter a collection name up to 120 characters.");
        var result = await VerifyPersonalAsync(personal, cancellationToken).ConfigureAwait(false);
        var secret = VaultCrypto.RecoverySecret(recoveryCode);
        var root = RandomNumberGenerator.GetBytes(32);
        try
        {
            var folder = await store.CreateFolderAsync(parentFolderId, name.Trim(), cancellationToken).ConfigureAwait(false);
            var scoped = Scoped(folder);
            var id = Guid.NewGuid().ToString();
            var header = VaultCrypto.Encrypt(root, secret, "key-wrap", id, 1, personal.Data.Device, 1);
            var created = await scoped.store.CreateAsync(header, cancellationToken).ConfigureAwait(false);
            result.AddLink(new(id, folder.Name, folder.Id, 1, Convert.ToBase64String(root), recoveryCode, created.FileId));
            result.Data.Teams[id] = new() { Folder = folder.Id, Epoch = 1, HeaderDigest = created.Digest };
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(root);
        }
    }

    public async Task<SyncState> JoinCollectionAsync(SyncState personal, string folderId, string recoveryCode,
        CancellationToken cancellationToken = default)
    {
        var result = await VerifyPersonalAsync(personal, cancellationToken).ConfigureAwait(false);
        var folder = await store.FolderAsync(folderId, cancellationToken).ConfigureAwait(false);
        var scoped = Scoped(folder);
        var headers = await scoped.HeadersAsync(null, cancellationToken).ConfigureAwait(false);
        if (headers.Count != 1 || headers.ContainsKey(personal.VaultId))
            throw new InvalidDataException("Choose a folder containing one BoostSSH team vault.");
        var header = headers.Values.Single();
        var envelope = header.Envelope;
        var secret = VaultCrypto.RecoverySecret(recoveryCode);
        byte[] root;
        try { root = VaultCrypto.Decrypt(envelope, secret, "key-wrap", envelope.VaultId, envelope.Epoch); }
        finally { CryptographicOperations.ZeroMemory(secret); }
        try
        {
            if (root.Length != 32) throw Wire.Invalid();
            var link = new CollectionLink(envelope.VaultId, folder.Name, folder.Id, envelope.Epoch,
                Convert.ToBase64String(root), recoveryCode, header.FileId);
            result.AddLink(link);
            await scoped.ReadTeamAsync(result, link, root, header, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(root); }
    }

    public Task<TeamView> OpenCollectionAsync(SyncState personal, string collectionId,
        CancellationToken cancellationToken = default) =>
        AccessCollectionAsync(personal, collectionId, null, cancellationToken);

    public Task<TeamView> PublishConnectionAsync(SyncState personal, string collectionId, PublicationPreview reviewed,
        CancellationToken cancellationToken = default) =>
        AccessCollectionAsync(personal, collectionId, reviewed, cancellationToken);

    private async Task<TeamView> AccessCollectionAsync(SyncState personal, string collectionId, PublicationPreview? reviewed,
        CancellationToken cancellation)
    {
        var next = await VerifyPersonalAsync(personal, cancellation).ConfigureAwait(false);
        var link = next.ReadLink(collectionId);
        var folder = await store.FolderAsync(link.Parent, cancellation).ConfigureAwait(false);
        if (reviewed is not null && !folder.Capabilities.CanAddChildren)
            throw new InvalidOperationException("This collection is read-only.");
        var scoped = Scoped(folder, staged =>
        {
            var journal = next.Data.Teams[collectionId];
            journal.Pending = staged.Data.PendingUpload;
            journal.PendingFingerprint = reviewed!.Fingerprint;
            checkpoint?.Invoke(next.Copy());
        });
        var header = await scoped.HeaderAsync(collectionId, link.Epoch, cancellation).ConfigureAwait(false);
        byte[] root = Convert.FromBase64String(link.Key);
        try
        {
            if (root.Length != 32) throw Wire.Invalid();
            if (link.Code is not null)
            {
                var secret = VaultCrypto.RecoverySecret(link.Code);
                try
                {
                    var unwrapped = VaultCrypto.Decrypt(header.Envelope, secret, "key-wrap", link.Id, link.Epoch);
                    try { if (!CryptographicOperations.FixedTimeEquals(root, unwrapped)) throw Wire.Invalid(); }
                    finally { CryptographicOperations.ZeroMemory(unwrapped); }
                }
                finally { CryptographicOperations.ZeroMemory(secret); }
            }
            var team = await scoped.ReadTeamAsync(next, link, root, header, cancellation).ConfigureAwait(false);
            var journal = next.Data.Teams[collectionId];
            if (reviewed is not null)
                await scoped.PublishSelectionAsync(next, team, journal, reviewed, cancellation).ConfigureAwait(false);
            journal.Members.UnionWith(team.Connections.Select(c => c.Id));
            var view = new TeamView(link.Public, folder, team, next);
            checkpoint?.Invoke(next);
            return view;
        }
        finally { CryptographicOperations.ZeroMemory(root); }
    }

    private async Task<SyncState> ReadTeamAsync(SyncState personal, CollectionLink link, byte[] root,
        DriveStore.Object header, CancellationToken cancellation)
    {
        var journals = personal.Data.Teams;
        if (journals.TryGetValue(link.Id, out var previous))
        {
            if (previous.Folder != link.Parent || previous.Epoch > link.Epoch ||
                previous.Epoch == link.Epoch && previous.HeaderDigest != header.Digest) throw Wire.Invalid();
            if (previous.Epoch != link.Epoch && previous.Pending is not null)
                throw new InvalidOperationException("The key changed while a team upload was pending.");
        }
        if (previous?.Epoch != link.Epoch)
            journals[link.Id] = new() { Folder = link.Parent, Epoch = link.Epoch, HeaderDigest = header.Digest };
        var journal = journals[link.Id];
        var team = new SyncState(new()
        {
            Version = 1, Device = personal.Data.Device, Snapshot = VaultSnapshot.Empty(link.Id),
            Root = root, HeaderDigest = header.Digest, Epoch = link.Epoch, Received = journal.Received
        });
        await DownloadAsync(team, cancellation).ConfigureAwait(false);
        // Reject ID aliasing across vaults before projecting any private login assignments.
        var localIds = personal.Snapshot.Records.Keys.Where(k => VaultSnapshot.Kind(k) != "DriveIdentityBinding")
            .Select(VaultSnapshot.Id).ToHashSet();
        foreach (var (id, other) in journals)
            if (id != link.Id) localIds.UnionWith(other.Members);
        if (team.Snapshot.Records.Keys.Any(k => localIds.Contains(VaultSnapshot.Id(k)))) throw Wire.Invalid();
        journal.Members.UnionWith(team.Connections.Select(c => c.Id));
        return team;
    }
}
