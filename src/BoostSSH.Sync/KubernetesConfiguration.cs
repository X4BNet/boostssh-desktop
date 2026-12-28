using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoostSSH.Sync;

// Android's portable kubeconfig schema. A closed vocabulary keeps executable
// credential providers, filesystem paths and runtime OIDC grants out of backups.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record KubernetesConfiguration(string Server, string Authentication, string? ServerName = null,
    string? Ca = null, bool Insecure = false, string? Token = null, string? Certificate = null, string? Key = null,
    string? KeyPassphrase = null, string? OidcIssuer = null, string? OidcClient = null, string? OidcScopes = null,
    KubernetesConfiguration.Protection? PassphraseProtection = null)
{
    public override string ToString() => Server;
    internal const string Domain = "boostssh.kubernetes.credentials.v1";
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Protection(int Version, JsonElement WrappedKey, string Secrets)
    {
        public override string ToString() => "Protected";

        internal byte[] Packet()
        {
            if (Version != 2 || WrappedKey.ValueKind != JsonValueKind.Object ||
                !WrappedKey.TryGetProperty("deviceId", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() != Domain || !Secrets.StartsWith("pp1:", StringComparison.Ordinal))
                throw Wire.Invalid();
            byte[] packet;
            try { packet = Convert.FromBase64String(Secrets[4..]); }
            catch (FormatException) { throw Wire.Invalid(); }
            return packet.Length >= 28 ? packet : throw Wire.Invalid();
        }
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Context(string Name, string Namespace, KubernetesConfiguration Configuration);

    internal void Validate()
    {
        if (!Uri.TryCreate(Server, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length + uri.Fragment.Length + uri.Query.Length != 0 || Server.Any(char.IsControl) ||
            Authentication is not ("token" or "certificate" or "oidc") ||
            string.IsNullOrEmpty(Certificate) != string.IsNullOrEmpty(Key) ||
            Authentication == "certificate" && string.IsNullOrEmpty(Certificate) && PassphraseProtection == null ||
            Authentication == "oidc" && (!string.IsNullOrEmpty(Token) || !string.IsNullOrEmpty(Certificate) ||
                string.IsNullOrWhiteSpace(OidcIssuer) || string.IsNullOrWhiteSpace(OidcClient)))
            throw Wire.Invalid();
        if (PassphraseProtection is { } envelope)
        {
            if (Token != null || Certificate != null || Key != null || KeyPassphrase != null) throw Wire.Invalid();
            envelope.Packet();
        }
    }

    internal static string ForWindow(VaultRow row, string revision) =>
        JsonSerializer.Serialize(new KubernetesConfiguration(row.Get("server")!, "token",
            Token: SyncState.Marker(row.Id, revision)), Wire.Options);

    internal static (Context Selected, Context[] Others, string[] Groups) Read(VaultRow row)
    {
        var config = row.Get("configuration") ?? throw Wire.Invalid();
        var others = row.Get("contexts") ?? "[]";
        if (Encoding.UTF8.GetByteCount(config) + Encoding.UTF8.GetByteCount(others) > 2 * 1024 * 1024 ||
            string.IsNullOrWhiteSpace(row.Get("name")) ||
            row.Get("sshConnectionId") == null || row.Get("pin") is not ("Auto" or ['1', '.', >= '0' and <= '9', >= '0' and <= '9']))
            throw Wire.Invalid();
        var selected = new Context(row.Get("context") ?? throw Wire.Invalid(), row.Get("namespace") ?? throw Wire.Invalid(),
            Wire.Decode<KubernetesConfiguration>(Encoding.UTF8.GetBytes(config)));
        selected.Configuration.Validate();
        if (selected.Configuration.Server != row.Get("server") || selected.Configuration.KeyPassphrase != null)
            throw Wire.Invalid();
        if (row.Get("sshConnectionId") is { Length: > 0 } route) Wire.RequireId(route);
        var groups = Wire.Decode<string[]>(Encoding.UTF8.GetBytes(row.Get("groupIds") ?? throw Wire.Invalid()));
        foreach (string id in groups) Wire.RequireId(id);
        var alternatives = Wire.Decode<Context[]>(Encoding.UTF8.GetBytes(others));
        if (selected.Configuration.PassphraseProtection != null && alternatives.Length > 0) throw Wire.Invalid();
        HashSet<string> names = [selected.Name];
        foreach (var other in alternatives)
        {
            if (other == null || string.IsNullOrWhiteSpace(other.Name) || string.IsNullOrWhiteSpace(other.Namespace) || !names.Add(other.Name) ||
                other.Configuration.PassphraseProtection != null || other.Configuration.KeyPassphrase != null) throw Wire.Invalid();
            other.Configuration.Validate();
        }
        return (selected, alternatives, groups);
    }
}

public sealed partial class SyncState
{
    internal const string KubernetesKind = "KubernetesProfile";

    internal sealed record ClusterRecord(VaultRow Row, string Revision, bool Conflict);
    internal IEnumerable<ClusterRecord> KubernetesProfiles()
    {
        foreach (var (key, versions) in Snapshot.Records)
        {
            if (VaultSnapshot.Kind(key) != KubernetesKind) continue;
            var visible = VaultSnapshot.Visible(versions);
            if (visible.Record is { } row) yield return new(row, visible.Dot, VersionsDiffer(versions));
        }
    }

    // An old catalog has no causal knowledge of Drive. Merge it as a separate
    // replica so concurrent edits and deletes remain available for review.
    internal void MigrateKubernetes(string id, Dictionary<string, string?> fields)
    {
        string key = KubernetesKind + ":" + id;
        if (!Snapshot.Records.TryGetValue(key, out var versions))
        {
            if (!Data.DeviceRows.ContainsKey("DeletedItem:" + id)) PutKubernetes(id, fields);
            return;
        }
        var row = new VaultRow(id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), fields, Owner, Owner);
        if (versions.Any(v => v.Record?.SameValues(row) == true)) return;
        var legacy = VaultSnapshot.Empty(VaultId);
        legacy.Write(key, row, Guid.NewGuid().ToString());
        Snapshot.Merge(legacy);
        Data.Dirty = true;
    }

    internal void PutKubernetes(string id, Dictionary<string, string?> fields)
    {
        BackupRows.ValidateRow(KubernetesKind, new(id, 0, fields));
        CheckEditable(KubernetesKind + ":" + id);
        // Clear old alternate contexts when replacing a multi-context config.
        Put(KubernetesKind, id, [("contexts", null), .. fields.Select(p => (p.Key, (object?)p.Value))]);
    }

    internal void DeleteKubernetes(string id)
    {
        string key = KubernetesKind + ":" + id;
        CheckEditable(key);
        RemoveConnectionIcon(id, true);
        Tombstone(key);
    }
}
