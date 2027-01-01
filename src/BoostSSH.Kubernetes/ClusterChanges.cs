using System.Text;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

internal sealed record ChangeReview(JsonObject Request, string Summary, string Names, JsonObject Conflicts);

internal static class ClusterChanges
{
    // Android KubeDebugSetup order. Only identifiers supported by the pinned
    // kubectl profile applier are sent to the engine.
    internal static string DebugImage(int index) => index switch
    {
        0 => "nicolaka/netshoot:latest",
        1 => "debian:trixie",
        2 => "busybox:1.37.0",
        _ => ""
    };

    internal static (string Id, string Help, bool Elevated) DebugProfile(int index, bool node) => index switch
    {
        0 => ("sysadmin", "Warning — runs privileged with all capabilities." +
            (node ? " Shares host namespaces and mounts the host filesystem at /host." : ""), true),
        1 => ("general", node
            ? "Warning — shares host namespaces and mounts the host filesystem at /host."
            : "Warning — grants process tracing capabilities.", true),
        2 => ("netadmin", "Warning — grants network administration capabilities." +
            (node ? " Shares host namespaces." : ""), true),
        3 => ("baseline", "No added capabilities.", false),
        4 => ("restricted", "Runs as a non-root user without added capabilities. Choose a compatible image.", false),
        _ => throw new InvalidDataException("Select a debug profile.")
    };

    // Admission controllers may add sidecars or init containers to the result.
    // Attach only to the named diagnostic container created by the shared engine.
    internal static PodContainer? DebugContainer(JsonObject request, JsonObject before, JsonObject result)
    {
        var metadata = result["metadata"];
        if (metadata.Str("namespace") != request.Str("namespace")) return null;
        string name;
        if (request.Str("node") != "")
        {
            if (metadata?["labels"].Str("app.kubernetes.io/managed-by") != "boostssh" ||
                result["spec"].Str("nodeName") != request.Str("node")) return null;
            name = "debugger";
        }
        else
        {
            if (metadata.Str("uid") != request.Str("uid") || metadata.Str("name") != request.Str("pod")) return null;
            var existing = before["spec"]?["ephemeralContainers"].Items().Select(c => c.Str("name")).ToHashSet() ?? [];
            var added = result["spec"]?["ephemeralContainers"].Items().Select(c => c.Str("name"))
                .Where(n => n.StartsWith("boostssh-debug-", StringComparison.Ordinal) && !existing.Contains(n)).Take(2).ToArray();
            if (added is not { Length: 1 }) return null;
            name = added[0];
        }
        return PodContainer.From(result).FirstOrDefault(c => c.Name == name);
    }

    internal static (string Text, bool Complete) Rollout(JsonNode item)
    {
        static long Number(JsonNode? node, string name, long fallback = 0) =>
            long.TryParse(node.Str(name), out var n) ? n : fallback;
        var state = item["status"];
        bool daemon = item.Str("kind") == "DaemonSet";
        var desired = daemon ? Number(state, "desiredNumberScheduled", -1) : Number(item["spec"], "replicas", 1);
        var ready = Number(state, daemon ? "numberReady" : "readyReplicas");
        var updated = Number(state, daemon ? "updatedNumberScheduled" : "updatedReplicas");
        var observed = Number(state, "observedGeneration", -1) >= Number(item["metadata"], "generation");
        if (!observed || desired < 0) return ("Waiting for the controller to observe this generation…", false);
        if (state?["conditions"].Items().Any(c => c.Str("reason") == "ProgressDeadlineExceeded") == true)
            return ("Rollout failed. The controller exceeded its progress deadline.", true);
        bool complete = ready == desired && updated == desired && (daemon || Number(state, "replicas") == desired);
        return ($"{ready} of {desired} ready · {updated} updated" + (complete ? " · Complete" : " · Checking every 3 seconds…"), complete);
    }

    internal static JsonObject? Template(JsonObject resource) => resource.Str("kind") switch
    {
        "Deployment" or "ReplicaSet" or "DaemonSet" or "StatefulSet" or "ReplicationController" =>
            resource["spec"]?["template"]?["spec"] as JsonObject,
        "CronJob" => resource["spec"]?["jobTemplate"]?["spec"]?["template"]?["spec"] as JsonObject,
        _ => null
    };

    internal static JsonObject UpdateContainer(JsonObject resource, string name, string image, string arguments,
        string environment, string limits)
    {
        var draft = resource.Copy();
        var container = Template(draft)?["containers"].Items().OfType<JsonObject>().SingleOrDefault(c => c.Str("name") == name);
        if (container == null || string.IsNullOrWhiteSpace(image))
            throw new InvalidDataException("Choose a container and specify an image.");
        container["image"] = image.Trim();
        try
        {
            Set("args", arguments, node => node is JsonArray list && list.All(a => a is JsonValue v && v.TryGetValue<string>(out _)));
            Set("env", environment, node => node is JsonArray list && list.All(a => a.Str("name") != ""));
            Set("resources", limits, node => node is JsonObject);
        }
        catch (System.Text.Json.JsonException) { throw new InvalidDataException("Use valid JSON for the container settings."); }
        return draft;

        void Set(string field, string text, Func<JsonNode?, bool> valid)
        {
            if (string.IsNullOrWhiteSpace(text)) { container.Remove(field); return; }
            var value = JsonNode.Parse(text);
            if (!valid(value)) throw new InvalidDataException($"Check the {field} format.");
            container[field] = value;
        }
    }

    internal static string Label(JsonNode target) => string.Join('/',
        new[] { target.Str("namespace"), target.Str("resource"), target.Str("name") }.Where(x => x.Length > 0));

    internal static IEnumerable<(string Command, string Caption)> Actions(JsonObject target, JsonObject resource)
    {
        var pair = (target.Str("group"), target.Str("resource"));
        if (pair is ("apps", "deployments" or "statefulsets" or "replicasets")) yield return ("scale", "Scale…");
        if (pair is ("apps", "deployments" or "statefulsets" or "daemonsets")) yield return ("restart", "Restart…");
        if (pair is ("apps", "deployments"))
        {
            yield return resource["spec"]?["paused"]?.GetValue<bool>() == true ? ("resume", "Resume…") : ("pause", "Pause…");
            yield return ("rollback", "Roll back…");
        }
        if (pair is ("batch", "cronjobs"))
        {
            yield return ("trigger", "Run now…");
            yield return resource["spec"]?["suspend"]?.GetValue<bool>() == true ? ("unsuspend", "Resume…") : ("suspend", "Suspend…");
        }
        if (pair is ("", "nodes"))
        {
            yield return resource["spec"]?["unschedulable"]?.GetValue<bool>() == true ? ("uncordon", "Uncordon…") : ("cordon", "Cordon…");
            yield return ("drain", "Drain…");
        }
    }

    internal static JsonObject Target(JsonObject target, JsonObject resource)
    {
        var metadata = resource["metadata"];
        string uid = metadata.Str("uid"), version = metadata.Str("resourceVersion");
        if (uid.Length == 0 || version.Length == 0 ||
            metadata.Str("name") != target.Str("name") || metadata.Str("namespace") != target.Str("namespace") ||
            target.Str("name").Length == 0 || target.Str("resource").Length == 0 ||
            target.Str("uid") != "" && target.Str("uid") != uid ||
            target.Str("resourceVersion") != "" && target.Str("resourceVersion") != version)
            throw new InvalidDataException("The target changed. Refresh it before making changes.");
        return new JsonObject
        {
            ["group"] = target.Str("group"), ["version"] = target.Str("version"),
            ["resource"] = target.Str("resource"), ["name"] = target.Str("name"),
            ["namespace"] = target.Str("namespace"), ["uid"] = uid, ["resourceVersion"] = version
        };
    }

    internal static JsonObject Operation(JsonObject target, JsonObject resource, string command, int number = 0)
    {
        if (!Actions(target, resource).Any(x => x.Command == command))
            throw new InvalidDataException("This action is unavailable for the selected resource.");
        var args = Target(target, resource);
        args["action"] = command;
        if (command == "scale")
        {
            if (number < 0) throw new InvalidDataException("Enter a nonnegative replica count.");
            args["replicas"] = number;
        }
        if (command == "rollback")
        {
            if (number < 1) throw new InvalidDataException("Enter an existing revision number.");
            args["revision"] = number;
        }
        return args;
    }

    internal static JsonObject Delete(JsonObject target, JsonObject resource, bool immediately)
    {
        var args = Target(target, resource);
        if (immediately && (args.Str("group") != "" || args.Str("resource") != "pods"))
            throw new InvalidDataException("Only a pod can be force deleted.");
        args["expectedResourceVersion"] = args.Str("resourceVersion");
        args["dryRun"] = true;
        args["forceDelete"] = immediately;
        return args;
    }

    internal static ChangeReview Review(string verb, JsonObject draft, JsonNode? preview)
    {
        if (verb is not ("apply" or "edit") || draft["dryRun"]?.GetValue<bool>() != true ||
            preview is not JsonArray { Count: > 0 } results || verb == "edit" && results.Count != 1)
            throw new InvalidDataException("The server returned an incomplete preview.");
        var commit = draft.Copy();
        commit["dryRun"] = false;
        var expected = new JsonObject();
        var conflicts = new JsonObject();
        var summary = new StringBuilder();
        var names = new List<string>();
        foreach (var row in results)
        {
            var reference = row?["reference"] as JsonObject;
            var before = row?["before"] as JsonObject;
            var after = row?["object"] as JsonObject;
            if (reference == null || row!["comparisonUnavailable"] != null || row["stale"] != null ||
                row.Str("name") == "" || row.Str("name") != reference.Str("name"))
                throw new InvalidDataException("The server could not compare these resources. Refresh and review them again.");
            string uid = before?["metadata"].Str("uid") ?? "", version = before?["metadata"].Str("resourceVersion") ?? "";
            if (before != null && (uid.Length == 0 || version.Length == 0 || reference.Str("uid") != uid))
                throw new InvalidDataException("Missing the reviewed resource identity.");
            names.Add(Label(reference));
            string target = row.Str("target");
            if (verb == "apply")
            {
                if (target.Length == 0 || expected.ContainsKey(target)) throw new InvalidDataException("Each target must appear exactly once.");
                expected[target] = new JsonObject { ["exists"] = before != null, ["uid"] = uid, ["resourceVersion"] = version };
            }
            else
            {
                if (before == null || uid != draft.Str("uid")) throw new InvalidDataException("The edited resource changed. Reopen it.");
                commit["resourceVersion"] = version;
            }
            if (verb == "apply" && before != null && row["ownershipConflicts"] is JsonArray { Count: > 0 })
            {
                conflicts[target] = true;
                summary.AppendLine($"Ownership conflict · {names[^1]}");
                continue;
            }
            if (row["error"] != null || after == null)
                throw new InvalidDataException("Server validation failed. Review the YAML and your permissions.");
            summary.AppendLine((before == null ? "Create " : "Update ") + names[^1]);
            Diff(summary, before, after, "");
            summary.AppendLine();
        }
        if (verb == "apply") commit["expected"] = expected;
        return new(commit, summary.ToString(), string.Join(", ", names), conflicts);
    }

    // Compare field paths instead of including server errors or raw source in the review.
    // Secret and last-applied values, including nested Secret objects, never appear.
    private static void Diff(StringBuilder result, JsonNode? previous, JsonNode? next, string path)
    {
        if (JsonNode.DeepEquals(previous, next)) return;
        if (result.Length > 96 * 1024) throw new InvalidDataException("Split this change into smaller reviews.");
        if (previous.Str("kind") == "Secret" || next.Str("kind") == "Secret")
        {
            result.AppendLine("  Secret contents changed · values hidden");
            return;
        }
        if (previous is JsonObject || next is JsonObject)
        {
            var before = previous as JsonObject;
            var after = next as JsonObject;
            foreach (var key in (before ?? []).Select(p => p.Key).Union((after ?? []).Select(p => p.Key)))
            {
                if (key is "managedFields" or "kubectl.kubernetes.io/last-applied-configuration") continue;
                if (before?[key] == null && after?[key] == null) continue;
                Diff(result, before?[key], after?[key], path == "" ? key : path + "." + key);
            }
        }
        else if (previous is JsonArray || next is JsonArray)
        {
            var before = previous as JsonArray;
            var after = next as JsonArray;
            for (int i = 0; i < Math.Max(before?.Count ?? 0, after?.Count ?? 0); i++)
                Diff(result, i < before?.Count ? before[i] : null, i < after?.Count ? after[i] : null, $"{path}[{i}]");
        }
        else
        {
            var line = $"  {path}   {previous?.ToJsonString() ?? "—"} → {next?.ToJsonString() ?? "—"}";
            if (line.Length > 96 * 1024) throw new InvalidDataException("Review a smaller change.");
            result.AppendLine(line);
        }
    }
}
