using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BoostSSH.Kubernetes;

internal static class KubernetesApplications
{
    internal const int MaxArchive = 3 * 1024 * 1024;

    internal static JsonObject Helm(string action, string ns, string name = "") =>
        new() { ["action"] = action, ["namespace"] = ns, ["name"] = name };

    internal static void ValidateChart(JsonObject request)
    {
        string name = request.Str("name"), ns = request.Str("namespace");
        if (!Label(name, 53) || !Label(ns, 63))
            throw new InvalidDataException("Enter a lowercase release name and an existing namespace.");
        if (request.Str("archive").Length != 0) return;
        var chart = request.Str("chart");
        var repo = request.Str("repository");
        if (chart.Length == 0 || !(Source(chart) || (Label(chart, 253) && Source(repo, httpsOnly: true))))
            throw new InvalidDataException("Choose a chart archive, an HTTPS or OCI chart, or a chart name and HTTPS repository.");
    }

    private static bool Label(string value, int max) =>
        value.Length > 0 && value.Length <= max &&
        Regex.IsMatch(value, @"\A[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\z", RegexOptions.CultureInvariant);

    internal static bool Source(string source, bool httpsOnly = false) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        (uri.Scheme == "https" || (!httpsOnly && uri.Scheme == "oci")) &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    // A new release with the same name and revision is still a different
    // release. The engine enforces the Secret identity at the point of write.
    private static void Bind(JsonObject action, JsonObject release)
    {
        if (!int.TryParse(release.Str("version"), out int revision) || revision < 1 ||
            release["reviewedRelease"] is not JsonObject identity ||
            identity.Str("name") != $"sh.helm.release.v1.{action.Str("name")}.v{revision}" ||
            identity.Str("uid") == "" || identity.Str("resourceVersion") == "" ||
            action.Str("name") != release.Str("name") || action.Str("namespace") != release.Str("namespace"))
            throw new InvalidDataException("Refresh this release before making a change.");
        action["expectedRevision"] = revision;
        action["expectedRelease"] = identity.Copy();
    }

    internal static JsonObject Change(JsonObject release, string action, int revision = 0)
    {
        if (action is not ("rollback" or "uninstall") || (action == "rollback" && revision <= 0))
            throw new InvalidDataException("Select a release revision to roll back to.");
        var request = Helm(action, release.Str("namespace"), release.Str("name"));
        Bind(request, release);
        if (action == "rollback") request["revision"] = revision;
        return request;
    }

    internal static JsonObject ReviewedChart(JsonObject frozen, JsonObject review, JsonObject? original)
    {
        if (frozen["dryRun"]?.GetValue<bool>() != true ||
            frozen.Str("action") != (original == null ? "install" : "upgrade") ||
            review.Str("chartDigest") is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("A valid chart preview is required before applying changes.");
        var result = frozen.Copy();
        if (original != null)
        {
            Bind(result, original);
            if (review.Str("reviewedRevision") != result.Str("expectedRevision") ||
                !JsonNode.DeepEquals(review["reviewedRelease"], result["expectedRelease"]))
                throw new InvalidDataException("The release changed during preview. Refresh it and review again.");
        }
        result["expectedChartDigest"] = digest;
        result["dryRun"] = false;
        return result;
    }

    // Never put rendered values in the review. Even non-Secret resources can
    // contain credentials. Include field names and mark redacted value changes.
    internal static string Changes(JsonArray previous, JsonArray rendered, string ns)
    {
        Dictionary<string, JsonObject> Index(JsonArray documents)
        {
            var result = new Dictionary<string, JsonObject>();
            foreach (var item in documents.OfType<JsonObject>())
            {
                var metadata = item["metadata"];
                var api = item.Str("apiVersion").Split('/');
                string scope = metadata.Str("namespace");
                string id = $"{(api.Length == 2 ? api[0] : "core")} / {item.Str("kind")} / " +
                            $"{(scope == "" ? ns : scope)} / {metadata.Str("name")}";
                if (!result.TryAdd(id, item))
                    throw new InvalidDataException("Duplicate rendered resource. Review the source chart.");
            }
            return result;
        }

        var before = Index(previous);
        var after = Index(rendered);
        var lines = new StringBuilder();
        foreach (string id in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            if (!after.TryGetValue(id, out var current)) lines.AppendLine($"Remove   {id}");
            else if (!before.TryGetValue(id, out var old)) lines.AppendLine($"Create   {id}");
            else if (!JsonNode.DeepEquals(old, current))
            {
                var changed = current.Select(p => p.Key).Union(old.Select(p => p.Key))
                    .Where(k => !JsonNode.DeepEquals(old[k], current[k]));
                lines.AppendLine($"Change   {id}   ({string.Join(", ", changed)})");
            }
            if (lines.Length > 65536) throw new InvalidDataException("Too many changes to review safely.");
        }
        return lines.Length == 0 ? "No rendered resource changes." : lines.ToString();
    }

    internal static IEnumerable<JsonObject> Inventory(JsonObject resource, bool argo)
    {
        var status = resource["status"];
        var items = argo ? status?["resources"] : status?["inventory"]?["entries"];
        foreach (var entry in items.Items().OfType<JsonObject>())
        {
            if (argo)
            {
                if (entry.Str("kind") != "" && entry.Str("name") != "") yield return entry.Copy();
                continue;
            }
            string[] parts = entry.Str("id").Split('_');
            if (parts.Length == 4 && parts[1] != "" && parts[3] != "")
                yield return new JsonObject
                {
                    ["namespace"] = parts[0], ["name"] = parts[1], ["group"] = parts[2],
                    ["kind"] = parts[3], ["version"] = entry.Str("v")
                };
        }
    }

    internal static bool IsFlux(JsonObject target) =>
        (target.Str("group"), target.Str("resource")) is
            ("kustomize.toolkit.fluxcd.io", "kustomizations") or
            ("helm.toolkit.fluxcd.io", "helmreleases") or
            ("source.toolkit.fluxcd.io", "gitrepositories" or "ocirepositories" or "buckets");

    internal static bool IsArgo(JsonObject target) => target.Str("group") == "argoproj.io" &&
        target.Str("resource") == "applications";

    internal static JsonObject GitChange(JsonObject target, string action, string revision = "")
    {
        bool allowed = (IsArgo(target) && action is "sync" or "refresh" or "hardRefresh") ||
                       (IsFlux(target) && action is "reconcile" or "suspend" or "unsuspend");
        if (!allowed || target.Str("uid") == "" || target.Str("resourceVersion") == "" ||
            (revision != "" && action != "sync"))
            throw new InvalidDataException("Select a current Argo CD application or Flux resource.");
        var result = target.Copy();
        result["action"] = action;
        if (revision != "") result["targetRevision"] = revision;
        return result;
    }
}
