using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using BoostSSH.Sync;
using static BoostSSH.Ui;

namespace BoostSSH;

internal static class Editors
{
    internal static Grid Labeled(string caption, Control field, Control? target = null)
    {
        var label = Label(caption);
        AutomationProperties.SetLabeledBy(target ?? field, label);
        return Across(label, field, "96,*");
    }

    private static WrapPanel SaveButtons(Window owner, string id, Action save, bool defaultSave, params Button[] other)
    {
        var saveButton = Action(Strings.Get("Save"), id, save, true);
        var cancel = Action(Strings.Get("Cancel"), "Cancel", owner.Close);
        saveButton.IsDefault = defaultSave;
        cancel.IsCancel = true;
        return Actions([.. other, saveButton, cancel]);
    }

    private static ComboBox Choices(IEnumerable<string> labels, string id, int index) =>
        new ComboBox { ItemsSource = labels.ToArray(), SelectedIndex = index,
            HorizontalAlignment = HorizontalAlignment.Stretch }.Id(id);

    private static string Required(TextBox value, string label)
    {
        if (string.IsNullOrWhiteSpace(value.Text)) throw new FormatException($"Enter {label}.");
        return value.Text.Trim();
    }

    public static async Task<bool> Profile(Window owner, Account account, SyncedConnection? p, bool duplicateProfile = false,
        ProfileSection section = ProfileSection.Connection, bool quick = false, McpDraft? proposal = null)
    {
        var source = account.State;
        // A sync checkpoint can land while the launcher still shows an older row.
        // Use one snapshot for the form fields, their dependencies and the save guard.
        if (p != null && !quick)
            p = source.Connections.FirstOrDefault(c => c.Id == p.Id)
                ?? throw new InvalidOperationException("This connection was removed before the editor opened.");
        var title = duplicateProfile ? "Duplicate connection" : p == null ? Strings.Get("New connection") : Strings.Get("Save connection");
        var dialog = Panel(title, out var body, 510).Id("ProfileDialog");
        var name = Field("Optional · uses the host", "ProfileName", duplicateProfile ? p!.DisplayName() + " copy" : p?.Name);
        var host = Field(Strings.Get("Host or IP address"), "ProfileHost", p?.Host);
        var originalIcon = p == null ? new ConnectionIcon() : ConnectionIcon.Read(source, p.Id);
        var icon = originalIcon;
        var terminalProfile = ConnectionTerminalProfile.Read(source, p?.Id);
        var terminalScope = Check("Save terminal settings in this connection", "ConnectionTerminalSettings", !terminalProfile.UseGlobal);
        ToolTip.SetTip(terminalScope, "The first terminal edit copies global settings into this connection. Uncheck to use and edit global settings.");
        var preview = new Border { Child = ConnectionIconPicker.Preview(icon) };
        var iconButton = Action(Strings.Get("Icon…"), "EditConnectionIcon", async () =>
        {
            var choice = await ConnectionIconPicker.Open(dialog, name.Text ?? "", host.Text ?? "", icon);
            if (choice == null) return;
            icon = choice;
            preview.Child = ConnectionIconPicker.Preview(icon);
        });
        AutomationProperties.SetName(iconButton, Strings.Get("Connection icon"));
        iconButton.Content = Row(preview, Label(Strings.Get("Icon…")));
        var port = Field(Strings.Get("Port"), "Port", (p?.Port ?? 22).ToString());
        string[] protocols = ["ssh", "telnet", "local", "mosh"];
        var protocol = Choices(["SSH", "Telnet", Strings.Get("Local"), "Mosh"], "ProfileProtocol", Array.IndexOf(protocols, p?.Protocol ?? "ssh"));
        var identities = source.Identities.ToList();
        var identity = Choices(identities.Select(i => i.Name).Prepend("Enter username"),
            "ProfileIdentity", 1 + identities.FindIndex(i => i.Id == p?.IdentityId));
        var login = Field(Strings.Get("Username"), "Username", p?.Username);
        host.FlowDirection = port.FlowDirection = login.FlowDirection = FlowDirection.LeftToRight;
        var snippets = source.Snippets.ToList();
        var startup = Choices(snippets.Select(s => s.Name).Prepend("No startup snippet"),
            "ProfileSnippet", 1 + snippets.FindIndex(x => x.Id == p?.SnippetId));
        var hops = source.Connections.Where(c => c.Protocol == "ssh" && c.Id != p?.Id).ToList();
        var jump = Choices(hops.Select(c => c.DisplayName()).Prepend("Direct connection"), "Jump",
            1 + hops.FindIndex(c => c.Id == p?.ViaId));
        var originalGroup = source.Groups.FirstOrDefault(g => g.Id == p?.GroupId);
        var group = Field("Group (optional)", "Group", originalGroup?.Name);
        if (proposal != null)
        {
            proposal.Describe(body);
            if (p != null)
                body.Children.Add(Label($"Current name: {p.DisplayName()} · Group: {originalGroup?.Name ?? "None"}"));
            name.Text = proposal.Request.Name;
            if (proposal.Request.Group != null) group.Text = proposal.Request.Group;
        }
        var forwards = new SavedForwards(source, p?.Id);
        var ports = Action("Local forwards…", "SavedPorts", () => forwards.Edit(dialog));
        ForwardChoice? forwarding = null;
        Button agent = null!;
        agent = Action("Forward SSH keys…", "ForwardKeys", EditAgent);
        async void EditAgent()
        {
            try
            {
                var choice = await AgentWindows.Forward(dialog, account.Broker!, duplicateProfile ? null : p?.Id, current: forwarding);
                if (choice == null) return;
                forwarding = choice;
                string origin = choice.Origin?.Source switch
                {
                    AgentSource.Wsl => "WSL ",
                    AgentSource.System => "system ",
                    _ => ""
                };
                agent.Content = choice.Mode switch
                {
                    AgentMode.All => $"Forward all {origin}keys…",
                    AgentMode.Selected => $"Forward {choice.Keys.Length} {origin}{(choice.Keys.Length == 1 ? "key" : "keys")}…",
                    _ => "Forward SSH keys · Off…"
                };
            }
            catch (Exception e) { await Warn(dialog, e.Message); }
        }
        var hostCaption = Label(Strings.Get("Host"));
        var portCaption = Label(Strings.Get("Port"));
        AutomationProperties.SetLabeledBy(host, hostCaption);
        AutomationProperties.SetLabeledBy(port, portCaption);
        var portRow = Across(portCaption, port, "Auto,72");
        var identityRow = Labeled(Strings.Get("Identity"), identity);
        var loginRow = Labeled(Strings.Get("Username"), login);
        var routeRow = Labeled("SSH route", jump);
        void UpdateFields()
        {
            bool shell = protocol.SelectedIndex == 2;
            bool ssh = protocol.SelectedIndex is 0 or 3;
            ports.IsVisible = protocol.SelectedIndex == 0;
            agent.IsVisible = ports.IsVisible && account.Broker != null;
            portRow.IsVisible = !shell;
            identityRow.IsVisible = ssh && identities.Count != 0;
            loginRow.IsVisible = ssh && identity.SelectedIndex == 0;
            routeRow.IsVisible = ssh && hops.Count != 0;
            hostCaption.Text = shell ? "Shell" : Strings.Get("Host");
            host.PlaceholderText = shell ? Launcher.ShellHint : ssh ? "sam@build.example or host" : Strings.Get("Host or IP address");
        }
        identity.SelectionChanged += (_, _) => UpdateFields();
        // SSH and Mosh use the same SSH endpoint. Keep Telnet's port separate.
        int previousProtocol = protocol.SelectedIndex;
        string? sshPort = "22", telnetPort = "23";
        protocol.SelectionChanged += (_, _) =>
        {
            if (previousProtocol == 1) telnetPort = port.Text;
            else if (previousProtocol is 0 or 3) sshPort = port.Text;
            previousProtocol = protocol.SelectedIndex;
            port.Text = previousProtocol == 1 ? telnetPort : sshPort;
            UpdateFields();
        };
        UpdateFields();
        foreach (var control in new Control[]
        {
            Section(Strings.Get("Connection")),
            Labeled(Strings.Get("Name"), Across(name, iconButton), name),
            Labeled(Strings.Get("Protocol"), Across(protocol, portRow), protocol),
            Across(hostCaption, host, "96,*"), identityRow, loginRow, routeRow,
            Section(Strings.Get("Options")), Labeled(Strings.Get("Group"), group), Labeled(Strings.Get("Startup"), startup), terminalScope, Row(ports, agent)
        }) body.Children.Add(control);
        async void Save(bool duplicate)
        {
            if (proposal?.Cancelled.IsCancellationRequested == true) return;
            Control invalid = host;
            try
            {
                var type = protocols[protocol.SelectedIndex];
                bool ssh = type is "ssh" or "mosh";
                var address = type == "local" ? Launcher.LocalShell(host.Text) : Required(host, "a host");
                bool validPort = int.TryParse(port.Text, out var number) && number is >= 1 and <= 65535;
                if (type != "local" && !validPort) invalid = port;
                var ep = type == "local" ? new Endpoint("", address, 22) : Endpoint.Parse(address, validPort ? number : -1);
                invalid = host;
                string id = duplicate || p == null ? Guid.NewGuid().ToString() : p.Id;
                string? linked = ssh && identity.SelectedIndex > 0 ? identities[identity.SelectedIndex - 1].Id : null;
                if (linked != null && ep.User.Length > 0 && ep.User != identities[identity.SelectedIndex - 1].Username)
                    throw new FormatException("The username in Host conflicts with the chosen identity. Choose Enter username or remove the username from Host.");
                var snip = startup.SelectedIndex > 0 ? snippets[startup.SelectedIndex - 1].Id : null;
                var username = !ssh ? ep.User : identity.SelectedIndex > 0 ? identities[identity.SelectedIndex - 1].Username :
                    ep.User.Length > 0 ? ep.User : login.Text?.Trim() ?? "";
                // Telnet has no login field. Keep the original association on a rename
                // or quick save, but never carry a hidden login to a different host.
                if (type == "telnet" && p is { Protocol: "telnet" } && ep.Host == p.Host &&
                    (ep.User.Length == 0 || ep.User == p.Username))
                {
                    username = p.Username;
                    linked = p.IdentityId;
                }
                bool saveForwarding = type == "ssh" && (!duplicate || duplicateProfile);
                if (saveForwarding && forwarding is { Mode: not AgentMode.Off } && string.IsNullOrWhiteSpace(username))
                {
                    invalid = linked == null ? login : identity;
                    throw new FormatException("Enter a username or choose an identity with a username before forwarding SSH keys.");
                }
                // The hostname is only a display fallback. Keep Android's empty nickname in the vault.
                var profileName = p != null && name.Text == p.Name ? p.Name : name.Text?.Trim() ?? "";
                var groupName = group.Text?.Trim() ?? "";
                var draft = new SyncedConnection(id, profileName, ep.Host, ep.Port, username,
                    type, linked, snip, ssh && jump.SelectedIndex > 0 ? hops[jump.SelectedIndex - 1].Id : null,
                    MoshCommand: p?.MoshCommand, BackspaceMode: p?.BackspaceMode ?? 0);
                account.Edit(s =>
                {
                    var guard = new EditGuard(source, s);
                    guard.Connection(draft, duplicate);
                    s.Upsert(draft with { GroupId = guard.Group(groupName, originalGroup) });
                    if (duplicate || icon != originalIcon) guard.Icon(id, icon);
                    bool useGlobal = terminalScope.IsChecked != true;
                    if (duplicate || useGlobal != terminalProfile.UseGlobal)
                    {
                        if (!duplicate && s.GetPreference(ConnectionTerminalProfile.Key(id)) != source.GetPreference(ConnectionTerminalProfile.Key(id)))
                            throw new InvalidOperationException("Terminal settings changed while editing. Reopen this connection.");
                        new ConnectionTerminalProfile(terminalScope.IsChecked != true, new(terminalProfile.Values)).Save(s, id);
                    }
                    if (type == "ssh") forwards.Apply(s, id, duplicate);
                });
                if (forwarding != null && saveForwarding)
                {
                    try
                    {
                        var target = account.State.Connections.Single(x => x.Id == id);
                        await account.Broker!.Request<bool>("forward.save", ForwardGrant.Bind(target, forwarding));
                    }
                    catch (Exception e) { await Warn(dialog, "The connection was saved. Forwarding was not updated. " + e.Message); }
                }
                dialog.Close(true);
            }
            catch (Exception e)
            {
                await Warn(dialog, e.Message);
                if (e is FormatException) invalid.Focus();
            }
        }
        Button[] other = p != null && !duplicateProfile ? [Action(Strings.Get("Save as copy"), "Duplicate", () => Save(true))] : [];
        body.Children.Add(SaveButtons(dialog, "SaveProfile", () => Save(duplicateProfile), proposal == null, other));
        dialog.Opened += (_, _) =>
        {
            if (section == ProfileSection.Group) { group.Focus(); group.SelectAll(); }
            else if (section == ProfileSection.LocalForwards && ports.IsVisible) forwards.Edit(dialog);
            else name.Focus();
        };
        return await ShowModal<bool>(dialog, owner, proposal?.Cancelled ?? default);
    }

    internal static async Task<string> ReadPrivateKey(string path)
    {
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("Key file too large.");
        var value = await File.ReadAllTextAsync(path);
        if (!value.Contains("PRIVATE KEY-----", StringComparison.Ordinal)) throw new InvalidDataException("Select a PEM or OpenSSH private key.");
        return value;
    }

    public static async void Identities(Window owner, Account account)
    {
        var dialog = Panel(Strings.Get("Identities"), out var body, 485);
        var state = account.State;
        var all = state.Identities.ToList();
        var select = Choices(all.Select(i => i.Name).Prepend("New identity"), "Identity", 0);
        var name = Field(Strings.Get("Name"), "IdentityName");
        var user = Field(Strings.Get("Username"), "User");
        user.FlowDirection = FlowDirection.LeftToRight;
        var password = Field("Password (optional)", "Password", secret: true);
        var phrase = Field("Key passphrase", "Passphrase", secret: true);
        AutomationProperties.SetName(password, Strings.Get("Password"));
        AutomationProperties.SetName(phrase, Strings.Get("Passphrase"));
        var clearPassword = Ui.Check("Remove saved password", "RemovePassword", false);
        var clearPhrase = Ui.Check("Remove saved passphrase", "RemovePhrase", false);
        clearPassword.IsVisible = clearPhrase.IsVisible = false;
        var file = Label(Strings.Get("No key"), 13);
        file.Classes.Add("muted");
        string key = "";
        SyncedIdentity? selected = null;
        var copyIdentity = Action(Strings.Get("Save as copy"), "CopyIdentity", () => Save(true));
        copyIdentity.IsVisible = false;
        select.SelectionChanged += (_, _) =>
        {
            selected = select.SelectedIndex > 0 ? all[select.SelectedIndex - 1] : null;
            copyIdentity.IsVisible = selected != null;
            name.Text = selected?.Name;
            user.Text = selected?.Username;
            password.Text = phrase.Text = "";
            password.PlaceholderText = selected?.Password.Length > 0 ? "Saved · type to replace" : "Password (optional)";
            phrase.PlaceholderText = selected?.Passphrase.Length > 0 ? "Saved · type to replace" : "Key passphrase";
            clearPassword.IsChecked = clearPhrase.IsChecked = false;
            clearPassword.IsVisible = selected?.Password.Length > 0;
            clearPhrase.IsVisible = selected?.Passphrase.Length > 0;
            key = selected?.PrivateKey ?? "";
            file.Text = key.Length == 0 ? Strings.Get("No key") : "Saved private key";
        };
        var import = Action(Strings.Get("Import key…"), "ImportKey", async () =>
        {
            try
            {
                var pick = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open private key" });
                if (pick.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
                key = await ReadPrivateKey(path);
                clearPhrase.IsChecked = true;
                file.Text = Path.GetFileName(path);
            }
            catch (Exception e) { await Warn(dialog, e.Message); }
        });
        async void Save(bool copy)
        {
            try
            {
                var draft = new SyncedIdentity(copy ? Guid.NewGuid().ToString() : selected?.Id ?? Guid.NewGuid().ToString(),
                    Required(name, "a name"), Required(user, "a username"),
                    password.Text is {Length: > 0} pw ? pw : clearPassword.IsChecked == true ? "" : selected?.Password ?? "",
                    key, phrase.Text is {Length: > 0} ph ? ph : clearPhrase.IsChecked == true ? "" : selected?.Passphrase ?? "",
                    selected?.SnippetId);
                account.Edit(s =>
                {
                    var guard = new EditGuard(state, s);
                    guard.Vault();
                    if (!copy) guard.Identity(selected?.Id);
                    s.Upsert(draft);
                });
                dialog.Close();
            }
            catch (Exception e)
            {
                await Warn(dialog, e.Message);
                if (e is FormatException) (string.IsNullOrWhiteSpace(name.Text) ? name : user).Focus();
            }
        }
        var clear = Action(Strings.Get("Clear key"), "ClearKey", () => { key = ""; file.Text = Strings.Get("No key"); phrase.Text = ""; clearPhrase.IsChecked = true; });
        var keyActions = Actions(import, clear);
        keyActions.HorizontalAlignment = HorizontalAlignment.Left;
        var note = Label("Saved credentials are protected for your user account and included in personal encrypted sync.", 13);
        note.Classes.Add("muted");
        foreach (Control c in new Control[]
        {
            Section("Sign-in details"), Labeled(Strings.Get("Identity"), select), Labeled(Strings.Get("Name"), name),
            Labeled(Strings.Get("Username"), user), Labeled(Strings.Get("Password"), password), clearPassword,
            Section(Strings.Get("Private key")), Labeled(Strings.Get("Key file"), new StackPanel { Spacing = 8, Children = { file, keyActions } }, file),
            Labeled(Strings.Get("Passphrase"), phrase), clearPhrase, note,
            SaveButtons(dialog, "SaveIdentity", () => Save(false), true, copyIdentity)
        }) body.Children.Add(c);
        dialog.Opened += (_, _) => name.Focus();
        await dialog.ShowDialog(owner);
    }

    public static async void Snippets(Window owner, App app) => await Snippets(owner, app, null);

    internal static async Task<bool> Snippets(Window owner, App app, McpDraft? proposal)
    {
        var account = app.Account;
        var state = account.State;
        var all = state.Snippets.ToList();
        var dialog = Panel(Strings.Get("Snippets"), out var body, 535, resizable: true);
        var select = Choices(all.Select(i => i.Name).Prepend("New snippet"), "Snippet", 0);
        var name = Field(Strings.Get("Name"), "SnippetName");
        var text = Field(Strings.Get("Shell commands"), "Commands");
        text.AcceptsReturn = text.AcceptsTab = true;
        text.Height = 186;
        text.FontFamily = Ui.Monospace;
        text.FlowDirection = FlowDirection.LeftToRight;
        SyncedSnippet? selected = null;
        select.SelectionChanged += (_, _) =>
        {
            selected = select.SelectedIndex > 0 ? all[select.SelectedIndex - 1] : null;
            name.Text = selected?.Name;
            text.Text = selected?.Content;
        };
        if (proposal == null) body.Children.Add(Labeled(Strings.Get("Snippet"), select));
        else
        {
            proposal.Describe(body);
            name.Text = proposal.Request.Name;
            text.Text = proposal.Request.Text;
        }
        body.Children.Add(Labeled(Strings.Get("Name"), name));
        var commandsLabel = Section(Strings.Get("Shell commands"));
        AutomationProperties.SetLabeledBy(text, commandsLabel);
        body.Children.Add(commandsLabel);
        body.Children.Add(text);
        var hosts = state.Connections.Where(x => x.Protocol is "ssh" or "local").ToList();
        var choices = Choices(hosts.Select(x => x.DisplayName()).Prepend("Test in a new session…"), "TestTarget", 0);
        var test = Action(Strings.Get("Test"), "TestSnippet", async () =>
        {
            try
            {
                if (choices.SelectedIndex <= 0) return;
                var p = hosts[choices.SelectedIndex - 1];
                if (await Choose(dialog, "Test snippet", $"Run this draft on {p.DisplayName()}?", "Run", "Cancel") != "Run") return;
                account.RefreshDuringSync();
                new EditGuard(state, account.State).Launch(p, testingDraft: true);
                app.Open(p, text.Text);
            }
            catch (Exception e) { await Warn(dialog, e.Message); }
        });
        test.IsEnabled = false;
        choices.SelectionChanged += (_, _) => test.IsEnabled = choices.SelectedIndex > 0;
        if (proposal == null) body.Children.Add(Labeled(Strings.Get("Test on"), Across(choices, test), choices));
        body.Children.Add(SaveButtons(dialog, "SaveSnippet", async () =>
        {
            if (proposal?.Cancelled.IsCancellationRequested == true) return;
            try
            {
                string title = Required(name, "a name");
                account.Edit(s =>
                {
                    var guard = new EditGuard(state, s);
                    guard.Vault();
                    var latest = guard.Snippet(selected?.Id);
                    s.Upsert(new SyncedSnippet(latest?.Id ?? Guid.NewGuid().ToString(),
                        title, text.Text ?? "", latest?.Count ?? 0));
                });
                dialog.Close(true);
            }
            catch (Exception e)
            {
                await Warn(dialog, e.Message);
                if (e is FormatException) name.Focus();
            }
        }, proposal == null));
        dialog.Opened += (_, _) => name.Focus();
        return await ShowModal<bool>(dialog, owner, proposal?.Cancelled ?? default);
    }

    internal static async Task<bool> NewGroup(Window owner, Account account, McpDraft proposal)
    {
        var source = account.State;
        var dialog = Panel("New group", out var body);
        proposal.Describe(body);
        var name = Field("Name", "GroupName", proposal.Request.Name);
        body.Children.Add(Labeled("Name", name));
        body.Children.Add(SaveButtons(dialog, "SaveGroup", async () =>
        {
            if (proposal.Cancelled.IsCancellationRequested) return;
            try
            {
                var title = Required(name, "a group name");
                account.Edit(s =>
                {
                    var guard = new EditGuard(source, s);
                    guard.Vault();
                    guard.Group(title, null);
                });
                dialog.Close(true);
            }
            catch (Exception e) { await Warn(dialog, e.Message); }
        }, false));
        dialog.Opened += (_, _) => name.Focus();
        return await ShowModal<bool>(dialog, owner, proposal.Cancelled);
    }
}
