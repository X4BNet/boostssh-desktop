using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

// Each workspace owns its reviews. A mutation consumes the matching preview,
// including all targets, preconditions and any explicit ownership overrides.
internal sealed class ManifestReviews
{
    private readonly Dictionary<(string Operation, string Digest), long> pending = new();

    internal void Record(string operation, JsonObject draft, JsonNode? response)
    {
        var review = ClusterChanges.Review(operation, draft, response);
        if (review.Conflicts.Count != 0) return;
        var key = (operation, Fingerprint(review.Request));
        lock (pending)
        {
            if (pending.Count >= 32) pending.Remove(pending.MinBy(x => x.Value).Key);
            pending[key] = Environment.TickCount64;
        }
    }

    internal void Consume(string operation, JsonObject request)
    {
        var key = (operation, Fingerprint(request));
        lock (pending)
            if (!pending.Remove(key, out var when) || Environment.TickCount64 - when > 600_000)
                throw new InvalidDataException("Preview the current manifest before applying changes.");
    }

    internal void Clear()
    {
        lock (pending) pending.Clear();
    }

    private static string Fingerprint(JsonObject request)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(request);
        try { return Convert.ToHexString(SHA256.HashData(data)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
