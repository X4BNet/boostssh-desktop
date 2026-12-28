using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

// Stored in the local encrypted workspace, never in Drive, a diagnostic or the operation log.
internal static class ManifestDrafts
{
    internal static string Id(KubeEdit profile, string action, JsonObject args) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            profile.Id.ToString("N"), profile.Generation.ToString("N"), profile.Context,
            profile.SshConnectionId, action, args.Str("group"), args.Str("version"), args.Str("resource"),
            args.Str("namespace"), args.Str("name"), args.Str("uid")
        })));

    internal static JsonObject? Get(JsonObject preferences, string id) =>
        preferences["manifestDrafts"]?[id] as JsonObject;

    internal static JsonObject Updated(JsonObject preferences, string id, string? text, string? original)
    {
        var all = (preferences["manifestDrafts"] as JsonObject)?.Copy() ?? new JsonObject();
        if (text == null) all.Remove(id);
        else
        {
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("Enter a manifest before saving a draft.");
            all[id] = new JsonObject { ["text"] = text, ["original"] = original, ["time"] = DateTimeOffset.UtcNow.ToString("u") };
            if (all.Count > 25 || Encoding.UTF8.GetByteCount(all.ToJsonString()) > 512 * 1024)
                throw new InvalidDataException("Draft space is full. Discard another draft or save a smaller manifest.");
        }
        return all;
    }
}
