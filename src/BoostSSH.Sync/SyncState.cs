using System.Globalization;
using System.Security.Cryptography;

namespace BoostSSH.Sync;

public sealed record SyncedConnection(string Id, string Name, string Host, int Port = 22, string Username = "",
    string Protocol = "ssh", string? IdentityId = null, string? SnippetId = null, string? ViaId = null,
    string? GroupId = null, string? MoshCommand = null, int BackspaceMode = 0);

public sealed record SyncedIdentity(string Id, string Name, string Username, string Password = "",
    string PrivateKey = "", string Passphrase = "", string? SnippetId = null)
{
    public override string ToString() => Name;
}

public sealed record SyncedSnippet(string Id, string Name, string Content, int Count = 0)
{
    public override string ToString() => Name;
}

public sealed record SyncedGroup(string Id, string Name);
public sealed record SyncedHost(string Id, string Hostname, string Type, string Fingerprint, string Key);
public sealed record SyncedForward(string Id, string Name, string ConnectionId, string Host, int LocalPort,
    int RemotePort, int Mode = 0, bool OpenInBrowser = false, bool UseAsProxy = false, bool AutoStart = false);

internal sealed record Received(long Sequence, string SnapshotId);

// Stored only inside the platform's protected local envelope, never inside the Drive payload.
internal sealed class LocalVault
{
    public required int Version { get; init; }
    public required string Device { get; init; }
    public required VaultSnapshot Snapshot { get; init; }
    public byte[]? Root { get; set; }
    public string? HeaderDigest { get; set; }
    public long Epoch { get; set; }
    public bool Dirty { get; set; }
    public Envelope? PendingUpload { get; set; }
    public Dictionary<string, VaultRow> DeviceRows { get; init; } = [];
    public Dictionary<string, TeamJournal> Teams { get; init; } = [];
    public Dictionary<string, Received> Received { get; init; } = [];
}

/// <summary>
/// A single personal vault. Work on independent copies, then reconcile and publish under the account's commit lock.
/// </summary>
public sealed partial class SyncState
{
    internal const string Owner = "00000000-0000-4000-8000-000000000001";
    internal LocalVault Data { get; }
    internal VaultSnapshot Snapshot => Data.Snapshot;
    public string VaultId => Snapshot.VaultId;
    public bool IsLinked => Data.Root is not null || LinkedView;
    internal bool LinkedView { get; set; }
    // A team pass may have read our own newer Drive upload after its starting
    // snapshot. Keep that causal boundary on in-memory checkpoint copies only.
    internal long VerifiedDeviceCounter { get; set; }
    internal Action<object>? Capture { get; set; }
    public bool HasPendingChanges => Data.Dirty;

    internal SyncState(LocalVault data) => Data = data;

    public static SyncState CreateLocal() => new(new LocalVault
    {
        Version = 1, Device = Guid.NewGuid().ToString(),
        Snapshot = VaultSnapshot.Empty(Guid.NewGuid().ToString())
    });

    /// <summary>Contains secrets in plaintext. Protect this byte array immediately and clear after use.</summary>
    public byte[] Export() => Wire.Encode(Data);

    public static SyncState Import(byte[] bytes)
    {
        var data = Wire.Decode<LocalVault>(bytes);
        if (data.Version != 1 || data.Root is not null && (data.Root.Length != 32 || data.Epoch < 1 || data.HeaderDigest is null))
            throw Wire.Invalid();
        Wire.RequireId(data.Device);
        data.Snapshot.Validate();
        return new(data);
    }

    internal SyncState Copy()
    {
        var bytes = Export();
        try
        {
            var copy = Import(bytes);
            copy.VerifiedDeviceCounter = VerifiedDeviceCounter;
            return copy;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Import an unlinked desktop's edits without replacing recovered Android rows.</summary>
    public void MergeLocal(SyncState local)
    {
        if (!IsLinked || local.IsLinked) throw new InvalidOperationException("Only unlinked local data may be imported.");
        foreach (var (key, row) in local.Data.DeviceRows)
            if (VaultSnapshot.Kind(key) != "DeletedItem" || !Snapshot.Records.Keys.Any(k =>
                VaultSnapshot.Id(k) == row.Id && Snapshot.Get(k) is not null)) Data.DeviceRows.TryAdd(key, row);
        if (local.Snapshot.Records.Count == 0) return;
        Snapshot.Merge(new VaultSnapshot
        {
            VaultId = VaultId, PayloadVersion = 2,
            Clock = local.Snapshot.Clock, Records = local.Snapshot.Records
        });
        Data.Dirty = true;
    }

    public IReadOnlyList<SyncedConnection> Connections
    {
        get
        {
            var identities = Identities.ToDictionary(i => i.Id);
            var links = Snapshot.Rows("ConnectionIdentity").ToLookup(l => l.Get("connection"));
            return Snapshot.Rows("Connection").Select(row =>
            {
                string primary = VaultSnapshot.PrimaryId(row.Id);
                var link = links[row.Id].OrderBy(l => l.Id != primary).ThenBy(l => JavaOrder(l.Id))
                    .FirstOrDefault(l => identities.ContainsKey(l.Get("identity") ?? ""));
                var identity = identities.GetValueOrDefault(link?.Get("identity") ?? "");
                // Keep a missing nickname distinct from a nickname equal to the host.
                // The UI supplies the display fallback without writing it into the vault.
                return new SyncedConnection(row.Id, row.Get("nickname") ?? "",
                    row.Get("address") ?? "", Number(row, "port", 22), identity?.Username ?? "",
                    Protocol(row), identity?.Id, row.Get("snippet"), row.Get("via"), row.Get("group"),
                    row.Get("moshCommand"), Number(row, "backspaceMode"));
            }).ToList();
        }
    }

    // java.util.UUID.compareTo orders two signed longs. Guid.CompareTo uses unsigned fields.
    private static (long, long) JavaOrder(string id)
    {
        Span<byte> bytes = stackalloc byte[16];
        Guid.Parse(id).TryWriteBytes(bytes, bigEndian: true, out _);
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes),
            System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes[8..]));
    }

    private static string Protocol(VaultRow row) => row.Get("type") switch
    {
        null or "0" => "ssh", "1" => "mosh", "2" => "local", "3" => "telnet", _ => throw Wire.Invalid()
    };

    private static int Number(VaultRow row, string field, int fallback = 0) =>
        row.Get(field) is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;

    public IReadOnlyList<SyncedIdentity> Identities => Snapshot.Rows("Identity").Select(r =>
        new SyncedIdentity(r.Id, r.Get("nickname") ?? r.Get("username") ?? "", r.Get("username") ?? "",
            r.Get("password") ?? "", r.Get("privatekey") ?? "", r.Get("privatekeyPassword") ?? "",
            r.Get("snippet"))).ToList();

    public IReadOnlyList<SyncedSnippet> Snippets => Snapshot.Rows("Snippet").Select(r =>
        new SyncedSnippet(r.Id, r.Get("name") ?? "", r.Get("content") ?? "", Number(r, "count"))).ToList();

    public IReadOnlyList<SyncedGroup> Groups => Snapshot.Rows("ConnectionGroup").Select(r =>
        new SyncedGroup(r.Id, r.Get("name") ?? "")).ToList();

    public IReadOnlyList<SyncedHost> Hosts => Snapshot.Rows("Host")
        .Where(r => !VersionsDiffer(Snapshot.Records["Host:" + r.Id])).Select(r =>
        new SyncedHost(r.Id, r.Get("hostname") ?? "", r.Get("type") ?? "", r.Get("fingerprint") ?? "",
            r.Get("key") ?? "")).ToList();

    public IReadOnlyList<SyncedForward> Forwards => Snapshot.Rows("PortForward")
        .Where(r => !VersionsDiffer(Snapshot.Records["PortForward:" + r.Id]) && !MissingLink("PortForward:" + r.Id, r))
        .Select(r =>
        new SyncedForward(r.Id, r.Get("name") ?? "", r.Get("connection") ?? "", r.Get("host") ?? "",
            Number(r, "localPort"), Number(r, "remotePort"), Number(r, "mode"),
            r.Get("openInBrowser") == "true", r.Get("useAsProxy") == "true", r.Get("autoStart") == "true")).ToList();

    public string? GetPreference(string name) =>
        Snapshot.Get("ConfigValue:" + VaultSnapshot.ValueId(name))?.Get("value");

    // Android's ConnectionIcon.key uses the personal vault, including for a cluster.
    public static string ConnectionIconKey(string id, bool cluster = false) =>
        "terminal:connection_icon:" + (cluster ? "kube:" : "") + Guid.Parse(id).ToString();

    private static string[] PreferenceRecords(string name) =>
        ["ConfigValue:" + VaultSnapshot.ValueId(name), "ConfigField:" + VaultSnapshot.FieldId(name)];

    internal void RemoveConnectionIcon(string id, bool cluster = false)
    {
        foreach (var key in PreferenceRecords(ConnectionIconKey(id, cluster))) Tombstone(key);
    }

    internal void RemoveTerminalProfile(string id)
    {
        foreach (var key in PreferenceRecords(ConnectionTerminalProfile.Key(id))) Tombstone(key);
    }

    public void SetPreference(string name, string value)
    {
        Capture?.Invoke(new PreferenceChange(name, value));
        if (!VaultSnapshot.IsSafePreference(name)) throw new ArgumentException("This preference is device-local.");
        string field = VaultSnapshot.FieldId(name);
        Put("ConfigField", field, ("name", name));
        Put("ConfigValue", VaultSnapshot.ValueId(name), ("field", field), ("value", value));
    }

    public void Upsert(SyncedIdentity identity)
    {
        Capture?.Invoke(identity);
        CheckReference("Snippet", identity.SnippetId);
        var prior = Snapshot.Get("Identity:" + identity.Id);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        string updatedPassword = (prior?.Get("password") ?? "") == identity.Password
            ? prior?.Get("passUpdated") ?? "0" : now;
        string updatedKey = (prior?.Get("privatekey") ?? "") == identity.PrivateKey
            && (prior?.Get("privatekeyPassword") ?? "") == identity.Passphrase
            ? prior?.Get("keyUpdated") ?? "0" : now;
        Put("Identity", identity.Id, ("nickname", identity.Name), ("username", identity.Username),
            ("password", identity.Password), ("privatekey", identity.PrivateKey),
            ("privatekeyPassword", identity.Passphrase), ("snippet", identity.SnippetId),
            ("passUpdated", updatedPassword), ("keyUpdated", updatedKey));
    }

    public void Upsert(SyncedSnippet snippet)
    {
        Capture?.Invoke(snippet);
        Put("Snippet", snippet.Id, ("name", snippet.Name), ("content", snippet.Content), ("count", snippet.Count));
    }

    public void Upsert(SyncedGroup group)
    {
        Capture?.Invoke(group);
        Put("ConnectionGroup", group.Id, ("name", group.Name));
    }

    public void Upsert(SyncedHost host)
    {
        Capture?.Invoke(host);
        Put("Host", host.Id, ("hostname", host.Hostname), ("type", host.Type),
            ("fingerprint", host.Fingerprint), ("key", host.Key));
    }

    public void Upsert(SyncedForward forward)
    {
        Capture?.Invoke(forward);
        CheckReference("Connection", forward.ConnectionId);
        if (Protocol(Snapshot.Get("Connection:" + forward.ConnectionId)!) != "ssh"
            || forward.Mode is < 0 or > 2) throw Wire.Invalid();
        Put("PortForward", forward.Id, ("name", forward.Name), ("connection", forward.ConnectionId),
            ("host", forward.Host), ("mode", forward.Mode), ("localPort", forward.LocalPort),
            ("remotePort", forward.RemotePort), ("openInBrowser", forward.OpenInBrowser ? "true" : "false"),
            ("useAsProxy", forward.UseAsProxy ? "true" : "false"),
            ("autoStart", forward.AutoStart ? "true" : "false"));
    }

    // A profile shows only the primary identity, but clearing its identity removes
    // all bindings, including secondary identities added from another device.
    public bool SameIdentityLinks(SyncState other, string connection)
    {
        IEnumerable<(string, string?)> Links(SyncState state) => state.Snapshot.Rows("ConnectionIdentity")
            .Where(row => row.Get("connection") == connection)
            .Select(row => (row.Id, row.Get("identity")));
        return Links(this).ToHashSet().SetEquals(Links(other));
    }

    public void Upsert(SyncedConnection connection)
    {
        Capture?.Invoke(connection);
        var type = connection.Protocol switch
        {
            "ssh" => 0, "mosh" => 1, "local" => 2, "telnet" => 3,
            _ => throw new ArgumentException("Unknown connection protocol.")
        };
        if (type != 2 && connection.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(connection));
        Wire.RequireId(connection.Id);
        CheckReference("Identity", connection.IdentityId);
        CheckReference("Snippet", connection.SnippetId);
        CheckReference("ConnectionGroup", connection.GroupId);
        if (BlockedConnections.Contains(connection.Id)) throw PendingReview();
        if (!ValidRoute(connection.Id, connection.Protocol, connection.ViaId, checkDependents: true))
            throw new ArgumentException("Invalid SSH jump route.");
        if (type != 0 && (UsedAsSshRoute(connection.Id)
            || Snapshot.Rows("PortForward").Any(r => r.Get("connection") == connection.Id)))
            throw new InvalidOperationException("Remove dependent jump routes and forwards first.");

        Put("Connection", connection.Id, ("nickname", connection.Name), ("address", connection.Host),
            ("port", connection.Port), ("type", type), ("snippet", connection.SnippetId),
            ("group", connection.GroupId), ("via", connection.ViaId), ("moshCommand", connection.MoshCommand),
            ("backspaceMode", connection.BackspaceMode));

        // The username belongs to the identity. Never change the login of other linked connections.
        string? id = connection.IdentityId;
        if (id is null && connection.Username.Length != 0)
        {
            id = Guid.NewGuid().ToString();
            var capture = Capture;
            Capture = null;
            try { Upsert(new SyncedIdentity(id, connection.Username, connection.Username)); }
            finally { Capture = capture; }
        }
        var links = Snapshot.Rows("ConnectionIdentity").Where(l => l.Get("connection") == connection.Id).ToList();
        if (id is null)
        {
            foreach (var link in links) Tombstone("ConnectionIdentity:" + link.Id);
        }
        else
        {
            var primary = VaultSnapshot.PrimaryId(connection.Id);
            var old = links.OrderBy(l => l.Id != primary).ThenBy(l => JavaOrder(l.Id)).FirstOrDefault();
            if (old?.Get("identity") != id)
                Put("ConnectionIdentity", primary, ("connection", connection.Id), ("identity", id));
        }
    }

    private void CheckReference(string kind, string? id)
    {
        if (id is null) return;
        if (Snapshot.Get(kind + ":" + id) is null) throw new ArgumentException("Referenced record is missing.");
    }

    private void Put(string kind, string id, params (string Field, object? Value)[] changes)
    {
        Wire.RequireId(id);
        string key = kind + ":" + id;
        var prior = Snapshot.Get(key);
        if (prior is null && Snapshot.Records.Keys.Any(k => VaultSnapshot.Id(k) == id && k != key
            && VaultSnapshot.Kind(k) is not ("CollectionLink" or "DriveIdentityBinding")))
            throw new InvalidDataException("That record ID is already in use.");
        Dictionary<string, string?> values = prior is null ? [] : new(prior.Values);
        foreach (var (field, value) in changes)
        {
            var text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrEmpty(text) && kind != "ConfigValue" && (kind != KubernetesKind || value == null)) values.Remove(field);
            else values[field] = text;
        }
        var row = new VaultRow(id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), values, Owner, Owner);
        if (prior is not null && prior.SameValues(row)) return;
        CheckEditable(key);
        Snapshot.Write(key, row, Data.Device);
        Data.DeviceRows.Remove("DeletedItem:" + id);
        Data.Dirty = true;
    }

    public void DeleteForward(string id)
    {
        Capture?.Invoke(new RecordRemoval("forward", id));
        Tombstone("PortForward:" + id);
    }

    private List<string> ConnectionDeletionKeys(string id)
    {
        List<string> keys = ["Connection:" + id, .. PreferenceRecords(ConnectionIconKey(id)),
            .. PreferenceRecords(ConnectionTerminalProfile.Key(id))];
        foreach (string child in new[] { "ConnectionIdentity", "ConnectionGroupMembership", "PortForward" })
            keys.AddRange(Snapshot.Rows(child).Where(r => r.Get("connection") == id).Select(r => child + ":" + r.Id));
        return keys;
    }

    // Deletion also removes Android-only memberships, secondary logins, and
    // non-local forwards that aren't all visible in the desktop editor.
    public bool SameConnectionForDeletion(SyncState other, string id)
    {
        if (VaultId != other.VaultId) return false;
        var keys = ConnectionDeletionKeys(id);
        if (!keys.ToHashSet().SetEquals(other.ConnectionDeletionKeys(id))) return false;
        return keys.All(key =>
        {
            var original = Snapshot.Get(key);
            var current = other.Snapshot.Get(key);
            return original == null ? current == null : current != null && original.SameValues(current);
        });
    }

    private bool UsedAsSshRoute(string id) =>
        Snapshot.Rows("Connection").Any(r => r.Get("via") == id) ||
        Snapshot.Rows(KubernetesKind).Any(r => r.Get("sshConnectionId") == id);

    public void DeleteConnection(string id)
    {
        Capture?.Invoke(new RecordRemoval("connection", id));
        if (UsedAsSshRoute(id))
            throw new InvalidOperationException("Remove dependent jump routes first.");
        var keys = ConnectionDeletionKeys(id);
        foreach (var key in keys) CheckEditable(key);
        foreach (var key in keys) Tombstone(key);
        foreach (var (key, row) in Data.DeviceRows.ToArray())
            if (VaultSnapshot.Kind(key) == "ConnectionCounter" && row.Get("connection") == id) Data.DeviceRows.Remove(key);
    }

    private void Tombstone(string key)
    {
        if (Snapshot.Get(key) is null) return;
        CheckEditable(key);
        Snapshot.Write(key, null, Data.Device);
        string id = VaultSnapshot.Id(key);
        Data.DeviceRows["DeletedItem:" + id] = new(id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), [], Owner, Owner);
        Data.Dirty = true;
    }

    private void CheckEditable(string key)
    {
        if (Snapshot.Records.TryGetValue(key, out var versions) && VersionsDiffer(versions))
            throw PendingReview();
    }

    private static InvalidOperationException PendingReview() =>
        new("Select Sync to review conflicting versions before editing this record.");

    private static bool VersionsDiffer(List<Revision> versions) => versions.Any(v => !v.Equivalent(versions[0]));

    private const int MaxJumps = 8;

    private bool ValidRoute(string origin, string protocol, string? via, bool checkDependents = false)
    {
        if (via is null) return true;
        var firstHop = via;
        if (protocol is not ("ssh" or "mosh")) return false;
        HashSet<string> seen = [origin];
        while (via is not null)
        {
            var hop = Snapshot.Get("Connection:" + via);
            if (!seen.Add(via) || seen.Count - 1 > MaxJumps || hop is null || Protocol(hop) != "ssh") return false;
            via = hop.Get("via");
        }
        // Extending an existing jump host also extends every route through it.
        // Check those routes before writing, without mutating the snapshot.
        if (!checkDependents || Snapshot.Get("Connection:" + origin) is not { } prior ||
            firstHop == prior.Get("via")) return true;
        var dependents = Snapshot.Rows("Connection").ToLookup(row => row.Get("via"));
        bool Fits(string id, int hops) =>
            hops <= MaxJumps && dependents[id].All(row => Fits(row.Id, hops + 1));
        return Fits(origin, seen.Count - 1);
    }

    private bool MissingLink(string key, VaultRow row)
    {
        bool Missing(string field, string kind) => row.Get(field) is { } id && Snapshot.Get(kind + ":" + id) is null;
        return VaultSnapshot.Kind(key) switch
        {
            "Connection" => Missing("snippet", "Snippet") || Missing("group", "ConnectionGroup")
                || !ValidRoute(row.Id, Protocol(row), row.Get("via")),
            "Identity" => Missing("snippet", "Snippet"),
            "ConnectionIdentity" => Missing("connection", "Connection") || Missing("identity", "Identity"),
            "ConnectionGroupMembership" => Missing("connection", "Connection") || Missing("group", "ConnectionGroup"),
            "PortForward" => Snapshot.Get("Connection:" + row.Get("connection")) is not { } c || Protocol(c) != "ssh",
            "ConfigValue" => Missing("field", "ConfigField"),
            _ => false
        };
    }

    public IReadOnlyList<string> Conflicts => Snapshot.Records
        .Where(p => VersionsDiffer(p.Value) || Snapshot.Get(p.Key) is { } row && MissingLink(p.Key, row))
        .Select(p => p.Key).Order(StringComparer.Ordinal).ToList();

    public IReadOnlySet<string> BlockedConnections
    {
        get
        {
            HashSet<string> blocked = [];
            var conflicts = Conflicts.ToHashSet();
            foreach (string key in conflicts)
            {
                switch (VaultSnapshot.Kind(key))
                {
                    case "DriveIdentityBinding":
                        blocked.Add(VaultSnapshot.Id(key));
                        break;
                    case "ConnectionIdentity":
                        foreach (var v in Snapshot.Records[key])
                            if (v.Record?.Get("connection") is { } id) blocked.Add(id);
                        break;
                    case "Connection":
                        // A cosmetic name conflict does not change the route.
                        var rows = Snapshot.Records[key].Select(v => v.Record).OfType<VaultRow>().ToList();
                        if (rows.Any(r => r.Get("via") is not null || MissingLink(key, r))
                            || rows.Select(r => (r.Get("type"), r.Get("address"), r.Get("port"),
                                r.Get("moshCommand"), r.Get("snippet"))).Distinct().Count() > 1)
                            blocked.Add(VaultSnapshot.Id(key));
                        break;
                }
            }
            // Never fall back to a direct connection or a different login after an upstream conflict.
            foreach (var c in Connections)
            {
                if (conflicts.Contains("Snippet:" + c.SnippetId) || conflicts.Contains("Identity:" + c.IdentityId)
                    || conflicts.Contains("Snippet:" + Snapshot.Get("Identity:" + c.IdentityId)?.Get("snippet")))
                    blocked.Add(c.Id);
            }
            for (var i = 0; i < MaxJumps; i++)
            {
                int before = blocked.Count;
                foreach (var c in Snapshot.Rows("Connection"))
                    if (c.Get("via") is { } via && blocked.Contains(via)) blocked.Add(c.Id);
                if (before == blocked.Count) break;
            }
            return blocked;
        }
    }
}
