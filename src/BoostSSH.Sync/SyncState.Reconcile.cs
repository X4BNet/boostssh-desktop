namespace BoostSSH.Sync;

public sealed partial class SyncState
{
    // Broker approvals depend on the full records (including secrets and
    // conflict choices), not the transfer journal or a particular upload.
    internal static bool SameContent(SyncState left, SyncState right) =>
        ReferenceEquals(left, right) || left.VaultId == right.VaultId && left.IsLinked == right.IsLinked &&
        SameRecords(left.Snapshot, right.Snapshot);

    private static bool SameMetadata(VaultSnapshot left, VaultSnapshot right)
    {
        static bool SameMap(Dictionary<string, string> a, Dictionary<string, string> b) =>
            a.Count == b.Count && a.All(p => b.GetValueOrDefault(p.Key) == p.Value);
        return SameMap(left.CollectionKeys, right.CollectionKeys) && SameMap(left.PrivateBindings, right.PrivateBindings);
    }

    private static bool SameRecords(VaultSnapshot left, VaultSnapshot right)
    {
        if (left.Records.Count != right.Records.Count || !SameMetadata(left, right)) return false;
        foreach (var (key, rows) in left.Records)
            if (!SameVersions(rows, right.Records.GetValueOrDefault(key))) return false;
        return true;
    }

    private static bool SameVersions(List<Revision> left, List<Revision>? right)
    {
        if (right == null || left.Count != right.Count) return false;
        foreach (var row in left)
        {
            bool found = false;
            foreach (var other in right)
                if (row.Counter == other.Counter && row.Device == other.Device && row.SameRevision(other))
                {
                    found = true;
                    break;
                }
            if (!found) return false;
        }
        return true;
    }

    /// <summary>
    /// Combine an operation's edits since baseline with an independent durable
    /// result. Incoming owns the personal link, epoch and acknowledgement. All
    /// three inputs remain reusable by their callers after the commit.
    /// </summary>
    internal static SyncState Reconcile(SyncState baseline, SyncState current, SyncState incoming)
    {
        if (baseline.VaultId != current.VaultId || baseline.Data.Device != current.Data.Device ||
            current.Data.Epoch != baseline.Data.Epoch || incoming.Data.Epoch < baseline.Data.Epoch ||
            baseline.VaultId != incoming.VaultId && (baseline.IsLinked || !incoming.IsLinked))
            throw new InvalidOperationException("The active Drive vault changed. Reopen the operation.");

        var result = incoming.Copy();
        if (ReferenceEquals(baseline, current)) return result;
        var local = current.Copy().Data;
        var target = result.Data;
        // Reuse the cumulative register's conflict and tombstone semantics.
        // Replay only rows changed on this branch, never the stale baseline.
        var edits = new VaultSnapshot
        {
            PayloadVersion = 2, VaultId = result.VaultId, Clock = local.Snapshot.Clock,
            CollectionKeys = local.Snapshot.CollectionKeys, PrivateBindings = local.Snapshot.PrivateBindings,
            Records = local.Snapshot.Records.Where(p =>
                !SameVersions(p.Value, baseline.Snapshot.Records.GetValueOrDefault(p.Key)) &&
                !SameVersions(p.Value, incoming.Snapshot.Records.GetValueOrDefault(p.Key))).ToDictionary()
        };
        if (edits.Records.Count > 0 || !SameMetadata(edits, baseline.Snapshot))
        {
            SeparateConcurrentWrites(edits, current, baseline.Snapshot, incoming.Snapshot);
            result.Snapshot.Merge(edits);
            if (!SameRecords(result.Snapshot, incoming.Snapshot)) target.Dirty = true;
        }

        foreach (var key in baseline.Data.DeviceRows.Keys)
            if (!local.DeviceRows.ContainsKey(key)) target.DeviceRows.Remove(key);
        foreach (var (key, row) in local.DeviceRows)
            if (!baseline.Data.DeviceRows.TryGetValue(key, out var prior) || prior.Modified != row.Modified ||
                prior.OwnerId != row.OwnerId || prior.LastUpdatedById != row.LastUpdatedById || !prior.SameValues(row))
                target.DeviceRows[key] = row;

        // Rotation resets personal replay boundaries. A previous epoch's
        // reserved envelope cannot be used under the replacement key.
        if (local.Epoch == target.Epoch && local.Device == target.Device)
            target.PendingUpload = MergeTransfer(target.Received, local.Received, target.PendingUpload, local.PendingUpload);
        if (target.PendingUpload != null) target.Dirty = true;
        foreach (var (id, journal) in local.Teams)
        {
            if (!target.Teams.TryGetValue(id, out var latest))
                target.Teams[id] = journal;
            else if (latest.Epoch != journal.Epoch)
            {
                var previous = latest.Epoch < journal.Epoch ? latest : journal;
                if (previous.Pending != null) throw new InvalidOperationException("The key changed while a team upload was pending.");
                if (latest.Epoch < journal.Epoch) target.Teams[id] = journal;
            }
            else
            {
                if (journal.Folder != latest.Folder || journal.HeaderDigest != latest.HeaderDigest) throw Wire.Invalid();
                latest.Members.UnionWith(journal.Members);
                latest.Pending = MergeTransfer(latest.Received, journal.Received, latest.Pending, journal.Pending);
                latest.PendingFingerprint = latest.Pending == null ? null :
                    latest.Pending == journal.Pending ? journal.PendingFingerprint : latest.PendingFingerprint;
            }
        }
        // A local leave can race with a fresh journal from another operation.
        // Keep the assignments only while a live link or review choice exists.
        result.RetireDepartedCollections();
        return result;
    }

    private static Envelope? MergeTransfer(Dictionary<string, Received> destination, Dictionary<string, Received> source,
        Envelope? pending, Envelope? local)
    {
        foreach (var (device, receipt) in source)
        {
            if (!destination.TryGetValue(device, out var previous) || previous.Sequence < receipt.Sequence)
                destination[device] = receipt;
            else if (previous.Sequence == receipt.Sequence && previous.SnapshotId != receipt.SnapshotId)
                throw Wire.Invalid();
        }
        if (local != null)
        {
            if (pending == null || pending.Sequence < local.Sequence) pending = local;
            else if (pending.Sequence == local.Sequence && pending != local) throw Wire.Invalid();
        }
        if (pending == null || !destination.TryGetValue(pending.InstallationId, out var own) ||
            own.Sequence < pending.Sequence) return pending;
        if (own.Sequence == pending.Sequence && own.SnapshotId != pending.SnapshotId) throw Wire.Invalid();
        return null;
    }

    private static void SeparateConcurrentWrites(VaultSnapshot edits, SyncState current, VaultSnapshot baseline,
        VaultSnapshot incoming)
    {
        // A cloud operation can itself write local revisions, for example
        // retiring private bindings or adding a collection link. When both
        // branches used the same next counter, give the uncommitted suffix a
        // distinct writer. Never renumber a dot that Drive may already know.
        string device = current.Data.Device;
        long previous = Math.Max(baseline.Clock.GetValueOrDefault(device), current.VerifiedDeviceCounter);
        long last = edits.Clock.GetValueOrDefault(device);
        if (last <= previous || incoming.Clock.GetValueOrDefault(device) <= previous) return;
        string writer = Guid.NewGuid().ToString();
        edits.Clock[device] = previous;
        edits.Clock[writer] = last - previous;
        foreach (var versions in edits.Records.Values)
            for (int i = 0; i < versions.Count; i++)
            {
                var revision = versions[i];
                if (revision.Context.GetValueOrDefault(device) > previous)
                {
                    revision.Context[writer] = revision.Context[device] - previous;
                    revision.Context[device] = previous;
                }
                if (revision.Device == device && revision.Counter > previous)
                    versions[i] = revision with { Device = writer, Counter = revision.Counter - previous };
            }
    }
}
