using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using BoostSSH.Sync;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class Launcher
{
    private async void Teams()
    {
        if (!Account.State.IsLinked) { await Warn(this, "Use Sync to connect your personal Drive vault first."); return; }
        var dialog = Panel("Shared collections", out var body, 535);
        var collections = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch }.Id("Collection");
        var sessions = new ListBox { Height = 148 }.Id("SharedConnections");
        AutomationProperties.SetName(sessions, Strings.Get("Shared connections"));
        var empty = Label("Create or join a collection to see shared connections.", 13);
        empty.Classes.Add("muted");
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.IsHitTestVisible = false;
        const string accessHint = "Opening a shared collection requires additional Google Drive access. Use the same Google account.";
        var status = Label(accessHint, 13);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var published = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch }.Id("PublishSource");
        var attach = Check("Include credentials in the shared copy", "IncludeCredentials", false);
        var choice = Account.State.Connections.Concat(Account.State.KubernetesProfiles().Select(CollectionView.Cluster)).ToList();
        published.ItemsSource = choice.Select(c => c.Protocol == "kubernetes"
            ? $"Kubernetes · {c.DisplayName()} · {c.Host}" : c.DisplayName()).ToList();
        var names = new List<TeamCollection>();
        var readOnly = new HashSet<string>();
        var publishHint = Label("Only editors can publish to this collection. Ask the owner for editor access, then refresh.", 13)
            .Id("PublishAccess");
        publishHint.Classes.Add("muted");
        Button refresh = null!, leave = null!, open = null!, publish = null!, keys = null!;
        var sshIds = new HashSet<string>();
        refresh = Action("Refresh", "Load", () => _ = Run(async () => Display(await Read(Target().Id))));
        leave = Action("Leave…", "Leave", () => _ = Run(Leave));
        leave.Classes.Add("danger");
        open = Action(Strings.Get("Open"), "OpenShared", () => _ = Run(Open), true);
        open.IsEnabled = false;
        publish = Action("Review and publish…", "Publish", () => _ = Run(Publish));
        var close = Action(Strings.Get("Close"), "Close", dialog.Close);
        close.IsCancel = true;

        void UpdateActions()
        {
            refresh.IsEnabled = leave.IsEnabled = collections.SelectedIndex >= 0;
            bool restricted = refresh.IsEnabled && readOnly.Contains(names[collections.SelectedIndex].Id);
            publishHint.IsVisible = restricted;
            published.IsEnabled = attach.IsEnabled = !restricted;
            publish.IsEnabled = refresh.IsEnabled && !restricted && published.SelectedIndex >= 0;
            open.IsEnabled = sessions.SelectedIndex >= 0;
            keys.IsEnabled = sessions.SelectedItem is ListBoxItem { Tag: string id } && sshIds.Contains(id);
            empty.IsVisible = sessions.ItemCount == 0;
        }

        TeamCollection Target() => collections.SelectedIndex < 0
            ? throw new InvalidOperationException("Choose a shared collection.") : names[collections.SelectedIndex];
        void RefreshTeams()
        {
            names = Account.State.Collections.ToList();
            collections.ItemsSource = names.Select(c => c.Name).ToList();
            collections.SelectedIndex = names.Count == 0 ? -1 : 0;
            UpdateActions();
        }
        void Access(CollectionView view)
        {
            if (view.CanEdit) readOnly.Remove(view.Collection.Id);
            else readOnly.Add(view.Collection.Id);
            status.Text = view.CanEdit ? "Editor" : "Read only";
            UpdateActions();
        }
        void Display(CollectionView view)
        {
            sessions.Items.Clear();
            sshIds.Clear();
            foreach (var c in view.Connections.Concat(view.Clusters))
            {
                if (c.Protocol == "ssh") sshIds.Add(c.Id);
                var endpoint = c.Protocol is "local" or "kubernetes" ? c.Host : new Endpoint(c.Username, c.Host, c.Port).ToString();
                var blocked = view.BlockedConnections.Contains(c.Id);
                var type = blocked ? "Review" : c.Protocol.ToUpperInvariant();
                var item = new ListBoxItem
                {
                    Content = c.DisplayName(), Tag = c.Id, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    {
                        var address = Label(endpoint, 13);
                        address.Classes.Add("muted");
                        var protocol = Label(type, 13);
                        protocol.Classes.Add(blocked ? "danger" : "muted");
                        return Across(new StackPanel { Children = { Label(c.DisplayName(), 14, true), address } }, protocol);
                    })
                };
                item.Classes.Add("profile");
                AutomationProperties.SetName(item, $"{c.DisplayName()}, {endpoint}, {type}");
                sessions.Items.Add(item);
            }
            empty.Text = "This collection has no shared connections.";
            Access(view);
        }
        async Task Run(Func<Task> operation)
        {
            body.IsEnabled = false;
            status.Classes.Set("danger", false);
            try { await operation(); }
            catch (Exception e)
            {
                sessions.Items.Clear();
                empty.Text = collections.SelectedIndex < 0 ? "Create or join a collection." : "Use Refresh to reload shared connections.";
                status.Text = Account.Failure(e);
                status.Classes.Add("danger");
            }
            finally { UpdateActions(); body.IsEnabled = true; }
        }
        async Task<CollectionView> Read(string id) => await Account.Team(new("read", id))
            ?? throw new InvalidDataException("Collection unavailable.");

        async Task Join()
        {
            string? folder = await Ask(dialog, "Join shared collection", "Google Drive folder ID");
            if (string.IsNullOrWhiteSpace(folder)) return;
            string? code = await Ask(dialog, "Join shared collection", "Collection recovery code", true);
            if (string.IsNullOrWhiteSpace(code)) return;
            await Account.Team(new("join", folder.Trim(), Code: code.Trim()));
            RefreshTeams();
            status.Text = "Joined collection";
        }
        async Task Create()
        {
            string? name = await Ask(dialog, "Create collection", "Collection name");
            if (string.IsNullOrWhiteSpace(name)) return;
            string? parent = await Ask(dialog, "Create collection", "Parent folder ID (root for My Drive)", initial: "root");
            if (string.IsNullOrWhiteSpace(parent)) return;
            string code = DriveSyncClient.NewRecoveryCode();
            var confirm = Panel("Save the collection recovery code", out var content);
            var field = Field("", "CollectionKey", code);
            field.IsReadOnly = true;
            field.FlowDirection = FlowDirection.LeftToRight;
            field.TextWrapping = TextWrapping.Wrap;
            var caption = Section("Collection recovery code");
            AutomationProperties.SetLabeledBy(field, caption);
            var cancel = Action(Strings.Get("Cancel"), "Cancel", confirm.Close);
            cancel.IsCancel = true;
            content.Children.Add(caption);
            content.Children.Add(field);
            content.Children.Add(Label("Keep this code separate from the shared folder link. Drive permissions govern folder access."));
            content.Children.Add(Actions(Action("I saved the code · Create collection", "Create", () => confirm.Close(true), true), cancel));
            if (!await confirm.ShowDialog<bool>(dialog)) return;
            await Account.Team(new("create", parent.Trim(), name, code));
            RefreshTeams();
            status.Text = "Created. Share the folder in Google Drive.";
        }
        async Task Publish()
        {
            var target = Target();
            if (readOnly.Contains(target.Id)) return;
            if (published.SelectedIndex < 0) throw new InvalidOperationException("Select a personal connection.");
            var record = choice[published.SelectedIndex];
            Account.RefreshDuringSync();
            var preview = Account.State.PreviewPublication(record.Id, attach.IsChecked == true);
            string title = preview.IncludeCredentials ? "Publish including credentials" : "Publish shared copy";
            if (await Choose(dialog, title, $"Publish to {target.Name}?\n\n" + string.Join("\n", preview.Items),
                "Publish", "Cancel") != "Publish") return;
            Account.RefreshDuringSync();
            if (!Account.State.Collections.Contains(target) ||
                Account.State.PreviewPublication(record.Id, preview.IncludeCredentials).Fingerprint != preview.Fingerprint)
                throw new InvalidOperationException("This profile has changed. Review all included items again.");
            var result = await Account.Team(new("publish", target.Id, preview.ConnectionId, Include: preview.IncludeCredentials));
            Display(result!);
            attach.IsChecked = false;
        }
        async Task Open()
        {
            if (sessions.SelectedItem is not ListBoxItem { Tag: string id }) return;
            var fresh = await Read(Target().Id);
            Access(fresh);
            var profile = fresh.Connections.Concat(fresh.Clusters).SingleOrDefault(c => c.Id == id);
            if (profile == null || fresh.BlockedConnections.Contains(id))
                throw new InvalidOperationException("The connection changed or needs conflict review.");
            if (profile.Protocol == "kubernetes")
            {
                if (await Choose(dialog, "Open shared cluster", $"{profile.DisplayName()}\n{profile.Host}",
                    "Open", "Cancel") == "Open")
                    await OpenKubernetes(Guid.Parse(id), dialog, connect: true, collectionId: fresh.Collection.Id);
                return;
            }
            if (profile.Protocol is not ("ssh" or "mosh"))
                throw new InvalidOperationException("Shared launch currently supports SSH and Mosh.");
            var identity = fresh.Identities.FirstOrDefault(i => i.Id == profile.IdentityId);
            if (profile.Username.Length == 0)
            {
                var name = await Ask(dialog, Strings.Get("SSH login"), Strings.Get("Username"));
                if (string.IsNullOrWhiteSpace(name)) return;
                profile = profile with { Username = name };
            }
            string? command = fresh.Snippets.FirstOrDefault(s => s.Id == (profile.SnippetId ?? identity?.SnippetId))?.Content;
            if (await Choose(dialog,"Connect to shared host", $"{profile.Username}@{profile.Host}:{profile.Port}\n{command}",
                "Connect","Cancel") != "Connect") return;
            app.Open(profile, command, available: fresh.Connections, collection: fresh.Collection.Id);
            dialog.Close();
        }
        async Task Leave()
        {
            var target = Target();
            if (await Choose(dialog, "Leave collection", $"Leave {target.Name} on your devices?", "Leave", "Cancel") != "Leave") return;
            Account.Edit(s => s.LeaveCollection(target.Id));
            RefreshTeams();
            status.Text = "Left collection";
        }
        collections.SelectionChanged += (_, _) =>
        {
            sessions.Items.Clear();
            status.Classes.Set("danger", false);
            status.Text = collections.SelectedIndex >= 0 && readOnly.Contains(Target().Id) ? "Read only" : accessHint;
            empty.Text = collections.SelectedIndex < 0 ? "Create or join a collection to see shared connections."
                : "Choose Refresh to load shared connections.";
            UpdateActions();
        };
        sessions.SelectionChanged += (_, _) => UpdateActions();
        published.SelectionChanged += (_, _) => UpdateActions();
        body.Children.Add(Across(Section(Strings.Get("Shared connections")), Row(
            Action("Create…", "NewCollection", () => _ = Run(Create)),
            Action("Join…", "Join", () => _ = Run(Join)), leave)));
        body.Children.Add(Editors.Labeled("Collection", Across(collections, refresh), collections));
        body.Children.Add(new Grid { Children = { sessions, empty } });
        keys = Action("Forward SSH keys…", "ForwardSharedKeys", () => _ = Run(async () =>
        {
            if (sessions.SelectedItem is not ListBoxItem { Tag: string id }) return;
            var collection = Target().Id;
            var view = await Read(collection);
            var saved = view.Connections.SingleOrDefault(c => c.Id == id && c.Protocol == "ssh")
                ?? throw new InvalidOperationException("The shared SSH connection changed. Refresh the collection.");
            var selection = await AgentWindows.Forward(dialog, Account.Broker!, id, collection);
            if (selection == null) return;
            await Account.Broker!.Request<bool>("forward.save", ForwardGrant.Bind(saved, selection, collection));
            status.Text = selection.Mode == AgentMode.Off ? "Forwarding is off." : "Forwarding saved on this device.";
        }));
        keys.IsVisible = Account.Broker != null;
        body.Children.Add(Across(status, Row(keys, open)));
        body.Children.Add(Section("Share a personal connection"));
        body.Children.Add(publishHint);
        body.Children.Add(Editors.Labeled(Strings.Get("Connection"), published));
        body.Children.Add(attach);
        body.Children.Add(Actions(publish, close));
        RefreshTeams();
        await dialog.ShowDialog(this);
    }
}
