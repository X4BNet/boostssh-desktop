using System.Text;

namespace BoostSSH.Sync;

internal sealed record PreferenceChange(string Name, string Value);
internal sealed record RecordRemoval(string Kind, string Id);
internal sealed record ConflictDecision(SyncConflict Reviewed, string Dot);

public sealed partial class SyncState
{
    // Construct a fresh allowlisted projection. In particular, never serialize a
    // vault root, device rows, journals, pending envelopes or collection secrets.
    internal SyncState WindowProjection()
    {
        var view = new LocalVault
        {
            Version = 1, Device = Data.Device,
            Snapshot = new VaultSnapshot
            {
                VaultId = VaultId, PayloadVersion = 2, Clock = new(Snapshot.Clock), Records = []
            }
        };
        foreach (var (key, revisions) in Snapshot.Records)
        {
            var kind = VaultSnapshot.Kind(key);
            // Reuse a marker for equivalent concurrent edits. Redaction must
            // not manufacture conflicts between identical Kubernetes rows.
            string MarkerFor(Revision r) => kind == KubernetesKind ?
                revisions.First(v => v.Equivalent(r)).Dot : r.Dot;
            view.Snapshot.Records[key] = revisions.Select(r =>
                r.Record is null ? r : r with { Record = DisplayRow(kind, r.Record, MarkerFor(r)) }).ToList();
        }
        return new(view) { LinkedView = IsLinked };
    }

    private static VaultRow DisplayRow(string kind, VaultRow row, string revision)
    {
        if (kind == KubernetesKind)
        {
            // Do not expose any configuration, including alternate contexts or OIDC settings.
            var metadata = new Dictionary<string, string?>(row.Values);
            metadata.Remove("contexts");
            metadata["configuration"] = KubernetesConfiguration.ForWindow(row, revision);
            return row with { Values = metadata };
        }
        if (kind == "CollectionLink")
        {
            var link = Wire.Decode<CollectionLink>(Encoding.UTF8.GetBytes(row.Get("json")!));
            var clean = new CollectionLink(link.Id, link.Name, link.Parent, link.Epoch, "", HeaderId: revision);
            return row with { Values = new() { ["json"] = Encoding.UTF8.GetString(Wire.Encode(clean)) } };
        }
        if (kind != "Identity") return row;
        var fields = row.Values.Where(x => x.Key is "nickname" or "username" or "snippet" or "passUpdated" or "keyUpdated")
            .ToDictionary();
        foreach (var field in new[] { "password", "privatekey", "privatekeyPassword" })
            if (!string.IsNullOrEmpty(row.Get(field))) fields[field] = Marker(row.Id, revision);
        return row with { Values = fields };
    }

    internal const string Saved = "\0saved:";
    internal static string Marker(string id, string revision) => Saved + id + ":" + revision;

    // Retention is explicit and bound to the original version. Markers cannot
    // retrieve data and never enter the stored or synced representation.
    internal SyncedIdentity RestoreFields(SyncedIdentity draft, Action<string>? retained = null)
    {
        string Original(string value, string field)
        {
            if (!value.StartsWith(Saved, StringComparison.Ordinal)) return value;
            string id = value[Saved.Length..].Split(':')[0];
            if (!Snapshot.Records.TryGetValue("Identity:" + id, out var versions)
                || VaultSnapshot.Visible(versions) is not { Record: { } row } current
                || Marker(id, current.Dot) != value || row.Get(field) is not { } saved)
                throw new InvalidOperationException("This identity changed. Review the saved login again.");
            retained?.Invoke(id);
            return saved;
        }
        return draft with
        {
            Password = Original(draft.Password, "password"),
            PrivateKey = Original(draft.PrivateKey, "privatekey"),
            Passphrase = Original(draft.Passphrase, "privatekeyPassword")
        };
    }
}
