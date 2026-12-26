using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using BoostSSH.Sync;
using static BoostSSH.Ui;

namespace BoostSSH;

internal enum ProfileSection { Connection, Group, LocalForwards }

internal sealed partial class Launcher
{
    private static string RouteDetail(SyncedConnection profile, IReadOnlyList<SyncedConnection> connections)
    {
        var address = ConnectionAddress.Format(profile.Protocol, profile.Username, profile.Host, profile.Port);
        if (profile.ViaId == null) return address;
        try
        {
            var route = App.Route(profile, connections);
            return address + " · via " + string.Join(" → ", route.Select(hop =>
                $"{hop.DisplayName()} ({ConnectionAddress.Format(hop.Protocol, hop.Username, hop.Host, hop.Port)})"));
        }
        catch (InvalidOperationException)
        {
            // An unavailable hop must not prevent opening the editor to repair the route.
            return address + " · Jump route unavailable";
        }
    }

    // Both settings belong to a saved connection. Open the same draft used by
    // Edit so validation, conflict detection and explicit Save remain identical.
    private async void ManageProfiles(ProfileSection section)
    {
        bool ports = section == ProfileSection.LocalForwards;
        var dialog = Panel(Strings.Get(ports ? "Port forwards" : "Groups"), out var body, 560);
        var heading = Section(ports ? "SSH connections" : "Connections by group");
        var profiles = new ListBox { MaxHeight = 285 }.Id("ManageProfiles");
        AutomationProperties.SetLabeledBy(profiles, heading);
        var hint = Label("", 13).Id("ManageHint");
        hint.Classes.Add("muted");
        SyncedConnection? Current() => (profiles.SelectedItem as ListBoxItem)?.Tag as SyncedConnection;
        async void EditProfile(bool create)
        {
            var profile = create ? null : Current();
            if (!create && profile == null) return;
            try
            {
                await Editors.Profile(dialog, Account, profile, section: create ? ProfileSection.Connection : section);
            }
            catch (Exception e) { await Warn(dialog, e.Message); }
        }
        var change = Action(ports ? "Edit forwards…" : "Change group…", "ManageEdit", () => EditProfile(false), true);
        var add = Action(Strings.Get("New connection…"), "ManageNew", () => EditProfile(true), true);
        var close = Action(Strings.Get("Close"), "Close", dialog.Close);
        close.IsCancel = true;

        void Reload()
        {
            string? selected = Current()?.Id ?? Selected?.Id;
            var state = Account.State;
            var connections = state.Connections;
            var groups = state.Groups.ToDictionary(g => g.Id, g => g.Name);
            var blocked = state.BlockedConnections;
            var rules = state.Forwards.Where(f => f.Mode == 0).ToLookup(f => f.ConnectionId);
            string? Group(SyncedConnection p) => groups.GetValueOrDefault(p.GroupId ?? "");
            profiles.Items.Clear();
            foreach (var p in connections.Where(p => !ports || p.Protocol == "ssh")
                .OrderByDescending(p => ports && rules.Contains(p.Id))
                .ThenBy(Group, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(p => p.DisplayName(), StringComparer.CurrentCultureIgnoreCase))
            {
                string? group = Group(p);
                string prefix = group != null ? group + " / " : ports ? "" : "Ungrouped / ";
                string title = prefix + p.DisplayName();
                string? summary = ports ? rules[p.Id].Count() switch
                {
                    0 => "No forwards", 1 => "1 forward", int count => $"{count} forwards"
                } : null;
                var row = ConnectionRow(p, title, RouteDetail(p, connections), blocked.Contains(p.Id), profiles, summary);
                profiles.Items.Add(row);
                if (p.Id == selected) profiles.SelectedItem = row;
            }
            bool any = profiles.ItemCount > 0;
            profiles.IsVisible = change.IsVisible = any;
            add.IsVisible = !any;
            if (any && profiles.SelectedItem == null) profiles.SelectedIndex = 0;
            if (any) profiles.ScrollIntoView(profiles.SelectedIndex);
            hint.Text = !any
                ? ports ? "Save an SSH connection first to set up local port forwards." : "Save a connection first to assign it to a group."
                : ports ? "Choose a connection to edit its local forwards. Save the connection to keep your changes."
                : "Enter a group name to create or join a group. Clear the Group field to leave it.";
        }
        profiles.DoubleTapped += (_, _) => EditProfile(false);
        profiles.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            EditProfile(false);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        body.Children.Add(heading);
        body.Children.Add(hint);
        body.Children.Add(profiles);
        body.Children.Add(Actions(change, add, close));
        Reload();
        Account.Changed += Reload;
        dialog.Closed += (_, _) => Account.Changed -= Reload;
        dialog.Opened += (_, _) =>
        {
            if (add.IsVisible) add.Focus();
            else profiles.Focus();
        };
        await dialog.ShowDialog(this);
    }
}
