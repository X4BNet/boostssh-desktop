using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

internal sealed record ResourceType(string Group, string Version, string Resource, string Kind, bool Namespaced)
{
    public override string ToString() => Group.Length == 0 ? $"{Kind} · {Version}" : $"{Kind} · {Group}/{Version}";
    internal JsonObject Request(string ns) => new()
    {
        ["group"] = Group, ["version"] = Version, ["resource"] = Resource, ["namespace"] = Namespaced ? ns : ""
    };
    internal string Key => $"{Group}/{Version}/{Resource}";
}

internal static class WorkspaceResources
{
    internal static ResourceType[] Discover(JsonNode? response) => response?["resources"].Items()
        .Where(r => r["verbs"].Items().Any(verb => verb.ToString() == "list"))
        .Select(r => new ResourceType(r.Str("group"), r.Str("version"), r.Str("resource"), r.Str("kind"),
            r["namespaced"]?.GetValue<bool>() == true)).Distinct().ToArray() ?? [];

    internal static bool NeedsAttention(JsonNode item)
    {
        var status = item["status"] as JsonObject;
        if (item.Str("kind") == "Pod" && status.Str("phase") == "Succeeded") return false;
        if (status.Str("phase") is "Failed" or "Pending" or "Unknown") return true;
        if (int.TryParse(item["spec"].Str("replicas"), out var wanted))
            return !int.TryParse(status.Str("readyReplicas"), out var available) ? wanted > 0 : available < wanted;
        return (status?["conditions"]).Items().Any(c =>
            c.Str("type") == "Ready" && c.Str("status") is "False" or "Unknown");
    }

    internal static JsonObject Target(ResourceType type, JsonNode item)
    {
        var meta = item["metadata"];
        var target = type.Request(meta.Str("namespace"));
        foreach (var key in new[] { "name", "uid", "resourceVersion" })
            target[key] = meta.Str(key);
        if (target.Str("name") == "" || target.Str("uid") == "")
            throw new InvalidDataException("Refresh the resource to read its identity.");
        return target;
    }

    internal static JsonObject Display(JsonObject document)
    {
        var copy = document.Copy();
        if (copy.Str("kind") == "Secret")
        {
            foreach (var key in new[] { "data", "stringData" })
                if (copy.ContainsKey(key)) copy[key] = "[redacted]";
            if (copy["metadata"] is JsonObject metadata) metadata.Remove("annotations");
        }
        return copy;
    }

    internal static void Remember(JsonObject preferences, string key, JsonObject target, int maximum)
    {
        var list = preferences[key] as JsonArray ?? new();
        if (list.Parent == null) preferences[key] = list;
        foreach (var item in list.Items().Where(e => e.Str("uid") == target.Str("uid")).ToArray()) list.Remove(item);
        list.Insert(0, target.Copy());
        while (list.Count > maximum) list.RemoveAt(list.Count - 1);
    }

    internal static bool Update(Dictionary<string, JsonNode> items, JsonNode? change)
    {
        var item = change?["object"];
        var id = item?["metadata"].Str("uid") ?? "";
        if (item == null || id.Length == 0 || change.Str("type") == "ERROR") return false;
        if (change.Str("type") == "DELETED") items.Remove(id);
        else if (change.Str("type") is "MODIFIED" or "ADDED") items[id] = item;
        return items.Count <= 2000;
    }
}
