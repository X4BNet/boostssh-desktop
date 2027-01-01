using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoostSSH.Sync;

internal static class BackupRows
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Payload(int PayloadVersion, VaultRow[] Users, VaultRow[] ConfigFields,
        VaultRow[] ConfigValues, VaultRow[] Snippets, VaultRow[] Groups, VaultRow[] Identities,
        VaultRow[] Connections, VaultRow[] ConnectionIdentities, VaultRow[] GroupMemberships,
        VaultRow[] PortForwards, VaultRow[] Hosts, VaultRow[] ConnectionCounters, VaultRow[] DeletedItems,
        VaultRow[]? KubernetesProfiles = null);

    // Keep all 13 sections, even when empty. Android rejects partial v1 payloads.
    private sealed record Table(string Section, string Kind, Func<Payload, VaultRow[]> Rows, string[] Fields);
    private static readonly Table[] Tables =
    [
        new("users", "User", p => p.Users, ["disabled", "email", "family_name", "given_name", "name", "picture"]),
        new("configFields", "ConfigField", p => p.ConfigFields, ["name", "defaultValue"]),
        new("configValues", "ConfigValue", p => p.ConfigValues, ["field", "value"]),
        new("snippets", "Snippet", p => p.Snippets, ["content", "count", "name"]),
        new("groups", "ConnectionGroup", p => p.Groups, ["name"]),
        new("identities", "Identity", p => p.Identities, ["keyUpdated", "nickname", "passUpdated",
            "password", "privatekey", "privatekeyPassword", "snippet", "username"]),
        new("connections", "Connection", p => p.Connections, ["address", "backspaceMode", "group", "moshCommand",
            "nickname", "port", "snippet", "type", "via"]),
        new("connectionIdentities", "ConnectionIdentity", p => p.ConnectionIdentities, ["connection", "identity"]),
        new("groupMemberships", "ConnectionGroupMembership", p => p.GroupMemberships, ["connection", "group"]),
        new("portForwards", "PortForward", p => p.PortForwards, ["autoStart", "connection", "host", "localPort", "mode",
            "name", "openInBrowser", "remotePort", "useAsProxy"]),
        new("hosts", "Host", p => p.Hosts, ["hostname", "type", "fingerprint", "key"]),
        new("connectionCounters", "ConnectionCounter", p => p.ConnectionCounters, ["connection", "count"]),
        new("kubernetesProfiles", SyncState.KubernetesKind, p => p.KubernetesProfiles ?? [],
            ["name", "context", "namespace", "server", "sshConnectionId", "pin", "groupIds", "configuration", "contexts"]),
        new("deletedItems", "DeletedItem", p => p.DeletedItems, [])
    ];

    internal static void Write(SyncState state, Utf8JsonWriter json, long limit, CancellationToken cancellation)
    {
        json.WriteStartObject();
        json.WriteNumber("payloadVersion", 1);
        // Drive can remove a connection or recreate a deleted row on another
        // device. Only export device-local metadata consistent with this backup.
        // The deletedItems section comes last, after every live row.
        HashSet<string> live = [];
        foreach (var table in Tables)
        {
            if (table.Kind == SyncState.KubernetesKind && !state.Snapshot.Rows(table.Kind).Any()) continue;
            json.WriteStartArray(table.Section);
            foreach (var row in Rows(state, table.Kind))
            {
                cancellation.ThrowIfCancellationRequested();
                if (MissingParent(state, table.Kind, row)) continue;
                if (table.Kind == "DeletedItem" && live.Contains(row.Id)) continue;
                live.Add(row.Id);
                JsonSerializer.Serialize(json, WithAvailableOwners(state, row), Wire.Options);
                if (json.BytesCommitted + json.BytesPending > limit) throw Wire.Invalid();
                // JsonSerializer flushes the writer at each complete row.
            }
            json.WriteEndArray();
        }
        json.WriteEndObject();
        if (json.BytesCommitted + json.BytesPending > limit) throw Wire.Invalid();
        json.Flush();
    }

    private static IEnumerable<VaultRow> Rows(SyncState state, string kind) =>
        state.Snapshot.Rows(kind).Concat(state.Data.DeviceRows.Where(p => VaultSnapshot.Kind(p.Key) == kind).Select(p => p.Value));

    private static VaultRow? Existing(SyncState state, string type, string id)
    {
        var key = type + ":" + id;
        return state.Snapshot.Get(key) ?? state.Data.DeviceRows.GetValueOrDefault(key);
    }

    private static readonly Dictionary<string, string[]> RequiredParents = new()
    {
        ["ConnectionIdentity"] = ["connection", "identity"],
        ["ConnectionGroupMembership"] = ["connection", "group"],
        ["ConnectionCounter"] = ["connection"],
        ["PortForward"] = ["connection"],
        ["ConfigValue"] = ["field"]
    };

    private static bool MissingParent(SyncState state, string kind, VaultRow row)
    {
        if (!RequiredParents.TryGetValue(kind, out var fields)) return false;
        foreach (string field in fields)
            if (row.Get(field) is not { } id || Existing(state, References[field], id) == null) return true;
        return false;
    }

    private static VaultRow WithAvailableOwners(SyncState state, VaultRow row)
    {
        // Android reassigns optional references after a user was deleted.
        string? Available(string? id) => id is null or SyncState.Owner || state.Data.DeviceRows.ContainsKey("User:" + id)
            ? id : SyncState.Owner;
        var owner = Available(row.OwnerId);
        var editor = Available(row.LastUpdatedById);
        return owner == row.OwnerId && editor == row.LastUpdatedById
            ? row : row with { OwnerId = owner, LastUpdatedById = editor };
    }

    internal static SyncState Merge(SyncState input, Stream clear, CancellationToken cancellation)
    {
        Payload payload;
        try { payload = JsonSerializer.Deserialize<Payload>(clear, Wire.Options) ?? throw Wire.Invalid(); }
        catch (JsonException) { throw Wire.Invalid(); }
        if (payload.PayloadVersion != 1) throw Wire.Invalid();
        if (input.Conflicts.Count > 0) throw new InvalidOperationException("Resolve sync conflicts before importing.");
        var state = input.Copy();
        Dictionary<string, string> incoming = [];
        foreach (var table in Tables)
        {
            foreach (var row in table.Rows(payload))
            {
                cancellation.ThrowIfCancellationRequested();
                if (row is null || !incoming.TryAdd(row.Id, table.Kind)) throw Wire.Invalid();
                ValidateRow(table.Kind, row);
            }
        }
        var existing = state.Snapshot.Records.Keys.Concat(state.Data.DeviceRows.Keys)
            .Where(k => VaultSnapshot.Kind(k) is not ("DriveIdentityBinding" or "CollectionLink" or "DeletedItem"))
            .ToDictionary(VaultSnapshot.Id, VaultSnapshot.Kind);

        void Check(string? id, string type)
        {
            if (id is null || type == "User" && id == SyncState.Owner) return;
            if (incoming.GetValueOrDefault(id) != type && existing.GetValueOrDefault(id) != type)
                throw new InvalidDataException("The backup references a missing or incompatible record.");
        }

        var fieldNames = payload.ConfigFields.ToDictionary(r => r.Id, r => r.Get("name"));
        foreach (var table in Tables)
        {
            foreach (var row in table.Rows(payload))
            {
                cancellation.ThrowIfCancellationRequested();
                Check(row.OwnerId, "User");
                Check(row.LastUpdatedById, "User");
                foreach (var (key, kind) in References) Check(row.Get(key), kind);
                if (table.Kind == "DeletedItem")
                {
                    Remove(state, existing.GetValueOrDefault(row.Id), row);
                    continue;
                }
                if (existing.TryGetValue(row.Id, out var previous) && previous != table.Kind) throw Wire.Invalid();
                if (table.Kind is "ConfigField" or "ConfigValue")
                {
                    string fieldId = row.Get("field") ?? "";
                    var name = table.Kind == "ConfigField" ? row.Get("name")
                        : fieldNames.TryGetValue(fieldId, out var supplied) ? supplied : Existing(state, "ConfigField", fieldId)?.Get("name");
                    if (name is null || IsExcluded(name)) continue;
                    if (VaultSnapshot.IsSafePreference(name))
                    {
                        var field = VaultSnapshot.FieldId(name);
                        var normalized = table.Kind == "ConfigField" ? row with { Id = field }
                            : row with { Id = VaultSnapshot.ValueId(name), Values = new(row.Values) { ["field"] = field } };
                        Save(state, table.Kind, normalized, false);
                    }
                    else Save(state, table.Kind, row, true);
                }
                else Save(state, table.Kind, row, table.Kind is "User" or "ConnectionCounter");
            }
        }
        // Retire settings with a winning connection deletion. Personal backups
        // can also reference shared connections absent from the local snapshot.
        foreach (var removed in payload.DeletedItems)
            if (state.Data.DeviceRows.ContainsKey("DeletedItem:" + removed.Id) &&
                state.Snapshot.Get("Connection:" + removed.Id) == null)
            {
                var kind = existing.GetValueOrDefault(removed.Id);
                state.RemoveConnectionIcon(removed.Id, kind == SyncState.KubernetesKind);
                if (kind == "Connection") state.RemoveTerminalProfile(removed.Id);
            }
        // Reconciliation can remove a required parent after validation.
        // Retire its dependents as Android does, leaving optional routes alone.
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (string kind in RequiredParents.Keys)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var row in Rows(state, kind).Where(r => MissingParent(state, kind, r)).ToArray())
                Remove(state, kind, row with { Modified = Math.Max(row.Modified, now) });
        }
        state.Snapshot.Validate();
        if (state.Conflicts.Count != 0)
            throw new InvalidDataException("Restoring this backup would break a saved route or linked record.");
        return state;
    }

    private static readonly Dictionary<string, string> References = new()
    {
        ["connection"] = "Connection", ["via"] = "Connection", ["snippet"] = "Snippet",
        ["identity"] = "Identity", ["group"] = "ConnectionGroup", ["field"] = "ConfigField"
    };

    internal static void ValidateRow(string kind, VaultRow row)
    {
        Wire.RequireId(row.Id);
        if (row.Modified < 0) throw Wire.Invalid();
        if (kind == SyncState.KubernetesKind) KubernetesConfiguration.Read(row);
        var table = Tables.First(t => t.Kind == kind);
        foreach (var (key, value) in row.Values)
        {
            if (!table.Fields.Contains(key)) throw Wire.Invalid();
            if (References.ContainsKey(key) && value is not null) Wire.RequireId(value);
            bool valid = key switch
            {
                "localPort" or "remotePort" or "mode" or "port" or "backspaceMode" or "count" =>
                    int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
                "type" when kind == "Connection" => value is "0" or "1" or "2" or "3",
                "passUpdated" or "keyUpdated" =>
                    long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
                "autoStart" => value is "true" or "false",
                "disabled" or "openInBrowser" or "useAsProxy" => value is null or "true" or "false",
                _ => true
            };
            if (!valid) throw Wire.Invalid();
        }
    }

    private static bool IsExcluded(string name)
    {
        string normalized = name.ToLowerInvariant();
        return normalized == "terminal:font_size" ||
            new[] { "session:", "last:", "pinlock:", "cloudsync:", "version:" }
                .Any(prefix => normalized.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static void Save(SyncState state, string type, VaultRow row, bool deviceOnly)
    {
        string key = type + ":" + row.Id;
        var prior = deviceOnly ? state.Data.DeviceRows.GetValueOrDefault(key) : state.Snapshot.Get(key);
        string deletion = "DeletedItem:" + row.Id;
        if (prior?.Modified >= row.Modified || state.Data.DeviceRows.GetValueOrDefault(deletion)?.Modified >= row.Modified)
            return;
        if (!deviceOnly && prior is null && state.Snapshot.Records.ContainsKey(key)
            && !state.Data.DeviceRows.ContainsKey(deletion)) return; // A Drive tombstone has no wall-clock timestamp.
        state.Data.DeviceRows.Remove(deletion);
        if (deviceOnly) state.Data.DeviceRows[key] = row;
        else
        {
            state.Snapshot.Write(key, row with { OwnerId = SyncState.Owner, LastUpdatedById = SyncState.Owner }, state.Data.Device);
            state.Data.Dirty = true;
        }
    }

    private static void Remove(SyncState state, string? type, VaultRow row)
    {
        if (row.Id == SyncState.Owner) return;
        string key = type + ":" + row.Id;
        string tombstone = "DeletedItem:" + row.Id;
        var prior = state.Snapshot.Get(key) ?? state.Data.DeviceRows.GetValueOrDefault(key);
        if (prior?.Modified > row.Modified || state.Data.DeviceRows.GetValueOrDefault(tombstone)?.Modified >= row.Modified)
            return;
        state.Data.DeviceRows[tombstone] = new(row.Id, row.Modified, [], SyncState.Owner, SyncState.Owner);
        if (prior is not null && !state.Data.DeviceRows.Remove(key))
        {
            state.Snapshot.Write(key, null, state.Data.Device);
            state.Data.Dirty = true;
        }
    }
}
