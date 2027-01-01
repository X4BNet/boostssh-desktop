using System.Globalization;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

// The overview is a projection of the Android engine's bounded snapshots.
// Readiness is distinct from total objects, including completed pods and scaled-down controllers.
internal sealed record OverviewHealth(string Count, string Summary, bool Review, bool Complete)
{
    internal static bool Partial(JsonNode? section) =>
        section?["overview"].Str("complete").Equals("false", StringComparison.OrdinalIgnoreCase) == true ||
        (section?["metadata"]).Str("continue").Length > 0;

    internal static OverviewHealth Read(string resource, JsonNode? section)
    {
        if (section?["items"] is not JsonArray || section.Str("unavailable").Length != 0)
            return new("—", "Unavailable", false, false);
        bool partial = Partial(section);
        int total = 0, ready = 0, review = 0, inactive = 0, completed = 0;
        foreach (var item in section.Items())
        {
            total++;
            var status = item["status"];
            if (resource == "namespaces") continue;
            if (resource == "pods" && status.Str("phase") is "Failed" or "Succeeded")
            {
                if (status.Str("phase") == "Failed") review++;
                completed++;
                continue;
            }
            if (resource is "pods" or "nodes")
            {
                if ((status?["conditions"]).Items().Any(c => c.Str("type") == "Ready" && c.Str("status") == "True"))
                    ready++;
                else review++;
                continue;
            }

            bool daemon = resource == "daemonsets";
            long desired = daemon ? Number(status, "desiredNumberScheduled", -1) : Number(item["spec"], "replicas", 1);
            if (desired < 0 || Number(status, "observedGeneration") < Number(item["metadata"], "generation")
                || daemon && Number(status, "numberMisscheduled") != 0)
            {
                review++;
                continue;
            }
            if (desired == 0) { inactive++; continue; }
            long available = Number(status, resource switch
            {
                "statefulsets" => "readyReplicas",
                "daemonsets" => "numberAvailable",
                _ => "availableReplicas"
            });
            if (available >= desired) ready++;
            else review++;
        }
        var parts = new List<string>();
        if (total == 0) parts.Add(partial ? "No results yet" : "None found");
        else if (resource == "namespaces") parts.Add("Cluster-wide");
        else if (resource == "pods" && completed == total) parts.Add("No active pods");
        else if (resource == "pods" && completed > 0) parts.Add($"{ready:N0} of {total - completed:N0} active pods ready");
        else if (resource == "pods") parts.Add($"{ready:N0} of {total:N0} ready");
        else parts.Add($"{ready:N0} ready");
        if (inactive > 0) parts.Add($"{inactive:N0} inactive");
        if (review > 0) parts.Add($"{review:N0} to review");
        if (partial) parts.Add("Partial");
        return new(total.ToString("N0") + (partial ? "+" : ""), string.Join(" · ", parts), review > 0, !partial);
    }

    private static long Number(JsonNode? obj, string field, long fallback = 0) =>
        long.TryParse(obj.Str(field), out long value) ? value : fallback;

    // The original quantity and node capacity stay available in the tooltip.
    internal static string Quantity(string raw)
    {
        if (raw.Length == 0) return "—";
        if (raw.EndsWith("Ki", StringComparison.Ordinal) &&
            long.TryParse(raw.AsSpan(0, raw.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out long kib) &&
            kib >= 1024) return $"{kib / 1024d:N1} MiB";
        if (raw[^1] is 'n' or 'u' &&
            long.TryParse(raw.AsSpan(0, raw.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out long cpu))
        {
            double milli = cpu / (raw[^1] == 'n' ? 1_000_000d : 1_000d);
            return milli is > 0 and < .1 ? "<0.1m" : $"{milli:0.#}m";
        }
        return raw;
    }
}
