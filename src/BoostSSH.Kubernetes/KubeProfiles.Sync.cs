using BoostSSH.Sync;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeProfiles
{
    private Func<SyncState>? readVault;
    private Action<Action<SyncState>>? editVault;
    private SyncState? boundState;
    private TeamView[] boundTeams = [];
    private sealed class MigrationConflict() : InvalidOperationException(
        "Review the Kubernetes conflict in Sync before continuing.");

    // Run under the broker's account lock. The encrypted vault is authoritative.
    // The old catalog is rewritten only after a successful durable migration.
    internal void Catalog(Func<SyncState> read, Action<Action<SyncState>> edit, Action<Guid> invalidate,
        TeamView[] teams)
    {
        lock (unlockGate)
        {
            if (read() == boundState && boundTeams.SequenceEqual(teams)) return;
            var local = store.Load();
            var pending = new Dictionary<Guid, LocalProfile>();
            var legacy = new Dictionary<string, Dictionary<string, string?>>();
            foreach (var profile in local.Where(p => p.VaultRevision == null))
            {
                if (profile.Protection != null || profile.PendingMigration)
                {
                    pending.Add(profile.Id, profile);
                    continue;
                }
                try
                {
                    var fields = PortableProfile.Write(profile);
                    var id = profile.Id.ToString();
                    BackupRows.ValidateRow(SyncState.KubernetesKind, new(id, 0, fields));
                    legacy.Add(id, fields);
                }
                catch (Exception e) when (e is InvalidDataException or FormatException or System.Text.DecoderFallbackException)
                {
                    // Keep a locally usable legacy profile (e.g. one expanded
                    // beyond the portable size cap) without blocking the vault.
                    pending.Add(profile.Id, profile with { PendingMigration = true });
                }
            }
            if (legacy.Count != 0)
                edit(state =>
                {
                    foreach (var (id, fields) in legacy) state.MigrateKubernetes(id, fields);
                });

            var next = read();
            var previous = local.ToDictionary(p => p.Id);
            var catalog = new Dictionary<Guid, LocalProfile>(pending);
            foreach (var id in pending.Keys) previous.Remove(id);
            void Load(SyncState.ClusterRecord record, string? collection)
            {
                var id = Guid.Parse(record.Row.Id);
                if (pending.ContainsKey(id)) return;
                if (catalog.ContainsKey(id))
                    throw new InvalidDataException("A Kubernetes profile ID is already in use.");
                previous.Remove(id, out var cached);
                if (cached != null && cached.CollectionId == collection &&
                    (cached.VaultRevision == record.Revision || cached.VaultRevision == null))
                {
                    if (!cached.Conflict && record.Conflict) invalidate(id);
                    catalog.Add(id, cached with { VaultRevision = record.Revision, Conflict = record.Conflict });
                    return;
                }
                if (cached != null)
                {
                    Forget(id);
                    invalidate(id);
                }
                catalog.Add(id, PortableProfile.Read(record.Row, record.Revision) with
                    { Conflict = record.Conflict, CollectionId = collection });
            }
            foreach (var record in next.KubernetesProfiles()) Load(record, null);
            foreach (var team in teams)
                foreach (var record in team.KubernetesProfiles) Load(record, team.Collection.Id);
            foreach (var id in previous.Keys)
            {
                invalidate(id);
                Forget(id);
                ClearPreferences(id);
            }
            store.Bind(catalog.Values.ToArray());
            readVault = read;
            editVault = edit;
            boundState = next;
            boundTeams = teams;
        }
    }

    private void Persist(LocalProfile[] items, Guid id)
    {
        var prior = store.Load();
        var before = prior.SingleOrDefault(p => p.Id == id);
        if (before?.Conflict == true || before?.CollectionId != null)
            throw new InvalidDataException("This Kubernetes profile is read-only.");
        if (editVault == null) { store.Save(items); return; }

        var index = Array.FindIndex(items, p => p.Id == id);
        var after = index < 0 ? null : items[index];
        string key = id.ToString();
        if (after?.Protection is { Portable: null } || after == null && before?.VaultRevision == null)
        {
            // Allow a local rename while legacy credentials are locked.
            store.Save(items);
            return;
        }
        editVault(state =>
        {
            if (after == null) state.DeleteKubernetes(key);
            else
            {
                var fields = PortableProfile.Write(after);
                if (before?.VaultRevision != null && before.Context == after.Context && before.Config == after.Config &&
                    before.Protection == after.Protection &&
                    state.Snapshot.Get(SyncState.KubernetesKind + ":" + key) is { } original)
                {
                    // Retain the original normalized bytes on metadata edits,
                    // including Android's encrypted private key and passphrase.
                    fields["configuration"] = original.Get("configuration");
                    fields["contexts"] = original.Get("contexts");
                    fields["server"] = original.Get("server");
                }
                if (before is { VaultRevision: null }) state.MigrateKubernetes(key, fields);
                else state.PutKubernetes(key, fields);
            }
        });
        if (after != null)
        {
            var row = readVault!().KubernetesProfiles().SingleOrDefault(r => r.Row.Id == key);
            if (row == null || row.Conflict)
            {
                // The old catalog collided with a remote delete or edit. It
                // was merged as a separate revision and now awaits review.
                store.Save(items.Where(p => p.Id != id));
                boundState = null;
                throw new MigrationConflict();
            }
            items[index] = after with { VaultRevision = row.Revision, PendingMigration = false };
        }
        store.Save(items);
    }
}
