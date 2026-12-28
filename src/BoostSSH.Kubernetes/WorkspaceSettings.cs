using System.Text.Json;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeProfiles
{
    // Called under the broker's profile lock. Contexts in the same imported
    // file can connect to different servers and must not share workspace state.
    internal JsonObject WorkspaceSettings(Guid profile, string context, string server, JsonObject args)
    {
        var data = Preferences(profile);
        var scope = JsonSerializer.Serialize(new[] { context, server });
        if (data[scope] is not JsonObject copies) data[scope] = copies = new();
        var name = args.Str("workspace");
        if (name.Length > 60 || name.Any(char.IsControl) || name != name.Trim())
            throw new InvalidDataException("Enter a workspace name of up to 60 characters.");
        var current = copies[name] as JsonObject;
        if (args["save"] is JsonObject change)
        {
            var fork = args["fork"]?.GetValue<bool>() == true;
            if (fork)
            {
                if (name.Length == 0 || current != null)
                    throw new InvalidDataException("Choose a new name for the workspace copy.");
                if (copies.Count >= 16)
                    throw new InvalidDataException("Remove an unused workspace before creating another.");
            }
            else if (current.Str("revision") != args.Str("revision") || current == null && name.Length != 0)
                throw new InvalidDataException("Another window changed this workspace. Open History to reload it or save a copy.");
            current = new JsonObject { ["revision"] = Guid.NewGuid().ToString("N"), ["settings"] = change.Copy() };
            copies[name] = current;
            Preferences(profile, data);
        }
        else if (name.Length != 0 && current == null)
            throw new InvalidDataException("This workspace no longer exists. Reload the default workspace.");
        if (args["remove"]?.GetValue<bool>() == true)
        {
            if (name.Length == 0 || current.Str("revision") != args.Str("revision") || args["save"] != null)
                throw new InvalidDataException("Reload the selected workspace before removing it.");
            copies.Remove(name);
            Preferences(profile, data);
            name = "";
            current = copies[name] as JsonObject;
        }
        var result = current?["settings"]?.AsObject().Copy() ?? new();
        result["_workspace"] = new JsonObject
        {
            ["name"] = name, ["revision"] = current.Str("revision"),
            ["copies"] = new JsonArray(copies.Select(c => c.Key).Where(n => n.Length > 0)
                .Order().Select(n => (JsonNode?)JsonValue.Create(n)).ToArray())
        };
        return result;
    }
}
