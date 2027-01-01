using System.Globalization;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

// These are display values only. Metrics never become part of the editable API object.
internal static class ResourceFacts
{
    private static readonly string[] StatusGroups = ["containerStatuses", "initContainerStatuses", "ephemeralContainerStatuses"];

    internal static string Ready(JsonNode item) =>
        Readiness(item) is { } counts ? $"{counts.Ready}/{counts.Total}" : "—";

    internal static (int Ready, int Total)? Readiness(JsonNode item)
    {
        var spec = (item as JsonObject)?["spec"] as JsonObject;
        var status = (item as JsonObject)?["status"] as JsonObject;
        int desired = (spec?["containers"] as JsonArray)?.Count ?? 0;
        if (desired > 0)
        {
            int ready = (status?["containerStatuses"]).Items().Count(c =>
                c.Str("ready").Equals("true", StringComparison.OrdinalIgnoreCase));
            return (ready, desired);
        }
        if (item.Str("kind") == "Pod") return null;
        if (item.Str("kind") == "DaemonSet")
            return (Number(status, "numberReady"), Number(status, "desiredNumberScheduled"));
        return spec?.ContainsKey("replicas") == true
            ? (Number(status, "readyReplicas"), Number(spec, "replicas", 1)) : null;
    }

    private static int Number(JsonNode? obj, string key, int fallback = 0) =>
        int.TryParse(obj.Str(key), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : fallback;

    internal static int? Restarts(JsonNode item)
    {
        if ((item as JsonObject)?["status"] is not JsonObject status) return null;
        int? total = null;
        foreach (string group in StatusGroups)
        {
            if (status[group] is null) continue;
            if (status[group] is not JsonArray entries) return null;
            foreach (var entry in entries)
            {
                int count = Number(entry, "restartCount", -1);
                if (count < 0 || total > int.MaxValue - count) return null;
                total = (total ?? 0) + count;
            }
        }
        return total;
    }

    internal static double? Usage(JsonNode? metric, string key)
    {
        if (metric is not JsonObject sample || key is not ("cpu" or "memory")) return null;
        if (sample.ContainsKey("usage")) return Quantity(sample["usage"].Str(key));
        if (sample["containers"] is not JsonArray { Count: > 0 } containers) return null;

        // A partial pod total would be misleading. Require every container's sample.
        double total = 0;
        foreach (var container in containers)
        {
            if (container is not JsonObject row || Quantity(row["usage"].Str(key)) is not double value) return null;
            total += value;
        }
        return double.IsFinite(total) ? total : null;
    }

    private static double? Quantity(string raw)
    {
        int end = raw.Length;
        while (end > 0 && char.IsAsciiLetter(raw[end - 1])) end--;
        const NumberStyles format = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        if (!double.TryParse(raw.AsSpan(0, end), format, CultureInfo.InvariantCulture, out var value) || value < 0)
            return null;
        double scale = raw.AsSpan(end) switch
        {
            "n" => 1e-9, "u" => 1e-6, "m" => 1e-3, "" => 1,
            "k" or "K" => 1e3, "M" => 1e6, "G" => 1e9, "T" => 1e12, "P" => 1e15, "E" => 1e18,
            "Ki" => 1L << 10, "Mi" => 1L << 20, "Gi" => 1L << 30,
            "Ti" => 1L << 40, "Pi" => 1L << 50, "Ei" => 1L << 60,
            _ => double.NaN
        };
        double result = value * scale;
        return double.IsFinite(result) ? result : null;
    }
}
