using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using System.Text;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private sealed record RemoteEntry(string Path, bool Directory)
    {
        internal string Name => Path[(Path.LastIndexOf('/') + 1)..];
        public override string ToString() => Name + (Directory ? "/" : "");
    }

    internal static string ContainerPath(string directory, string name)
    {
        if (!directory.StartsWith('/') || name is "" or "." or ".." || name.Contains('/') || name.Any(char.IsControl))
            throw new InvalidDataException("Enter a file or folder name without a slash.");
        return directory.TrimEnd('/') + "/" + name;
    }

    private Task ContainerFiles(PodContainer container)
    {
        var tool = new PodTool(this, "Files · " + container);
        var path = new TextBox { Text = "/", MinWidth = 240, PlaceholderText = "Absolute folder path" };
        AutomationProperties.SetName(path, "Container folder");
        var list = new ListBox();
        AutomationProperties.SetName(list, "Files in container");
        var editor = PodTool.Output();
        editor.IsReadOnly = false;
        editor.AcceptsTab = true;
        editor.IsEnabled = false;
        editor.PlaceholderText = "Open a UTF-8 file to edit";
        var name = new TextBox { PlaceholderText = "New name", MinWidth = 180 };
        var current = new TextBlock { Text = "No file open", TextTrimming = TextTrimming.CharacterEllipsis };
        string directory = "/", editing = "", original = "", originalText = "";
        CancellationTokenSource? active = null;
        var cancel = tool.Button("Cancel", () => { active?.Cancel(); return Task.CompletedTask; });
        cancel.IsEnabled = false;
        var actions = new List<Button>();
        Task<bool> Review(string title, string details) =>
            Alert(tool.OwnerWindow, title, $"{profile.Name}  ·  {profile.Context}\n\n{details}", true);
        Button OperationButton(string label, Func<CancellationToken, Task> operation)
        {
            var button = tool.Button(label, async () =>
            {
                if (active != null) return;
                using var running = active = CancellationTokenSource.CreateLinkedTokenSource(tool.Stop);
                foreach (var action in actions) action.IsEnabled = false;
                list.IsEnabled = editor.IsEnabled = path.IsEnabled = name.IsEnabled = false;
                cancel.IsEnabled = true;
                try
                {
                    tool.Report("Working…");
                    await operation(running.Token);
                }
                finally
                {
                    active = null;
                    cancel.IsEnabled = false;
                    foreach (var action in actions) action.IsEnabled = true;
                    list.IsEnabled = path.IsEnabled = name.IsEnabled = true;
                    editor.IsEnabled = editing.Length > 0;
                }
            });
            actions.Add(button);
            return button;
        }

        RemoteEntry Selected(bool file = false) => list.SelectedItem is RemoteEntry entry && (!file || !entry.Directory)
            ? entry : throw new InvalidDataException(file ? "Select a file." : "Select an entry.");
        string Target(string remote) => $"{container.Namespace}/{container} · " +
            new string(remote.TakeLast(256).Where(c => !char.IsControl(c)).ToArray());
        async Task<JsonNode?> Call(string action, string remote, CancellationToken token, string? destination = null, string? data = null)
        {
            await container.Check(client, token);
            var args = container.Args();
            args["action"] = action;
            args["path"] = remote;
            if (destination != null) args["destination"] = destination;
            if (data != null) args["data"] = data;
            var label = action switch
            {
                "write" => "Edit file", "mkdir" => "Create folder", "rename" => "Rename",
                "rmdir" => "Delete folder", "delete" => "Delete file", _ => "Browse files"
            };
            using var operation = TrackSession(tool, label, Target(remote), active!.Cancel);
            if (action is "read" or "list") return await client.Call("files", args, token);
            await TrackOperation(operation, container, token, async () =>
            {
                await client.Call("files", args, token);
                return "Complete";
            });
            return null;
        }
        async Task<string> ReadFile(string remote, CancellationToken token)
        {
            var result = await Call("read", remote, token);
            if (result is not JsonObject file || file["data"] is not JsonValue value ||
                !value.TryGetValue<string>(out var data))
                throw new InvalidDataException("The server did not return file contents.");
            return data;
        }
        async Task Load(string remote, CancellationToken token)
        {
            if (!remote.StartsWith('/') || remote.Any(char.IsControl)) throw new InvalidDataException("Enter an absolute folder path.");
            var response = await Call("list", remote, token);
            var entries = response.Items().Select(item => new RemoteEntry("/" + item.Str("path").TrimStart('/'), item.Str("type") == "d"))
                .OrderByDescending(entry => entry.Directory).ThenBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
            list.ItemsSource = entries;
            directory = path.Text = remote;
            tool.Report($"{entries.Length:N0} entries");
        }
        void CloseEditor()
        {
            editing = original = originalText = "";
            editor.Text = "";
            current.Text = "No file open";
        }
        var go = OperationButton("Go", ct => Load(path.Text ?? "", ct));
        var up = OperationButton("Up", ct =>
        {
            var clean = directory.TrimEnd('/');
            return Load(clean.LastIndexOf('/') is > 0 and var index ? clean[..index] : "/", ct);
        });
        var refresh = OperationButton("Refresh", ct => Load(directory, ct));
        var open = OperationButton("Open", async ct =>
        {
            var entry = Selected();
            if (entry.Directory) { await Load(entry.Path, ct); return; }
            if (editing.Length > 0 && editor.Text != originalText && !await Review("Discard unsaved edits?", editing)) return;
            var bytes = await ReadFile(entry.Path, ct);
            string text;
            try { text = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(bytes)); }
            catch (DecoderFallbackException) { throw new InvalidDataException("This file is not UTF-8. Use Download."); }
            if (text.Contains('\0')) throw new InvalidDataException("Use Download for binary files.");
            current.Text = editing = entry.Path;
            original = bytes;
            editor.Text = originalText = text;
            tool.Report("Opened for editing");
        });
        list.DoubleTapped += (_, _) => open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var save = OperationButton("Save changes", async ct =>
        {
            if (editing.Length == 0) throw new InvalidDataException("Open a file first.");
            var updated = Encoding.UTF8.GetBytes(editor.Text ?? "");
            if (updated.Length > 2 * 1024 * 1024) throw new InvalidDataException("Use Upload for files larger than 2 MiB.");
            if (!await Review("Replace file contents?", $"{container}\n{editing}\n{updated.Length:N0} bytes")) return;
            if (await ReadFile(editing, ct) != original)
                throw new InvalidDataException("This file has changed. Review the current file before saving.");
            string data = Convert.ToBase64String(updated);
            await Call("write", editing, ct, data: data);
            original = data;
            originalText = editor.Text ?? "";
            tool.Report("Changes saved");
        });
        save.Classes.Add("accent");
        var upload = OperationButton("Upload…", async ct =>
        {
            using var file = await PickWorkspaceFile(tool.OwnerWindow, "Upload a file", null);
            if (file == null) return;
            string target = ContainerPath(directory, file.Name);
            if (!await Review("Upload file?", $"{container}\n{target}\nAn existing file at this path will be replaced.")) return;
            await container.Check(client, ct);
            var args = container.Args();
            args["path"] = target;
            await using var local = await file.Read();
            await using var stream = client.Start("upload", args);
            using (var transfer = TrackSession(tool, "Upload", Target(target), active!.Cancel))
                await TrackOperation(transfer, container, ct, async () =>
                {
                    await ContainerTransfer.Send(stream, local, transfer.Progress, ct);
                    return "Complete";
                });
            await Load(directory, ct);
            tool.Report("Upload complete");
        });
        var download = OperationButton("Download…", async ct =>
        {
            var entry = Selected(true);
            using var file = await PickWorkspaceFile(tool.OwnerWindow, "Download a file", Path.GetFileName(entry.Name));
            if (file == null) return;
            if (file.Path is not { } local) throw new InvalidDataException("Select a local destination.");
            bool overwrite = File.Exists(local);
            await container.Check(client, ct);
            var args = container.Args();
            args["path"] = entry.Path;
            await using var stream = client.Start("download", args);
            using var transfer = TrackSession(tool, "Download", Target(entry.Path), active!.Cancel);
            await TrackOperation(transfer, container, ct, async () =>
            {
                await ContainerTransfer.Receive(stream, local, overwrite, transfer.Progress, ct);
                return "Complete";
            });
            tool.Report("Download complete");
        });
        var create = OperationButton("New folder", async ct =>
        {
            string target = ContainerPath(directory, name.Text ?? "");
            if (!await Review("Create folder?", $"{container}\n{target}")) return;
            await Call("mkdir", target, ct);
            name.Text = "";
            await Load(directory, ct);
        });
        var rename = OperationButton("Rename", async ct =>
        {
            var entry = Selected();
            string target = ContainerPath(directory, name.Text ?? "");
            if (!await Review("Rename this entry?", $"{container}\n{entry.Path}\n→ {target}")) return;
            await Call("rename", entry.Path, ct, target);
            if (editing == entry.Path) current.Text = editing = target;
            else if (entry.Directory && editing.StartsWith(entry.Path + "/", StringComparison.Ordinal))
                current.Text = editing = target + editing[entry.Path.Length..];
            name.Text = "";
            await Load(directory, ct);
        });
        var delete = OperationButton("Delete…", async ct =>
        {
            var entry = Selected();
            if (!await Review("Delete this entry?", $"{container}\n{entry.Path}\nThis cannot be undone.")) return;
            await Call(entry.Directory ? "rmdir" : "delete", entry.Path, ct);
            if (editing == entry.Path) CloseEditor();
            await Load(directory, ct);
        });
        delete.Classes.Add("danger");
        var editPanel = new DockPanel();
        DockPanel.SetDock(current, Dock.Top);
        editPanel.Children.Add(current);
        editPanel.Children.Add(editor);
        Grid.SetColumn(editPanel, 1);
        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*"), ColumnSpacing = 8, Children = { list, editPanel } };
        tool.Display(split, PodTool.Row(path, go, up, refresh, cancel), PodTool.Row(open, upload, download, save),
            PodTool.Row(name, create, rename, delete));
        go.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return Task.CompletedTask;
    }
}
