using BoostSSH.Sync;

namespace BoostSSH;

/// <summary>Compare what the user edited with the current records inside Account.Edit.
/// A sync checkpoint can replace the entire SyncState without changing any of them.</summary>
internal sealed class EditGuard(SyncState original, SyncState current)
{
    internal void Vault()
    {
        if (original.VaultId != current.VaultId)
            throw new InvalidOperationException("The active address book changed. Reopen the editor in the correct address book.");
    }

    internal SyncedSnippet? Snippet(string? id)
    {
        if (id == null) return null;
        var before = original.Snippets.FirstOrDefault(s => s.Id == id);
        var now = current.Snippets.FirstOrDefault(s => s.Id == id);
        // Use counts are maintained independently of the snippet's commands.
        if (before == null || now == null || before.Name != now.Name || before.Content != now.Content)
            throw new InvalidOperationException("The selected snippet changed or was removed. Review the latest commands before saving.");
        return now;
    }

    internal void Identity(string? id)
    {
        if (id == null) return;
        var before = original.Identities.FirstOrDefault(i => i.Id == id);
        if (before == null || before != current.Identities.FirstOrDefault(i => i.Id == id))
            throw new InvalidOperationException("The selected identity changed or was removed. Review the latest identity before saving.");
    }

    internal void Connection(SyncedConnection draft, bool copy, bool testingDraft = false)
    {
        Vault();
        if (!copy)
        {
            var before = original.Connections.FirstOrDefault(c => c.Id == draft.Id);
            var now = current.Connections.FirstOrDefault(c => c.Id == draft.Id);
            if (before != null && now == null)
                throw new InvalidOperationException("This connection was removed while you were editing. Use Save as copy to keep your draft.");
            if (before != now || draft.IdentityId == null && !original.SameIdentityLinks(current, draft.Id))
                throw new InvalidOperationException("This connection changed while you were editing. Reopen it to see the latest version, or use Save as copy to keep your draft.");
        }

        Identity(draft.IdentityId);
        if (!testingDraft)
        {
            string? startup = draft.SnippetId;
            if (startup == null && draft.IdentityId != null)
                startup = original.Identities.First(i => i.Id == draft.IdentityId).SnippetId;
            Snippet(startup);
        }
        if (draft.ViaId == null) return;
        var route = App.Route(draft, original.Connections);
        var connections = current.Connections;
        foreach (var hop in route)
        {
            if (!connections.Contains(hop))
                throw new InvalidOperationException("A jump host in this SSH route changed or was removed. Review the route before saving.");
            Identity(hop.IdentityId);
        }
    }

    internal void Launch(SyncedConnection target, bool testingDraft)
    {
        if (!original.Connections.Contains(target))
            throw new InvalidOperationException("The saved details changed. Review the connection again.");
        if (original == current) return;
        try { Connection(target, copy: false, testingDraft: testingDraft); }
        catch (InvalidOperationException e)
        {
            // Editor guidance such as "Save as copy" is not actionable here.
            throw new InvalidOperationException("The saved details changed. Review the connection again before launching.", e);
        }
        if (testingDraft || target.Protocol != "ssh") return;
        bool Used(SyncedForward rule) => rule.ConnectionId == target.Id && rule.Mode == 0;
        if (!original.Forwards.Where(Used).ToHashSet().SetEquals(current.Forwards.Where(Used)))
            throw new InvalidOperationException("The local forwards changed. Review the connection again.");
    }

    internal string? Group(string name, SyncedGroup? previous)
    {
        if (name.Length == 0) return null;
        bool Matches(SyncedGroup group) => string.Equals(group.Name.Trim(), name, StringComparison.OrdinalIgnoreCase);
        // Distinct groups synced from different devices can have the same label.
        // When the user kept the field, keep the selected ID as well.
        var latest = current.Groups;
        if (previous != null && Matches(previous) && latest.Contains(previous)) return previous.Id;
        var before = original.Groups.Where(Matches).ToArray();
        var now = latest.Where(Matches).ToArray();
        if (before.Length > 1 || now.Length > 1)
            throw new InvalidOperationException("More than one group has this name. Enter a different group name before saving.");
        if (before.Length == 1 && !now.Contains(before[0]))
            throw new InvalidOperationException("The selected group changed or was removed. Review the group name before saving.");
        // A matching group may have arrived while the editor was open.
        if (now.Length == 1) return now[0].Id;
        var group = new SyncedGroup(Guid.NewGuid().ToString(), name);
        current.Upsert(group);
        return group.Id;
    }

    internal void Icon(string id, ConnectionIcon icon, bool cluster = false)
    {
        Vault();
        var key = SyncState.ConnectionIconKey(id, cluster);
        if (current.GetPreference(key) != original.GetPreference(key) && ConnectionIcon.Read(current, id, cluster) != icon)
            throw new InvalidOperationException("The connection icon changed while you were editing. Review the latest icon before saving.");
        icon.Save(current, id, cluster);
    }
}
