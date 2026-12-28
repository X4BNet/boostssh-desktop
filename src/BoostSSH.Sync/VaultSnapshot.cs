using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Sync;

internal sealed record VaultRow(string Id, long Modified, Dictionary<string, string?> Values,
    string? OwnerId = null, string? LastUpdatedById = null)
{
    internal string? Get(string key) => Values.GetValueOrDefault(key);

    // Gson omits null-valued map entries. Treat absent keys and nulls identically.
    internal bool SameValues(VaultRow other) =>
        Values.All(p => p.Value == other.Get(p.Key)) && other.Values.All(p => p.Value == Get(p.Key));
}

internal sealed record Revision(string Device, long Counter, Dictionary<string, long> Context,
    bool Deleted, VaultRow? Record = null)
{
    internal string Dot => FormattableString.Invariant($"{Device}:{Counter}");

    internal bool Equivalent(Revision other) =>
        (Record is null ? other.Record is null : other.Record is not null && Record.SameValues(other.Record));

    internal bool SameRevision(Revision other) =>
        Equivalent(other) && Context.Count == other.Context.Count
        && Context.All(p => other.Context.TryGetValue(p.Key, out var v) && v == p.Value)
        && Record?.Modified == other.Record?.Modified && Record?.OwnerId == other.Record?.OwnerId
        && Record?.LastUpdatedById == other.Record?.LastUpdatedById;
}

// Android's version 2 cumulative multi-value register. A deletion wins the visible projection,
// but a concurrent edit remains present until a human reviews both versions.
internal sealed class VaultSnapshot
{
    public required int PayloadVersion { get; init; }
    public required string VaultId { get; init; }
    public required Dictionary<string, long> Clock { get; init; }
    public required Dictionary<string, List<Revision>> Records { get; set; }
    public Dictionary<string, string> CollectionKeys { get; init; } = [];
    public Dictionary<string, string> PrivateBindings { get; init; } = [];

    internal static VaultSnapshot Empty(string id) =>
        new() { PayloadVersion = 2, VaultId = id, Clock = [], Records = [] };

    internal static string Id(string key) => key[(key.IndexOf(':') + 1)..];

    internal static string Kind(string key)
    {
        var index = key.IndexOf(':');
        if (index < 1) throw Wire.Invalid();
        return key[..index];
    }

    internal static Revision Visible(List<Revision> versions) =>
        versions.MaxBy(v => (v.Deleted ? "1" : "0") + v.Dot, StringComparer.Ordinal)!;

    internal VaultRow? Get(string key) =>
        Records.TryGetValue(key, out var versions) ? Visible(versions).Record : null;

    internal IEnumerable<VaultRow> Rows(string type) =>
        Records.Where(p => Kind(p.Key) == type).Select(p => Visible(p.Value).Record).OfType<VaultRow>();

    internal void Validate()
    {
        Wire.RequireId(VaultId);
        if (PayloadVersion != 2 || Records.Count > 100_000) throw Wire.Invalid();
        ValidateClock(Clock);
        HashSet<Guid> ids = [];
        foreach (var (key, versions) in Records)
        {
            var kind = Kind(key);
            if (kind is not ("ConfigField" or "ConfigValue" or "Snippet" or "ConnectionGroup"
                or "Identity" or "Connection" or "ConnectionIdentity" or "ConnectionGroupMembership"
                or "PortForward" or "Host" or "CollectionLink" or "DriveIdentityBinding" or SyncState.KubernetesKind))
                throw Wire.Invalid();
            Wire.RequireId(Id(key));
            if (versions is null || versions.Count is 0 or > 100) throw Wire.Invalid();
            HashSet<string> dots = [];
            foreach (var v in versions)
            {
                if (v is null || v.Counter < 1 || v.Counter > Clock.GetValueOrDefault(v.Device)
                    || v.Context.GetValueOrDefault(v.Device) >= v.Counter || v.Deleted != (v.Record is null))
                    throw Wire.Invalid();
                if (!dots.Add(v.Dot)) throw Wire.Invalid();
                ValidateClock(v.Context);
                if (v.Record is { } row)
                {
                    if (row.Id != Id(key) || row.Modified < 0) throw Wire.Invalid();
                    if (kind is not ("DriveIdentityBinding" or "CollectionLink")) BackupRows.ValidateRow(kind, row);
                    if (kind == "ConfigField" && !IsSafePreference(row.Get("name"))) throw Wire.Invalid();
                }
            }
            if (kind is not ("CollectionLink" or "DriveIdentityBinding") && !Visible(versions).Deleted
                && !ids.Add(Guid.Parse(Id(key)))) throw Wire.Invalid();
        }
    }

    private void ValidateClock(Dictionary<string, long> clock)
    {
        if (clock.Count > 4096) throw Wire.Invalid();
        foreach (var (device, counter) in clock)
        {
            Wire.RequireId(device);
            if (counter < 0 || counter > Clock.GetValueOrDefault(device)) throw Wire.Invalid();
        }
    }

    internal static bool IsSafePreference(string? name) =>
        name is not null && !name.Equals("terminal:font_size", StringComparison.OrdinalIgnoreCase)
        && (name.StartsWith("terminal:", StringComparison.Ordinal) || name.StartsWith("mosh:", StringComparison.Ordinal)
            || name == "theme:dark");

    internal void Write(string key, VaultRow? row, string device)
    {
        long counter = checked(Clock.GetValueOrDefault(device) + 1);
        Records[key] = [new Revision(device, counter, new(Clock), row is null, row)];
        Clock[device] = counter;
    }

    internal void Merge(VaultSnapshot incoming)
    {
        incoming.Validate();
        if (incoming.VaultId != VaultId) throw Wire.Invalid();
        // Legacy preference aliases can exist only on the older peer of a deleted value.
        var ids = new PreferenceAliases(this, incoming);
        Records = ids.Normalize(Records);
        foreach (var (key, versions) in ids.Normalize(incoming.Records))
            Records[key] = MergeVersions(Records.GetValueOrDefault(key, []), versions);
        foreach (var (device, counter) in incoming.Clock)
            Clock[device] = Math.Max(Clock.GetValueOrDefault(device), counter);
        MergeMetadata(CollectionKeys, incoming.CollectionKeys);
        MergeMetadata(PrivateBindings, incoming.PrivateBindings);
        Validate();
    }

    private static void MergeMetadata(Dictionary<string, string> destination, Dictionary<string, string> source)
    {
        foreach (var (key, value) in source)
            if (!destination.TryAdd(key, value) && destination[key] != value) throw Wire.Invalid();
    }

    private static List<Revision> MergeVersions(List<Revision> existing, List<Revision> incoming)
    {
        Dictionary<string, Revision> combined = [];
        foreach (var v in existing.Concat(incoming))
            if (!combined.TryAdd(v.Dot, v) && !combined[v.Dot].SameRevision(v))
                throw new InvalidDataException("Conflicting content for a single Drive revision.");
        return combined.Values
            .Where(v => !combined.Values.Any(other => other.Context.GetValueOrDefault(v.Device) >= v.Counter))
            .OrderBy(v => v.Dot, StringComparer.Ordinal).ToList();
    }

    // UUID.nameUUIDFromBytes as used by VaultRecordType.primaryId and preferenceId.
    // MD5 here is the UUIDv3 format requirement, never authentication or key derivation.
    internal static string JavaId(string name)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(name));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString();
    }

    internal static string PrimaryId(string connection) => JavaId("BoostSSH primary identity:" + connection);
    internal static string FieldId(string name) => JavaId("BoostSSH Drive preference v1\nfield\n" + name);
    internal static string ValueId(string name) => JavaId("BoostSSH Drive preference v1\nvalue\n" + name);

    private sealed class PreferenceAliases
    {
        private readonly Dictionary<string, string> fields = [], values = [];

        internal PreferenceAliases(params VaultSnapshot[] snapshots)
        {
            var all = snapshots.SelectMany(s => s.Records);
            foreach (var field in AllVersions(all, "ConfigField"))
            {
                string name = field.Get("name")!;
                Alias(fields, field.Id, name);
                Alias(fields, FieldId(name), name);
                Alias(values, ValueId(name), name);
            }
            foreach (var value in AllVersions(all, "ConfigValue"))
                if (value.Get("field") is { } field && fields.TryGetValue(field, out var name))
                    Alias(values, value.Id, name);
        }

        private static IEnumerable<VaultRow> AllVersions(IEnumerable<KeyValuePair<string, List<Revision>>> rows, string type) =>
            rows.Where(p => Kind(p.Key) == type).SelectMany(p => p.Value).Select(v => v.Record).OfType<VaultRow>();

        private static void Alias(Dictionary<string, string> aliases, string id, string name)
        {
            if (!aliases.TryAdd(id, name) && aliases[id] != name) throw Wire.Invalid();
        }

        internal Dictionary<string, List<Revision>> Normalize(Dictionary<string, List<Revision>> source)
        {
            if (fields.Count == 0) return source;
            Dictionary<string, List<Revision>> result = [];
            foreach (var (key, versions) in source)
            {
                var target = Kind(key) switch
                {
                    "ConfigField" when fields.TryGetValue(Id(key), out var name) => "ConfigField:" + FieldId(name),
                    "ConfigValue" when values.TryGetValue(Id(key), out var name) => "ConfigValue:" + ValueId(name),
                    _ => key
                };
                var mapped = Kind(key) is "ConfigField" or "ConfigValue"
                    ? versions.Select(v => Map(target, v)).ToList() : versions;
                result[target] = result.TryGetValue(target, out var existing) ? MergeVersions(existing, mapped) : mapped;
            }
            return result;
        }

        private Revision Map(string key, Revision revision)
        {
            if (revision.Record is not { } row) return revision;
            var mapped = row with { Id = Id(key) };
            if (row.Get("field") is { } field && fields.TryGetValue(field, out var name))
                mapped = mapped with { Values = new(row.Values) { ["field"] = FieldId(name) } };
            return revision with { Record = mapped };
        }
    }
}
