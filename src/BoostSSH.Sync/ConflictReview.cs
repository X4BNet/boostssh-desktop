namespace BoostSSH.Sync;

public sealed record ConflictChoice(string Dot, string Label, bool Deleted);
public sealed record SyncConflict(string Key, IReadOnlyList<ConflictChoice> Choices);

public sealed partial class SyncState
{
    public IReadOnlyList<SyncConflict> ReviewConflicts() => Conflicts.Select(key => new SyncConflict(key,
        Snapshot.Records[key].Select(v => new ConflictChoice(v.Dot, ChoiceLabel(key, v), v.Deleted)).ToList())).ToList();

    private string ChoiceLabel(string key, Revision version)
    {
        string origin = version.Device[..8] + " · revision " + version.Counter;
        if (version.Record is not { } row) return "Deleted · " + origin;
        string? label = VaultSnapshot.Kind(key) switch
        {
            "Connection" => (row.Get("nickname") ?? "Connection") + " · " + Protocol(row) + " " + row.Get("address")
                + ":" + (row.Get("port") ?? "22") + (row.Get("via") is { } via
                    ? ValidRoute(row.Id, Protocol(row), via) ? " via " + Snapshot.Get("Connection:" + via)?.Get("address")
                        : " · remove invalid jump" : ""),
            "Identity" => row.Get("nickname") ?? row.Get("username"),
            KubernetesKind => row.Get("name") + " · " + row.Get("server") + " · " + row.Get("namespace"),
            "ConnectionIdentity" or "DriveIdentityBinding" =>
                Snapshot.Get("Identity:" + row.Get("identity"))?.Get("nickname") ?? "Saved login",
            "Host" => row.Get("hostname"),
            "Snippet" or "ConnectionGroup" or "ConfigField" or "PortForward" => row.Get("name"),
            _ => null
        };
        return (label ?? VaultSnapshot.Kind(key)) + " · " + origin;
    }

    /// <summary>Only resolve the exact alternatives displayed to the user.</summary>
    public void Resolve(SyncConflict reviewed, string dot)
    {
        Capture?.Invoke(new ConflictDecision(reviewed, dot));
        string key = reviewed.Key;
        if (!Snapshot.Records.TryGetValue(key, out var versions) ||
            !versions.Select(v => v.Dot).ToHashSet().SetEquals(reviewed.Choices.Select(c => c.Dot)) ||
            !Conflicts.Contains(key))
            throw new InvalidOperationException("This conflict has changed. Review the latest versions again.");
        var selected = dot == "delete" ? null : (versions.SingleOrDefault(v => v.Dot == dot)
            ?? throw new InvalidOperationException("This version is no longer available.")).Record;
        string type = VaultSnapshot.Kind(key);
        if (selected is not null)
        {
            if (type == "DriveIdentityBinding" && Snapshot.Get("Identity:" + selected.Get("identity")) is null)
                throw new InvalidOperationException("Restore the personal identity first or discard this login.");
            if (type is "Connection" or "Identity")
            {
                var fields = new Dictionary<string, string?>(selected.Values);
                if (Snapshot.Get("Snippet:" + selected.Get("snippet")) is null) fields.Remove("snippet");
                if (Snapshot.Get("ConnectionGroup:" + selected.Get("group")) is null) fields.Remove("group");
                if (type == "Connection" && !ValidRoute(selected.Id, Protocol(selected), selected.Get("via")))
                    fields.Remove("via");
                selected = selected with { Values = fields };
            }
            if (MissingLink(key, selected))
                throw new InvalidOperationException("Restore the required parent first or discard this version.");
            // Team records use the referenced team's or connection's ID.
            // Preferences derive both IDs from the setting name.
            if (type is not ("DriveIdentityBinding" or "CollectionLink" or "ConfigField" or "ConfigValue")
                // Encrypted Kubernetes credentials are authenticated to this UUID.
                && !(type == KubernetesKind && KubernetesConfiguration.Read(selected).Selected.Configuration.PassphraseProtection != null)
                && versions.Any(v => v.Deleted))
            {
                RestoreDeleted(key, selected);
                Data.Dirty = true;
                return;
            }
            if (type is "ConfigField" or "ConfigValue" or KubernetesKind) Data.DeviceRows.Remove("DeletedItem:" + selected.Id);
        }
        Snapshot.Write(key, selected, Data.Device);
        if (type == "CollectionLink" && selected is null) RetireDepartedCollections();
        Data.Dirty = true;
    }

    private void RestoreDeleted(string key, VaultRow selected)
    {
        string type = VaultSnapshot.Kind(key);
        var children = Snapshot.Records.Where(p => type == "Connection"
            && VaultSnapshot.Kind(p.Key) is "ConnectionIdentity" or "ConnectionGroupMembership" or "PortForward"
            && p.Value.Any(v => v.Record?.Get("connection") == selected.Id)).ToList();
        var primary = "ConnectionIdentity:" + VaultSnapshot.PrimaryId(selected.Id);
        var preferred = children.Select(p => p.Key).Where(k => VaultSnapshot.Kind(k) == "ConnectionIdentity")
            .OrderBy(k => k != primary).ThenBy(k => JavaOrder(VaultSnapshot.Id(k))).FirstOrDefault();
        var restored = selected with { Id = Guid.NewGuid().ToString() };
        Snapshot.Write(key, null, Data.Device);
        Snapshot.Write(type + ":" + restored.Id, restored, Data.Device);
        foreach (var (childKey, versions) in children)
        {
            var newId = childKey == preferred ? VaultSnapshot.PrimaryId(restored.Id) : Guid.NewGuid().ToString();
            List<Revision> moved = [];
            foreach (var original in versions)
            {
                if (original.Record is not { } row) continue;
                var fields = new Dictionary<string, string?>(row.Values);
                if (row.Get("connection") == selected.Id) fields["connection"] = restored.Id;
                // Carry every surviving child edit, including its original causal history.
                moved.Add(original with { Record = row with { Id = newId, Values = fields } });
            }
            Snapshot.Write(childKey, null, Data.Device);
            Snapshot.Records[VaultSnapshot.Kind(childKey) + ":" + newId] = moved;
        }
    }
}
