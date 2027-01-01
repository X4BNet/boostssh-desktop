using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using BoostSSH.Sync;
using static BoostSSH.Ui;

namespace BoostSSH;

/// <summary>Keep port edits in the connection draft. Only a reviewed copy of the
/// endpoints goes to the worker, never a reference to the mutable vault.</summary>
internal sealed class SavedForwards
{
    private readonly List<SyncedForward> original;
    private readonly List<SyncedForward> draft;

    public SavedForwards(SyncState state, string? connection)
    {
        original = state.Forwards.Where(f => f.ConnectionId == connection && f.Mode == 0).ToList();
        draft = [.. original];
    }

    public void Apply(SyncState state, string connection, bool duplicate)
    {
        if (duplicate)
        {
            foreach (var rule in draft)
                state.Upsert(rule with { ConnectionId = connection, Id = Guid.NewGuid().ToString() });
            return;
        }
        if (draft.SequenceEqual(original)) return;

        // Diff by value for updates and by ID for removals. A sync may have
        // changed other rules, so leave those in the current vault untouched.
        var writes = draft.Except(original).ToArray();
        var removals = original.ExceptBy(draft.Select(f => f.Id), f => f.Id).ToArray();
        var touched = writes.Concat(removals).Select(f => f.Id).ToHashSet();
        var latest = state.Forwards.Where(f => f.ConnectionId == connection && f.Mode == 0).ToList();
        bool Touched(SyncedForward f) => touched.Contains(f.Id);
        if (!original.Where(Touched).ToHashSet().SetEquals(latest.Where(Touched)))
            throw new InvalidOperationException("The local forwards you edited changed or were removed. Review the latest ports before saving.");

        // A draft may reuse a port that it releases in this same save.
        var occupied = latest.Where(f => !Touched(f)).Select(f => f.LocalPort).ToHashSet();
        foreach (var rule in writes)
            if (!occupied.Add(rule.LocalPort))
                throw new InvalidOperationException($"This connection already uses local port {rule.LocalPort}. Choose a different local port.");

        foreach (var rule in removals) state.DeleteForward(rule.Id);
        foreach (var rule in writes) state.Upsert(rule with { ConnectionId = connection });
    }

    private static string Describe(SyncedForward entry) =>
        $"{entry.Name}  ·  127.0.0.1:{entry.LocalPort} → {new Endpoint("", entry.Host, entry.RemotePort)}";

    public static async Task<ForwardTarget[]?> Review(Window owner, SyncedConnection profile, SyncState source,
        CancellationToken ct = default)
    {
        var saved = source.Forwards.Where(f => f.ConnectionId == profile.Id && f.Mode == 0).ToArray();
        if (saved.Length == 0 || profile.Protocol != "ssh") return [];
        var dialog = Panel("Local forwards · " + profile.DisplayName(), out var body, 535);
        body.Children.Add(Section("Ports to open after sign-in"));
        var hint = Label("These ports open on this PC and close when this connection ends.", 13);
        hint.Classes.Add("muted");
        body.Children.Add(hint);
        var checks = saved.Select(f => Check(Describe(f), "Use-" + f.Id, f.AutoStart)).ToArray();
        foreach (var item in checks) body.Children.Add(item);
        var cancel = Action(Strings.Get("Cancel"), "Cancel", dialog.Close);
        cancel.IsCancel = true;
        body.Children.Add(Actions(Action(Strings.Get("Connect"), "OpenPorts", () =>
            dialog.Close(saved.Where((_, i) => checks[i].IsChecked == true)
                .Select(f => new ForwardTarget(f.LocalPort, f.Host, f.RemotePort)).ToArray()), true), cancel));
        return await ShowModal<ForwardTarget[]?>(dialog, owner, ct);
    }

    public async void Edit(Window owner)
    {
        var dialog = Panel("Saved local forwards", out var body, 520);
        var list = new ListBox { Height = 125 }.Id("PortRules");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        var rules = Section("Local forwards");
        AutomationProperties.SetLabeledBy(list, rules);
        var editor = Section("New forward");
        var name = Field(Strings.Get("Name"), "PortLabel");
        var local = Field("Local port", "PortNumber");
        var destination = Field("Destination host:port", "PortDestination");
        local.FlowDirection = destination.FlowDirection = FlowDirection.LeftToRight;
        var start = Check("Select on connect", "AutoStart", false);
        var error = Label("", 13);
        error.Classes.Add("danger");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        (string, string, string, bool) Fields() =>
            (name.Text ?? "", local.Text ?? "", destination.Text ?? "", start.IsChecked == true);
        var unchanged = Fields();
        int editing = -1;
        Button apply = null!, remove = null!;
        apply = Action(Strings.Get("Add"), "ApplyPort", () => Save(), true);
        remove = Action(Strings.Get("Remove"), "DeletePort", () =>
        {
            if (editing < 0) return;
            draft.RemoveAt(editing);
            Reload();
        });
        remove.Classes.Add("danger");
        void ShowSelection()
        {
            editing = list.SelectedIndex;
            var selected = editing >= 0 ? draft[editing] : null;
            name.Text = selected?.Name;
            local.Text = selected?.LocalPort.ToString();
            destination.Text = selected == null ? "" : new Endpoint("", selected.Host, selected.RemotePort).ToString();
            start.IsChecked = selected?.AutoStart ?? false;
            unchanged = Fields();
            editor.Text = selected == null ? "New forward" : "Edit forward";
            apply.Content = selected == null ? Strings.Get("Add") : Strings.Get("Update");
            remove.IsEnabled = selected != null;
            error.IsVisible = false;
        }
        void Reload()
        {
            editing = -1;
            list.SelectedIndex = -1;
            list.ItemsSource = draft.Select(Describe).ToArray();
            ShowSelection();
        }
        bool Save()
        {
            TextBox field = name;
            try
            {
                int index = editing;
                var label = name.Text?.Trim();
                if (string.IsNullOrEmpty(label)) throw new FormatException("Enter a name for this forward.");
                field = local;
                if (!int.TryParse(local.Text, out int port) || port is < 1 or > 65535)
                    throw new FormatException("Enter a local port from 1 to 65535.");
                if (draft.Where((_, i) => i != index).Any(f => f.LocalPort == port))
                    throw new FormatException("This connection already uses that local port.");
                field = destination;
                var ep = Endpoint.ParseForward(destination.Text ?? "");
                var entry = index >= 0 ? draft[index] : new SyncedForward(Guid.NewGuid().ToString(), "", "", "", 0, 0);
                entry = entry with { Name = label, LocalPort = port, Host = ep.Host, RemotePort = ep.Port,
                    AutoStart = start.IsChecked == true };
                if (index >= 0) draft[index] = entry;
                else draft.Add(entry);
                Reload();
                return true;
            }
            catch (FormatException ex)
            {
                error.Text = ex.Message;
                error.IsVisible = true;
                field.Focus();
                return false;
            }
        }
        var note = Label("Save the connection to keep changes. Only local forwards are shown.", 13);
        note.Classes.Add("muted");
        var add = Action(Strings.Get("New"), "NewPort", () => { list.SelectedIndex = -1; name.Focus(); });
        var done = Action(Strings.Get("Done"), "Done", dialog.Close);
        done.IsCancel = true;
        bool prompting = false;
        void ReviewEdits(int? next)
        {
            if (prompting) return;
            prompting = true;
            Dispatcher.UIThread.Post(async () =>
            {
                if (!dialog.IsVisible) return;
                bool adding = editing < 0;
                string action = adding ? "Add" : "Update";
                string question = next != null ? $"{action} this forward before switching?"
                    : adding ? "Add this forward to the connection before closing?"
                    : "Update this forward before closing?";
                var result = await Choose(dialog, "Unapplied forward", question, action, "Discard", "Cancel");
                prompting = false;
                if (!dialog.IsVisible) return;
                if (result == "Discard") unchanged = Fields();
                else if (result != action || !Save()) return;
                if (next is int index) list.SelectedIndex = index;
                else dialog.Close();
            });
        }
        dialog.Closing += (_, e) =>
        {
            if (e.CloseReason is not (WindowCloseReason.WindowClosing or WindowCloseReason.Undefined) ||
                Fields() == unchanged) return;
            e.Cancel = true;
            ReviewEdits(null);
        };
        body.Children.Add(Across(rules, Row(add, remove)));
        body.Children.Add(list);
        body.Children.Add(note);
        body.Children.Add(editor);
        body.Children.Add(Editors.Labeled(Strings.Get("Name"), name));
        body.Children.Add(Editors.Labeled("Local port", local));
        body.Children.Add(Editors.Labeled("Destination", destination));
        body.Children.Add(start);
        body.Children.Add(error.Id("PortError"));
        body.Children.Add(Actions(apply, done));
        list.SelectionChanged += (_, _) =>
        {
            int next = list.SelectedIndex;
            if (next == editing) return;
            if (Fields() == unchanged) { ShowSelection(); return; }

            // Keep the form bound to its original rule until the edit is resolved.
            list.SelectedIndex = editing;
            ReviewEdits(next);
        };
        Reload();
        dialog.Opened += (_, _) => name.Focus();
        await dialog.ShowDialog(owner);
    }
}
