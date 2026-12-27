using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private async Task BulkChanges(JsonObject target, bool restart)
    {
        var args = new JsonObject { ["summary"] = true };
        foreach (var key in new[] { "group", "version", "resource", "namespace" }) args[key] = target.Str(key);
        var rows = new List<(CheckBox Check, JsonObject Item, JsonObject Reference)>();
        var list = new StackPanel { Spacing = 4 };
        var kind = new ResourceType(target.Str("group"), target.Str("version"), target.Str("resource"), "",
            target.Str("namespace") != "");
        string next = "";
        var pages = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            if (!pages.Add(next) || pages.Count > 2000)
                throw new InvalidDataException("The server did not finish listing resources. Refresh the list and try again.");
            args["continue"] = next;
            var result = await client.Call("list", args, lifetime.Token);
            foreach (var obj in result.Items().OfType<JsonObject>())
            {
                if (rows.Count == 2000) break;
                var reference = WorkspaceResources.Target(kind, obj);
                var check = new CheckBox { Content = ClusterChanges.Label(reference) };
                rows.Add((check, obj, reference));
                list.Children.Add(check);
            }
            next = result?["metadata"].Str("continue") ?? "";
        }
        while (next.Length != 0 && rows.Count < 2000);

        if (rows.Count == 0) throw new InvalidDataException("No resources are available.");
        var mode = new ComboBox { ItemsSource = restart ? new[] { "Restart", "Delete" } : new[] { "Delete" }, SelectedIndex = 0 };
        var body = new StackPanel
        {
            Spacing = 8, Children =
            {
                ChangeLabel($"Select up to 50 {target.Str("resource")} from this list. No changes are made until confirmed."),
                mode, new ScrollViewer { Content = list, MaxHeight = 340 }
            }
        };
        if (!await ReviewDialog("Bulk actions", body, "Review")) return;
        bool deleting = mode.SelectedItem as string == "Delete";
        var selected = rows.Where(r => r.Check.IsChecked == true).ToArray();
        if (selected.Length is < 1 or > 50) throw new InvalidDataException("Choose between 1 and 50 resources.");
        var requests = new List<JsonObject>();
        foreach (var (_, item, reference) in selected)
        {
            var command = deleting ? ClusterChanges.Delete(reference, item, false)
                : ClusterChanges.Operation(reference, item, "restart");
            if (deleting)
            {
                var preview = await client.Call("delete", command, lifetime.Token);
                if (preview.Str("result") != "Deletion check passed")
                    throw new InvalidDataException("A server dry-run was unavailable. Review deletions individually.");
                command["dryRun"] = false;
            }
            requests.Add(command);
        }
        string action = deleting ? "Delete" : "Restart";
        if (!await Confirm($"{action} {requests.Count} resources?", string.Join("\n", requests.Select(ClusterChanges.Label)) +
            "\n\nChanges run in order and stop at the first failure. Earlier changes remain in effect.")) return;
        foreach (var request in requests)
            await SendChange(deleting ? "delete" : "operation", request, action, ClusterChanges.Label(request));
        Status($"{action} accepted for {requests.Count} resources.");
    }

    private async Task FollowRollout(JsonObject target)
    {
        var status = ChangeLabel("Checking rollout…");
        var stop = new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var content = new StackPanel { Margin = new Thickness(16), Spacing = 10,
            Children = { Heading(ClusterChanges.Label(target)), status, stop } };
        var window = new Window { Title = "Rollout status", Width = 450, Height = 240, Content = content,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false, CanMaximize = false };
        stop.Click += (_, _) => window.Close();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        window.Closed += (_, _) => cancel.Cancel();
        window.Show(this);
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                var latest = await client.Call("get", target, cancel.Token);
                if (latest == null || latest["metadata"].Str("uid") != target.Str("uid"))
                    throw new InvalidDataException("The workload was replaced. Reopen its details.");
                var state = ClusterChanges.Rollout(latest);
                status.Text = state.Text;
                if (state.Complete) break;
                await Task.Delay(TimeSpan.FromSeconds(3), cancel.Token);
            }
            if (window.IsVisible)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => done.TrySetResult();
                await done.Task.WaitAsync(cancel.Token);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        finally { if (window.IsVisible) window.Close(); }
    }
}
