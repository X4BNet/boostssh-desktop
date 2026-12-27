using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private Control MutationTools(JsonObject target, JsonObject resource)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(Action("Edit YAML…", () => EditResource(target, resource)));
        if (ClusterChanges.Template(resource)?["containers"] is JsonArray { Count: > 0 })
            panel.Children.Add(Action("Edit containers…", () => EditContainers(target, resource)));
        foreach (var (command, label) in ClusterChanges.Actions(target, resource))
            panel.Children.Add(Action(label, () => ChangeWorkload(target, resource, command, label.TrimEnd('…'))));
        var restart = ClusterChanges.Actions(target, resource).Any(a => a.Command == "restart");
        if (restart) panel.Children.Add(Action("Rollout status…", () => FollowRollout(target)));
        panel.Children.Add(Action("Bulk actions…", () => BulkChanges(target, restart)));
        if (target.Str("group") == "" && target.Str("resource") is "pods" or "nodes")
        {
            panel.Children.Add(Action("Debug…", () => StartDebug(target, resource)));
            panel.Children.Add(Action("Clean up debug pods…", CleanupDebugPods));
        }
        panel.Children.Add(Action("Delete…", () => DeleteResource(target, resource, false)));
        if (target.Str("resource") == "pods" && target.Str("group") == "")
            panel.Children.Add(Action("Force delete…", () => DeleteResource(target, resource, true)));
        return panel;
    }

    private static TextBlock ChangeLabel(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static TextBox ChangeField(string name, string text = "")
    {
        var value = new TextBox { Text = text, FlowDirection = FlowDirection.LeftToRight, PlaceholderText = name };
        AutomationProperties.SetName(value, name);
        return value;
    }

    private Task<bool> ReviewDialog(string title, Control body, string label, bool large = false)
    {
        var dialog = new Window
        {
            Title = $"{title} · {profile.Name} · {profile.Context}", WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Width = large ? 780 : 460, MinWidth = 360, CanResize = large, CanMaximize = large,
            Height = large ? 560 : double.NaN, SizeToContent = large ? SizeToContent.Manual : SizeToContent.Height,
            MaxHeight = large ? double.PositiveInfinity : 600, FlowDirection = FlowDirection
        };
        var action = new Button { Content = label };
        action.Classes.Add("accent");
        AutomationProperties.SetAutomationId(action, "Kube.ReviewAccept");
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, action } };
        DockPanel.SetDock(buttons, Dock.Bottom);
        dialog.Content = new DockPanel { Margin = new Thickness(16), Children = { buttons,
            large ? body : new ScrollViewer { Content = body } } };
        cancel.Click += (_, _) => dialog.Close(false);
        action.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => cancel.Focus();
        return dialog.ShowDialog<bool>(this);
    }

    private async Task<JsonNode?> SendChange(string op, JsonObject args, string action, string target)
    {
        lifetime.Token.ThrowIfCancellationRequested();
        await Record(action, target, "Pending review of outcome");
        JsonNode? response;
        try
        {
            response = await client.Call(op, args, lifetime.Token);
            if (op is "edit" or "apply" && (response is not JsonArray { Count: > 0 } list ||
                list.Any(row => row?["error"] != null || row?["outcome"] != null || row?["object"] == null)))
                throw new InvalidDataException("One or more changes failed or became stale. Review the affected resources.");
        }
        catch
        {
            await Record(action, target, "Unconfirmed · refresh before retrying");
            throw;
        }
        await Record(action, target, "Accepted");
        Status(action + " accepted · " + target);
        return response;
    }

    private async Task ChangeWorkload(JsonObject target, JsonObject resource, string action, string caption)
    {
        var label = ClusterChanges.Label(target);
        var count = ChangeField("Replicas", resource["spec"].Str("replicas"));
        var revision = ChangeField("Revision");
        var force = new CheckBox { Content = "Evict unmanaged pods" };
        var delete = new CheckBox { Content = "Delete local emptyDir data" };
        var fields = new StackPanel { Spacing = 10, Children = { ChangeLabel(label) } };
        switch (action)
        {
            case "scale":
                fields.Children.Add(ChangeLabel("Desired replicas"));
                fields.Children.Add(count);
                break;
            case "rollback":
                fields.Children.Add(ChangeLabel("Existing deployment revision"));
                fields.Children.Add(revision);
                break;
            case "drain":
                fields.Children.Add(ChangeLabel("Cordon this node and evict pods. A failed drain can leave the node cordoned."));
                fields.Children.Add(force);
                fields.Children.Add(delete);
                break;
            default:
                fields.Children.Add(ChangeLabel(caption + " this resource?"));
                break;
        }
        if (!await ReviewDialog(caption, fields, caption)) return;
        int number = 0;
        if (action is "scale" or "rollback" && !int.TryParse(action == "scale" ? count.Text : revision.Text, out number))
            throw new InvalidDataException("Enter a whole number.");
        var args = ClusterChanges.Operation(target, resource, action, number);
        if (action == "drain")
        {
            args["force"] = force.IsChecked == true;
            args["deleteLocalData"] = delete.IsChecked == true;
            args["timeoutSeconds"] = 600;
        }
        await SendChange("operation", args, caption, label);
    }

    private async Task<bool> DeleteResource(JsonObject target, JsonObject resource, bool force)
    {
        var args = ClusterChanges.Delete(target, resource, force);
        var label = ClusterChanges.Label(target);
        var preview = await client.Call("delete", args, lifetime.Token);
        var title = force ? "Force delete" : "Delete";
        string message = force ? "Stop waiting for graceful shutdown. Processes may still be running on the node." :
            "Dependent objects can also be removed.";
        if (preview?["dryRunUnavailable"]?.GetValue<bool>() == true)
        {
            var access = target.Copy();
            access["action"] = "delete";
            var permissions = await client.Call("access", access, lifetime.Token);
            if (permissions?["status"]?["allowed"]?.GetValue<bool>() != true)
                throw new InvalidDataException("Cannot verify deletion permission. Refresh the resource.");
            message += "\nServer dry-run is unavailable. Permission was checked, but deletion has not been tested.";
        }
        else if (preview.Str("result") != "Deletion check passed")
            throw new InvalidDataException("The deletion check failed.");
        if (!await Confirm(title + " " + label + "?", message)) return false;
        args["dryRun"] = false;
        await SendChange("delete", args, title, label);
        return true;
    }

    private Task ApplyManifest() => ManifestEditor("apply", new JsonObject { ["namespace"] = Namespace }, "");

    private async Task EditResource(JsonObject target, JsonObject resource)
    {
        var args = ClusterChanges.Target(target, resource);
        if (resource.Str("kind") == "Secret" &&
            !await Confirm("Edit Secret?", "The editor will show the unmasked YAML. Values stay hidden in the review.")) return;
        string original = (await client.Call("format", new() { ["text"] = resource.ToJsonString(), ["mask"] = false },
            lifetime.Token))?.GetValue<string>() ?? throw new InvalidDataException("Unable to open this resource.");
        args["original"] = original;
        await ManifestEditor("edit", args, original);
    }

    private async Task EditContainers(JsonObject target, JsonObject resource)
    {
        var containers = ClusterChanges.Template(resource)!["containers"].Items().ToArray();
        var picker = new ComboBox { ItemsSource = containers.Select(c => c.Str("name")).ToArray(), SelectedIndex = 0 };
        if (!await ReviewDialog("Choose a container", picker, "Edit")) return;
        var item = containers[picker.SelectedIndex];
        var image = ChangeField("Image", item.Str("image"));
        var args = ChangeField("Arguments", item.Str("args"));
        var env = ChangeField("Environment", item.Str("env"));
        var limits = ChangeField("Resource requests and limits", item.Str("resources"));
        foreach (var box in new[] { args, env, limits })
        {
            box.AcceptsReturn = true;
            box.MaxHeight = 100;
            box.TextWrapping = TextWrapping.Wrap;
        }
        var fields = new StackPanel
        {
            Spacing = 6, Children =
            {
                ChangeLabel("Image"), image, ChangeLabel("Arguments · JSON array of strings"), args,
                ChangeLabel("Environment · JSON array of variables"), env,
                ChangeLabel("Resource requests and limits · JSON object"), limits
            }
        };
        if (!await ReviewDialog("Edit " + item.Str("name"), fields, "Review YAML…")) return;
        var changed = ClusterChanges.UpdateContainer(resource, item.Str("name"), image.Text ?? "", args.Text ?? "",
            env.Text ?? "", limits.Text ?? "");
        var request = ClusterChanges.Target(target, resource);
        request["original"] = resource.ToJsonString();
        var yaml = await client.Call("format", new() { ["text"] = changed.ToJsonString() }, lifetime.Token);
        await ManifestEditor("edit", request, yaml?.GetValue<string>() ?? changed.ToJsonString());
    }

    private async Task ManifestEditor(string operation, JsonObject initial, string original)
    {
        var source = ChangeField("YAML manifest", original);
        AutomationProperties.SetAutomationId(source, "Kube.Manifest");
        source.AcceptsReturn = source.AcceptsTab = true;
        source.IsUndoEnabled = false;
        source.FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono, monospace");
        var tools = new WrapPanel();
        var note = ChangeLabel("Review uses a server dry-run. Check the namespace before applying.");
        var draftId = ManifestDrafts.Id(profile, operation, initial);
        var stored = ManifestDrafts.Get(Preferences, draftId);
        var restore = Action("Restore draft", () =>
        {
            if (stored == null) throw new InvalidDataException("No draft is saved for this target.");
            source.Text = stored.Str("text");
            if (operation == "edit") initial["original"] = stored.Str("original");
            note.Text = "Restored an earlier draft. Compare it with the current resource before applying.";
            return Task.CompletedTask;
        });
        Button? discard = null;
        discard = Action("Discard draft", () => SaveDraft(null));
        restore.IsVisible = discard.IsVisible = stored != null;
        if (stored != null) note.Text = $"Local draft saved {stored.Str("time")}. Restore it or keep editing this copy.";
        async Task SaveDraft(string? text)
        {
            var drafts = ManifestDrafts.Updated(Preferences, draftId, text, initial.Str("original"));
            var previous = Preferences["manifestDrafts"];
            Preferences["manifestDrafts"] = drafts;
            try { await SavePreferences(); }
            catch
            {
                if (ReferenceEquals(Preferences["manifestDrafts"], drafts)) Preferences["manifestDrafts"] = previous;
                throw;
            }
            stored = ManifestDrafts.Get(Preferences, draftId);
            restore.IsVisible = discard!.IsVisible = stored != null;
            note.Text = stored == null ? "Local draft discarded." : "Encrypted draft saved on this device.";
        }
        var pane = new DockPanel();
        DockPanel.SetDock(tools, Dock.Top);
        DockPanel.SetDock(note, Dock.Bottom);
        pane.Children.Add(tools);
        pane.Children.Add(note);
        pane.Children.Add(OutlineTools(source, tools, note));
        pane.Children.Add(source);
        tools.Children.Add(Action("Save draft", () => SaveDraft(source.Text ?? "")));
        tools.Children.Add(restore);
        tools.Children.Add(discard);
        tools.Children.Add(Action("Import file…", async () =>
        {
            if (TopLevel.GetTopLevel(source) is not Window owner) return;
            using var chosen = await PickWorkspaceFile(owner, "Import YAML", null);
            if (chosen == null) return;
            await using var file = await chosen.Read();
            source.Text = await KubernetesWindow.ReadText(file, lifetime.Token);
        }));
        tools.Children.Add(Action("Validate", async () =>
        {
            try
            {
                var docs = await client.Call("validate", new() { ["text"] = source.Text }, lifetime.Token);
                note.Text = string.Join(" · ", docs.Items().Select(doc => doc.Str("kind") + "/" + doc["metadata"].Str("name")));
            }
            catch (InvalidDataException) { note.Text = "Invalid manifest. Check YAML syntax, API version, kind and name."; }
        }));
        tools.Children.Add(Action("Format", async () =>
        {
            string? unchanged = source.Text;
            var formatted = await client.Call("format", new() { ["text"] = unchanged, ["mask"] = false }, lifetime.Token);
            if (source.Text == unchanged && formatted != null) source.Text = formatted.GetValue<string>();
        }));

        if (await ReviewDialog(operation == "apply" ? "Apply YAML" : "Edit YAML", pane, "Review changes…", true))
        {
            // Use exactly the text just reviewed. Never issue the write if the draft changes.
            var draft = initial.Copy();
            draft["manifest"] = source.Text;
            draft["dryRun"] = true;
            try
            {
                var review = ClusterChanges.Review(operation, draft, await client.Call(operation, draft, lifetime.Token));
                if (review.Conflicts.Count != 0)
                {
                    if (!await Confirm("Override conflicting field ownership?", review.Summary +
                        "\nThe server will preview again before you apply.")) return;
                    draft = review.Request;
                    draft["dryRun"] = true;
                    draft["forceTargets"] = review.Conflicts;
                    review = ClusterChanges.Review(operation, draft, await client.Call(operation, draft, lifetime.Token));
                    if (review.Conflicts.Count != 0) throw new InvalidDataException("Conflicts remain. Review the manifest again.");
                }
                var preview = ChangeField("Server dry-run", review.Summary);
                preview.AcceptsReturn = preview.IsReadOnly = true;
                preview.TextWrapping = TextWrapping.Wrap;
                if (!await ReviewDialog("Review server changes", preview, "Apply", true)) return;
                if (source.Text != review.Request.Str("manifest"))
                    throw new InvalidDataException("The editor contents changed. Review the YAML again.");
                await SendChange(operation, review.Request, "Apply YAML", review.Names);
                if (stored != null && stored.Str("text") == source.Text)
                {
                    try { await SaveDraft(null); }
                    catch (Exception) { Status("Changes accepted. The local draft could not be cleared.", true); }
                }
                return;
            }
            finally { source.Text = ""; }
        }
        else source.Text = "";
    }

    private async Task CleanupDebugPods()
    {
        if (Preferences["debugPods"] is not JsonArray { Count: > 0 } pods)
        {
            Status("No temporary debug pods are tracked in this workspace.");
            return;
        }
        var tracked = pods.OfType<JsonObject>().ToArray();
        var select = new ComboBox { ItemsSource = tracked.Select(ClusterChanges.Label).ToArray(), SelectedIndex = 0 };
        if (!await ReviewDialog("Review a temporary debug pod", select, "Review")) return;
        var target = tracked[select.SelectedIndex];
        var resource = await client.Call("get", target, lifetime.Token) as JsonObject;
        if (resource == null || resource["metadata"].Str("uid") != target.Str("uid") ||
            resource["metadata"]?["labels"].Str("app.kubernetes.io/managed-by") != "boostssh")
            throw new InvalidDataException("This pod has been replaced or no longer belongs to this workspace.");
        if (await DeleteResource(target, resource, false))
        {
            pods.Remove(target);
            await SavePreferences();
        }
    }

    private async Task RequireDebugAccess(bool node, string ns, string pod)
    {
        // Match the engine's Create/UpdateEphemeralContainers and attach verbs.
        // The server still checks each call, including admission policies.
        async Task Check(string verb, string subresource)
        {
            var access = new JsonObject
            {
                ["group"] = "", ["version"] = "v1", ["namespace"] = ns, ["resource"] = "pods",
                ["name"] = node ? "" : pod, ["action"] = verb, ["subresource"] = subresource
            };
            var answer = await client.Call("access", access, lifetime.Token);
            if (answer?["status"]?["allowed"]?.GetValue<bool>() != true)
                throw new InvalidDataException($"Cannot confirm permission to {verb} pods{(subresource == "" ? "" : "/" + subresource)} in {ns}.");
        }

        if (node) await Check("create", "");
        else await Check("update", "ephemeralcontainers");
        await Check("create", "attach");
    }

    private async Task StartDebug(JsonObject target, JsonObject resource)
    {
        var bound = ClusterChanges.Target(target, resource);
        bool node = target.Str("resource") == "nodes";
        var preset = new ComboBox
        {
            ItemsSource = new[] { "Netshoot", "Debian Trixie", "BusyBox", "Custom" }, SelectedIndex = node ? 2 : 0
        };
        AutomationProperties.SetAutomationId(preset, "Kube.DebugPreset");
        AutomationProperties.SetName(preset, "Troubleshooting image");
        var image = ChangeField("Debug image", ClusterChanges.DebugImage(preset.SelectedIndex));
        AutomationProperties.SetAutomationId(image, "Kube.DebugImage");
        preset.SelectionChanged += (_, _) => image.Text = ClusterChanges.DebugImage(preset.SelectedIndex);
        var nsBox = ChangeField("Debug pod namespace", Namespace);
        AutomationProperties.SetAutomationId(nsBox, "Kube.DebugNamespace");
        var container = new ComboBox { ItemsSource = resource["spec"]?["containers"].Items().Select(c => c.Str("name")).ToArray() ?? [] };
        if (container.ItemCount > 0) container.SelectedIndex = 0;
        AutomationProperties.SetName(container, "Target container");
        var profile = new ComboBox
        {
            ItemsSource = new[] { "Sysadmin (privileged)", "General", "Netadmin", "Baseline", "Restricted (non-root)" },
            SelectedIndex = node ? 1 : 0
        };
        AutomationProperties.SetName(profile, "Debug profile");
        AutomationProperties.SetAutomationId(profile, "Kube.DebugProfile");
        var help = ChangeLabel(ClusterChanges.DebugProfile(profile.SelectedIndex, node).Help);
        profile.SelectionChanged += (_, _) => help.Text = ClusterChanges.DebugProfile(profile.SelectedIndex, node).Help;
        string impact = node ? "Creates a temporary diagnostic pod. Remove it when finished." :
            "The ephemeral container stays in this pod until the pod is removed.";
        var fields = new StackPanel
        {
            Spacing = 8, Children =
            {
                ChangeLabel(ClusterChanges.Label(bound)),
                ChangeLabel("Troubleshooting image"), preset,
                ChangeLabel("Image reference (use an approved tag or digest)"), image,
                ChangeLabel(node ? "Namespace" : "Target container"), node ? nsBox : container,
                ChangeLabel("Debug profile"), profile, help, ChangeLabel(impact)
            }
        };
        if (!await ReviewDialog("Set up a debug session", fields, "Review")) return;
        string reference = image.Text?.Trim() ?? "";
        if (reference.Length == 0 || reference.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new InvalidDataException("Choose an image reference without spaces.");
        string ns = node ? Query.Identifier(nsBox.Text?.Trim() ?? "") : bound.Str("namespace");
        var selected = ClusterChanges.DebugProfile(profile.SelectedIndex, node);
        var chosenContainer = node ? "debugger" : container.SelectedItem as string;
        if (string.IsNullOrEmpty(chosenContainer)) throw new InvalidDataException("Select a target container.");
        string review = $"{ClusterChanges.Label(bound)}\nNamespace  {ns}\nContainer  {chosenContainer}\nImage  {reference}\n" +
            $"Profile  {profile.SelectedItem}\n\n{selected.Help}\n\n{impact}\nCluster security policies still apply.";
        if (!await ReviewDialog(selected.Elevated ? "Review elevated debug access" : "Review debug session",
            ChangeLabel(review), selected.Elevated ? "Start with elevated access" : "Start")) return;
        await RequireDebugAccess(node, ns, bound.Str("name"));
        var args = new JsonObject
        {
            [node ? "node" : "pod"] = bound.Str("name"),
            ["namespace"] = ns, ["uid"] = bound.Str("uid"), ["image"] = reference, ["profile"] = selected.Id
        };
        if (!node) args["container"] = chosenContainer;
        var result = await SendChange("debug", args, "Debug", ClusterChanges.Label(bound));
        var chosen = result is JsonObject debug ? ClusterChanges.DebugContainer(args, resource, debug) : null;
        if (chosen == null)
        {
            Status("Debug request accepted. Refresh the pod list to verify the new container before attaching.", true);
            return;
        }
        var debugTarget = chosen.Target();
        if (node)
        {
            var pods = Preferences["debugPods"] as JsonArray;
            if (pods == null) Preferences["debugPods"] = pods = [];
            pods.Add(debugTarget);
            await SavePreferences();
        }
        Status($"Debug started · {chosen.Pod} / {chosen.Name}. Attach when the container is ready.");
        if (await Confirm("Attach to the debug session?", $"{chosen.Namespace}/{chosen.Pod} · {chosen.Name}"))
        {
            var latest = await client.Call("get", debugTarget, lifetime.Token);
            var ready = latest == null ? null : PodContainer.From(latest).FirstOrDefault(p => p.Uid == chosen.Uid && p.Name == chosen.Name);
            if (ready != null) await OpenTerminal(ready, true);
            else Status("The debug container changed. Review the pod before attaching.", true);
        }
    }
}
