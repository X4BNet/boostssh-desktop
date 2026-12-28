using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    // Each relation scan touches multiple API types. Load one branch at a time
    // and cap both the total work and the controls retained by a single dialog.
    private sealed class OwnershipTree(KubeWorkspaceWindow workspace, CancellationToken token)
    {
        private readonly SemaphoreSlim scan = new(1, 1);
        private readonly TreeView tree = new();
        private ResourceType[] kinds = workspace.catalog;
        private bool discovered;
        private int remaining = 240, scans = 32;
        private const int Depth = 8;
        private const string Limited = "Tree limit reached. Open a resource to start a new tree.";
        private const string Denied = "Read access denied for this resource.";
        private const string Partial = "Some resource types were unavailable. Permissions or scan limits may hide other resources.";

        internal Control View => tree;

        private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
        private static void Note(TreeViewItem parent, string text) => parent.Items.Add(new TreeViewItem
            { Header = Label(text), IsEnabled = false });

        internal Task Start(JsonObject target, JsonObject resource)
        {
            Identify(tree, "Ownership", "Ownership tree");
            var root = new TreeViewItem { Header = Heading(TargetName(target)) };
            tree.Items.Add(root);
            var load = Expand(root, target, [target.Str("uid")], false, resource["metadata"]?["ownerReferences"]);
            root.IsExpanded = true;
            return load;
        }

        private ResourceType? Kind(JsonNode reference) => kinds.FirstOrDefault(k =>
            k.Kind == reference.Str("kind") && reference.Str("apiVersion") ==
            (k.Group == "" ? k.Version : k.Group + "/" + k.Version));

        private async Task ResolveKinds(JsonNode[] owners)
        {
            // Explorer only includes listable resources. An owner may support
            // get without list, and bookmarks can open without an explorer.
            if (discovered || owners.All(reference => Kind(reference) != null)) return;
            discovered = true;
            try
            {
                var result = await workspace.client.Call("discover", new(), token);
                var readable = result?["resources"].Items().OfType<JsonObject>()
                    .Where(r => r.Str("resource") != "" && !r.Str("resource").Contains('/'))
                    .Where(r => r["verbs"].Items().Any(v => v.ToString() is "get" or "list"))
                    .Select(r => new ResourceType(r.Str("group"), r.Str("version"), r.Str("resource"),
                        r.Str("kind"), r["namespaced"]?.GetValue<bool>() == true)) ?? [];
                kinds = [.. readable.Union(kinds)];
            }
            catch (Exception e) when (Unavailable(e)) { /* Keep already discovered kinds. */ }
        }

        private static bool Unavailable(Exception e) => e is InvalidDataException or InvalidOperationException or IOException;

        private async Task<bool> CanRead(JsonObject target)
        {
            var request = target.Copy();
            request["action"] = "get";
            try
            {
                var response = await workspace.client.Call("access", request, token);
                var status = response?["status"];
                return status?["denied"]?.GetValue<bool>() != true && status?["allowed"]?.GetValue<bool>() != false;
            }
            catch (Exception e) when (Unavailable(e))
            {
                // SelfSubjectAccessReview may itself be unavailable. The API
                // still checks the actual UID-bound read for this identity.
                return true;
            }
        }

        private async Task Expand(TreeViewItem parent, JsonObject target, string[] path, bool viaOwner,
            JsonNode? initialOwners = null)
        {
            parent.Items.Clear();
            Note(parent, "Loading relationships…");
            await scan.WaitAsync(token);
            try
            {
                if (remaining == 0 || scans-- <= 0)
                {
                    parent.Items.Clear();
                    Note(parent, Limited);
                    return;
                }
                if (path.Length > 1 && !await CanRead(target))
                {
                    parent.Items.Clear();
                    Note(parent, Denied);
                    if (parent.Header is Button button) button.IsEnabled = false;
                    return;
                }

                token.ThrowIfCancellationRequested();
                JsonObject? response = null;
                try { response = await workspace.client.Call("relations", target, token) as JsonObject; }
                catch (Exception e) when (Unavailable(e)) { /* Retain owner links from the initial resource. */ }
                token.ThrowIfCancellationRequested();
                var owners = (response?.ContainsKey("owners") == true ? response["owners"] : initialOwners)
                    .Items().Take(remaining + 1).ToArray();
                await ResolveKinds(owners);
                token.ThrowIfCancellationRequested();
                parent.Items.Clear();
                bool partial = response == null || response["warnings"].Items().Any();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var ns = target.Str("namespace");

                var links = owners.Select(row => (row, true))
                    .Concat(response.Items().Take(remaining + 1).Select(row => (row, false)));
                foreach (var (row, owner) in links)
                {
                    var name = row.Str("name");
                    var id = row.Str("uid");
                    if (id == "" || name == "") { partial = true; continue; }
                    // A -> child -> owner A is the normal inverse edge. Other
                    // returns to the current path are cycles, including self-links.
                    if (path.Length > 1 && id == path[^2] && viaOwner != owner) continue;
                    if (!seen.Add(id)) continue;
                    if (remaining == 0) { Note(parent, Limited); break; }
                    remaining--;
                    JsonObject child;
                    if (owner)
                    {
                        var type = Kind(row);
                        if (type == null || type.Namespaced && ns == "")
                        {
                            Note(parent, $"Owner · {row.Str("kind")} / {name} · API unavailable");
                            partial = true;
                            continue;
                        }
                        child = type.Request(ns);
                    }
                    else
                    {
                        if (row.Str("resource") == "" || ns != "" && row.Str("namespace") != ns)
                        {
                            partial = true;
                            continue;
                        }
                        child = new JsonObject();
                        foreach (var field in new[] { "group", "version", "resource", "namespace" })
                            child[field] = row.Str(field);
                    }
                    child["name"] = name;
                    child["uid"] = id;
                    if (path.Contains(id)) Note(parent, "Already shown above · " + TargetName(child));
                    else parent.Items.Add(Branch(child, [.. path, id], owner));
                }
                if (partial) Note(parent, Partial);
                if (parent.Items.Count == 0) Note(parent, "No visible owner or dependent resources.");
            }
            finally { scan.Release(); }
        }

        private TreeViewItem Branch(JsonObject target, string[] path, bool owner)
        {
            string title = (owner ? "Owner · " : "") + TargetName(target);
            var item = new TreeViewItem();
            var open = Action(title, async () =>
            {
                if (!await CanRead(target)) throw new InvalidDataException(Denied);
                token.ThrowIfCancellationRequested();
                await workspace.Inspect(target.Copy(), workspace.lifetime.Token);
            });
            ToolTip.SetTip(open, owner ? "Open owner details" : "Open dependent details");
            item.Header = open;
            Identify(item, "Relation." + target.Str("uid"), (owner ? "" : "Dependent · ") + title);
            if (path.Length >= Depth) Note(item, Limited);
            else
            {
                Note(item, "Expand to show related resources.");
                bool loaded = false;
                item.PropertyChanged += async (_, change) =>
                {
                    if (loaded || change.Property != TreeViewItem.IsExpandedProperty || !item.IsExpanded) return;
                    loaded = true;
                    await workspace.Safe(() => Expand(item, target, path, owner));
                };
            }
            return item;
        }
    }
}
