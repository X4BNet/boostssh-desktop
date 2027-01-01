using BoostSSH.Transport;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using static BoostSSH.Ui;

namespace BoostSSH;

internal static class FileActions
{
    internal static string Join(string path, string name)
    {
        if (name.Length == 0 || name.Contains('/') || name.Contains('\0') || name is "." or "..")
            throw new InvalidDataException("Invalid file name.");
        return path.TrimEnd('/') + "/" + name;
    }

    public static async void Browse(Session session, Func<string?, Task<string?>>? selectLocal = null)
    {
        var dialog = Panel("Remote files · " + session.Name, out var body, 580, resizable: true);
        var path = Field("Directory", "RemotePath", session.View.Snapshot?.WorkingDirectory ?? ".");
        path.FlowDirection = FlowDirection.LeftToRight;
        var list = new ListBox { Height = 290 }.Id("RemoteFiles");
        AutomationProperties.SetName(list, "Remote files and folders");
        var row = new FuncDataTemplate<SshFileEntry>((entry, _) =>
        {
            if (entry == null) return null;
            var name = Label(entry.Name + (entry.IsDirectory ? "/" : ""), 14, entry.IsDirectory);
            if (entry.IsDirectory || entry.Size is not long size) return name;
            var bytes = Label($"{size:N0} B", 13);
            bytes.Classes.Add("muted");
            return Across(name, bytes);
        });
        var status = Label("", 13).Id("RemoteStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        string directory = path.Text!;
        // A suggested name requests a download destination. Uploads select an existing file.
        async Task<string?> Pick(string? suggestedName)
        {
            if (selectLocal != null) return await selectLocal(suggestedName);
            if (suggestedName == null)
            {
                var picked = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Upload a new file" });
                return picked.FirstOrDefault()?.TryGetLocalPath();
            }
            var dest = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                { Title = "Download to a new file", SuggestedFileName = suggestedName });
            return dest?.TryGetLocalPath();
        }
        async Task Run(Func<Task> action)
        {
            body.IsEnabled = false;
            status.Classes.Set("danger", false);
            status.Text = "Working…";
            try { await action(); }
            catch (Exception e) { status.Classes.Add("danger"); status.Text = e.Message; }
            finally { body.IsEnabled = true; }
        }
        async Task Load(string target)
        {
            var result = await session.Call(new(Op.Files, Text: target));
            var entries = JsonSerializer.Deserialize<SshFileEntry[]>(result.Data!)!;
            directory = target;
            path.Text = target;
            list.Items.Clear();
            foreach (var f in entries.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name))
            {
                if (f.Name is "." or "..") continue;
                var item = new ListBoxItem
                {
                    Content = f, ContentTemplate = row, HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                AutomationProperties.SetName(item, f.Name + (f.IsDirectory ? "/" : f.Size is long size ? $", {size:N0} B" : ""));
                list.Items.Add(item);
            }
            status.Text = $"{list.Items.Count} items";
        }
        async Task Open()
        {
            if (list.SelectedItem is not ListBoxItem { Content: SshFileEntry f }) { status.Text = "Select a file or folder."; return; }
            string remote = Join(directory, f.Name);
            if (f.IsDirectory) { await Load(remote); return; }
            if (await Pick(Path.GetFileName(f.Name)) is not string local) { status.Text = ""; return; }
            var packet = await session.Call(new(Op.Download, Data: JsonSerializer.SerializeToUtf8Bytes(new FileTransfer(local, remote))));
            status.Text = packet.Text;
        }
        async Task Upload()
        {
            if (await Pick(null) is not { } local) { status.Text = ""; return; }
            string remote = Join(directory, Path.GetFileName(local));
            if (await Choose(dialog, "Confirm upload", $"Upload to {remote}?", "Upload", "Cancel") != "Upload")
            {
                status.Text = "";
                return;
            }
            await session.Call(new(Op.Upload, Data: JsonSerializer.SerializeToUtf8Bytes(new FileTransfer(local, remote))));
            await Load(directory);
        }
        var caption = Section("Directory");
        AutomationProperties.SetLabeledBy(path, caption);
        void Go() => _ = Run(() => Load(string.IsNullOrEmpty(path.Text) ? "." : path.Text));
        body.Children.Add(caption);
        body.Children.Add(Across(path, Row(Action("Go", "Browse", Go),
            Action("Up", "Up", () => _ = Run(() => Load(directory.TrimEnd('/') + "/.."))))));
        body.Children.Add(list);
        body.Children.Add(status);
        var close = Action(Strings.Get("Close"), "Close", dialog.Close);
        close.IsCancel = true;
        body.Children.Add(Actions(Action("Open or download", "Download", () => _ = Run(Open), true),
            Action("Upload…", "Upload", () => _ = Run(Upload)), close));
        path.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Go();
        };
        list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            _ = Run(Open);
        };
        list.DoubleTapped += (_, _) => _ = Run(Open);
        dialog.Opened += (_, _) => _ = Run(() => Load(directory));
        await dialog.ShowDialog(session.Window);
    }

    public static async void Forward(Session session)
    {
        var dialog = Panel("Local forwards · " + session.Name, out var body);
        var local = Field("Local port (0 for automatic)", "LocalPort", "0");
        var dest = Field("Destination host:port", "Destination");
        local.FlowDirection = dest.FlowDirection = FlowDirection.LeftToRight;
        var list = new ListBox { Height = 125 }.Id("ForwardList");
        var status = Label("", 13).Id("ForwardStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var stop = Action("Stop", "StopForward", () =>
        {
            if (list.SelectedItem is int port) _ = Run(new(Op.StopForward, A: port));
        });
        stop.IsEnabled = false;
        list.SelectionChanged += (_, _) => stop.IsEnabled = list.SelectedItem is int;
        var close = Action(Strings.Get("Close"), "Close", dialog.Close);
        close.IsCancel = true;
        async Task Run(Packet? request)
        {
            status.Classes.Set("danger", false);
            body.IsEnabled = false;
            try
            {
                if (request != null) status.Text = (await session.Call(request)).Text;
                list.ItemsSource = JsonSerializer.Deserialize<int[]>((await session.Call(new(Op.ListForwards))).Data!);
            }
            catch (Exception e) { status.Classes.Add("danger"); status.Text = e.Message; }
            finally { body.IsEnabled = true; }
        }
        var active = Section("Active local ports");
        AutomationProperties.SetLabeledBy(list, active);
        var note = Label("Listeners on 127.0.0.1 stay open with this SSH connection.", 13);
        note.Classes.Add("muted");
        var hint = Label("Use 0 to choose a free local port automatically.", 13);
        hint.Classes.Add("muted");
        AutomationProperties.SetHelpText(local, hint.Text!);
        body.Children.Add(Across(active, stop));
        body.Children.Add(list);
        body.Children.Add(note);
        body.Children.Add(Section("New forward"));
        body.Children.Add(Editors.Labeled("Local port", local));
        body.Children.Add(hint);
        body.Children.Add(Editors.Labeled("Destination", dest));
        body.Children.Add(status);
        body.Children.Add(Actions(Action("Start", "StartForward", async () =>
        {
            try
            {
                if (!int.TryParse(local.Text, out var port) || port is < 0 or > 65535) throw new FormatException("Invalid local port.");
                var ep = Endpoint.ParseForward(dest.Text ?? "");
                await Run(new(Op.Forward, Text: ep.Host, A: port, B: ep.Port));
            }
            catch (Exception e)
            {
                status.Classes.Set("danger", true);
                status.Text = e.Message;
                if (!int.TryParse(local.Text, out var n) || n is < 0 or > 65535) local.Focus();
                else dest.Focus();
            }
        }, true), close));
        dialog.Opened += (_, _) => _ = Run(null);
        await dialog.ShowDialog(session.Window);
    }
}
