using System.Security.Cryptography;
using System.Text.Json;

namespace BoostSSH.Sync;

public sealed class PublicationPreview
{
    public string ConnectionId { get; }
    public bool IncludeCredentials { get; }
    public IReadOnlyList<string> Items { get; }
    internal string Fingerprint { get; }

    internal PublicationPreview(string id, bool credentials, IReadOnlyList<string> items, string fingerprint)
    {
        ConnectionId = id;
        IncludeCredentials = credentials;
        Items = items;
        Fingerprint = fingerprint;
    }
}

public sealed partial class SyncState
{
    public PublicationPreview PreviewPublication(string connectionId, bool includeCredentials = false) =>
        SelectPublication(connectionId, includeCredentials).Preview;

    private (PublicationPreview Preview, SortedDictionary<string, VaultRow> Rows) SelectPublication(
        string connectionId, bool credentials)
    {
        Wire.RequireId(connectionId);
        var selected = new SortedDictionary<string, VaultRow>(StringComparer.Ordinal);
        var descriptions = new List<string>();
        var conflicts = Conflicts.ToHashSet();

        void Include(string kind, string? id)
        {
            if (id is null) return;
            string key = kind + ":" + id;
            if (selected.ContainsKey(key)) return;
            if (conflicts.Contains(key)) throw new InvalidOperationException("Resolve conflicts before publishing.");
            var row = Snapshot.Get(key) ?? throw new InvalidOperationException("A required record is missing.");
            selected[key] = row;
            descriptions.Add(kind switch
            {
                "Connection" => $"Connection · {row.Get("nickname")} ({row.Get("address")}:{row.Get("port")})",
                KubernetesKind => $"Kubernetes · {row.Get("name")} ({row.Get("server")}) · " +
                    (credentials ? "All contexts including credentials" : "All contexts without credentials"),
                "Identity" => $"Shared login · {row.Get("nickname")} / {row.Get("username")} (includes passwords and keys)",
                "Snippet" => $"Startup snippet · {row.Get("name")} (includes command text)",
                "ConnectionGroup" => "Group · " + row.Get("name"),
                "ConnectionGroupMembership" => "Group membership",
                "PortForward" => $"Port forward · {row.Get("name")} ({row.Get("host")}:{row.Get("remotePort")})",
                _ => "Login assignment"
            });
            Include("Connection", row.Get("via"));
            Include("Snippet", row.Get("snippet"));
            Include("ConnectionGroup", row.Get("group"));
            if (credentials) Include("Identity", row.Get("identity"));
        }

        if (Snapshot.Records.ContainsKey(KubernetesKind + ":" + connectionId))
        {
            Include(KubernetesKind, connectionId);
            var cluster = selected[KubernetesKind + ":" + connectionId];
            var (primary, _, groups) = KubernetesConfiguration.Read(cluster);
            if (credentials && primary.Configuration.PassphraseProtection != null)
                throw new InvalidOperationException("This passphrase is bound to the original profile. Publish without credentials or prepare a separate copy.");
            foreach (var group in groups) Include("ConnectionGroup", group);
            if (cluster.Get("sshConnectionId") is { Length: > 0 } route) Include("Connection", route);
        }
        else Include("Connection", connectionId);
        foreach (string type in new[] { "ConnectionGroupMembership", "PortForward", "ConnectionIdentity" })
        {
            if (type == "ConnectionIdentity" && !credentials) continue;
            foreach (var row in Snapshot.Rows(type))
                if (selected.ContainsKey("Connection:" + row.Get("connection"))) Include(type, row.Id);
        }
        byte[] bytes = Wire.Encode(selected);
        try
        {
            string digest = Convert.ToHexString(SHA256.HashData(bytes));
            return (new(connectionId, credentials, descriptions.AsReadOnly(), digest), selected);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void PublishTo(SyncState team, PublicationPreview reviewed, bool alreadyStaged)
    {
        var selection = SelectPublication(reviewed.ConnectionId, reviewed.IncludeCredentials);
        if (selection.Preview.Fingerprint != reviewed.Fingerprint)
            throw new InvalidOperationException("This profile has changed. Review all included items again.");
        if (alreadyStaged) return;
        var ids = selection.Rows.Values.ToDictionary(r => r.Id, _ => Guid.NewGuid().ToString());
        foreach (var links in selection.Rows.Where(p => VaultSnapshot.Kind(p.Key) == "ConnectionIdentity")
            .Select(p => p.Value).GroupBy(r => r.Get("connection")!))
        {
            var primary = VaultSnapshot.PrimaryId(links.Key);
            var first = links.OrderBy(l => l.Id != primary).ThenBy(l => JavaOrder(l.Id)).First();
            ids[first.Id] = VaultSnapshot.PrimaryId(ids[links.Key]);
        }
        foreach (var (key, original) in selection.Rows)
        {
            string kind = VaultSnapshot.Kind(key);
            string id = ids[original.Id];
            var fields = new Dictionary<string, string?>(original.Values);
            if (kind == KubernetesKind)
            {
                var (primary, others, groups) = KubernetesConfiguration.Read(original);
                fields["groupIds"] = JsonSerializer.Serialize(groups.Select(g => ids[g]).Order(StringComparer.Ordinal));
                if (original.Get("sshConnectionId") is { Length: > 0 } route) fields["sshConnectionId"] = ids[route];
                if (!reviewed.IncludeCredentials)
                {
                    fields["configuration"] = JsonSerializer.Serialize(PublicConfig(primary.Configuration), Wire.Options);
                    if (others.Length > 0) fields["contexts"] = JsonSerializer.Serialize(others.Select(c =>
                        c with { Configuration = PublicConfig(c.Configuration) }), Wire.Options);
                }
            }
            foreach (string field in new[] { "via", "connection", "group", "identity", "snippet" })
                if (fields.GetValueOrDefault(field) is { } old) fields[field] = ids[old];
            team.Snapshot.Write(kind + ":" + id,
                new(id, original.Modified, fields, Owner, Owner), team.Data.Device);
        }
    }

    // Build a fresh public projection for every context. New credential fields
    // cannot become shareable by accident when the portable schema grows.
    private static KubernetesConfiguration PublicConfig(KubernetesConfiguration config) =>
        new(config.Server, config.Authentication == "oidc" ? "oidc" : "token", config.ServerName, config.Ca,
            config.Insecure, OidcIssuer: config.OidcIssuer, OidcClient: config.OidcClient, OidcScopes: config.OidcScopes);
}

public sealed partial class DriveSyncClient
{
    private async Task PublishSelectionAsync(SyncState personal, SyncState team, TeamJournal journal,
        PublicationPreview reviewed, CancellationToken cancellation)
    {
        var pending = journal.Pending;
        // The upload may have succeeded before its response was lost. Match
        // the downloaded receipt even if the source has since changed.
        bool acknowledged = false;
        if (pending is not null && journal.Received.TryGetValue(team.Data.Device, out var own)
            && own.Sequence >= pending.Sequence)
        {
            if (own.Sequence != pending.Sequence || own.SnapshotId != pending.SnapshotId) throw Wire.Invalid();
            acknowledged = journal.PendingFingerprint == reviewed.Fingerprint;
            pending = null;
        }
        if (pending is not null && journal.PendingFingerprint != reviewed.Fingerprint)
            throw new InvalidOperationException("Finish the pending team copy before publishing another profile.");
        personal.PublishTo(team, reviewed, acknowledged || pending is not null);
        if (pending is not null)
        {
            byte[] clear = VaultCrypto.Decrypt(pending, team.Data.Root!, "snapshot", team.VaultId, team.Data.Epoch);
            try
            {
                var staged = Wire.Decode<VaultSnapshot>(clear);
                RequireShared(staged);
                team.Snapshot.Merge(staged);
                team.Data.PendingUpload = pending;
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        if (!acknowledged) await PublishAsync(team, cancellation).ConfigureAwait(false);
        journal.Pending = null;
        journal.PendingFingerprint = null;
    }
}
