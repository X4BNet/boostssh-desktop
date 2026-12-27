using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using BoostSSH.Sync;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed record AgentSettingsPage(StackPanel Body, Func<Task> Save);

internal static class AgentWindows
{
    private static Window Dialog(string title, out StackPanel body, double width)
    {
        var dialog = Panel(title, out body, width);
        dialog.MaxHeight = 644;
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        return dialog;
    }

    internal static async Task<ForwardChoice?> Forward(Window owner, BrokerChannel api, string? id, string? collection = null,
        ForwardChoice? current = null)
    {
        // Opening an editor must never start a distro or contact another agent.
        var request = new RequestForwarding(id ?? "", collection);
        var picker = await api.Request<AgentPicker>("forward.get", request);
        current ??= picker.Choice;
        bool windows = OperatingSystem.IsWindows();
        if (!windows && current.Origin?.Source == AgentSource.Wsl) current = ForwardChoice.Off;
        var hosted = new AgentOrigin();
        // The broker uses the fingerprint field to explain unavailable saved keys.
        // Native agents supply their own public-key list and fingerprint format.
        var eligible = picker.Keys.Where(k => k.Fingerprint.StartsWith("SHA256:", StringComparison.Ordinal)
            && k.Fingerprint.Length > "SHA256:".Length).ToArray();
        var previous = current.Origin ?? hosted;
        var selections = new Dictionary<AgentOrigin, string[]> { [previous] = current.Keys };
        var window = Dialog("Forward SSH keys", out var body, 550);
        body.Spacing = 9;
        body.Children.Add(Section("Which keys can this server use?"));
        var mode = new ComboBox
        {
            ItemsSource = new[] { Strings.Get("Off"), "Selected keys", "All available keys" },
            SelectedIndex = (int)current.Mode, HorizontalAlignment = HorizontalAlignment.Stretch
        }.Id("ForwardMode");
        AutomationProperties.SetName(mode, "SSH agent forwarding");
        body.Children.Add(Editors.Labeled("Forward", mode));
        var source = new ComboBox
        {
            ItemsSource = windows ? new[] { "BoostSSH identities", "Windows OpenSSH agent", "WSL SSH agent" }
                : new[] { "BoostSSH identities", "System SSH agent (SSH_AUTH_SOCK)" },
            SelectedIndex = (int)previous.Source, HorizontalAlignment = HorizontalAlignment.Stretch
        }.Id("ForwardSource");
        var sourceRow = Editors.Labeled("Key source", source);
        body.Children.Add(sourceRow);
        var distro = Field("Ubuntu", "ForwardDistro", previous.Distro);
        var socket = Field("/run/user/1000/ssh-agent.sock", "ForwardSocket", previous.Socket);
        var command = Field("WSL command", "ForwardWslCommand", "printf '%s\\n' \"$WSL_DISTRO_NAME\" \"$SSH_AUTH_SOCK\"");
        distro.FlowDirection = socket.FlowDirection = command.FlowDirection = FlowDirection.LeftToRight;
        command.IsReadOnly = true;
        var wsl = new StackPanel { Spacing = 7, Children =
        {
            Editors.Labeled("Distribution", distro), Editors.Labeled("Socket path", socket),
            Label("Run this in WSL for the distribution name and absolute socket path.", 13), command
        }};
        body.Children.Add(wsl);
        var status = Label("", 13).Id("ForwardStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var preview = new Button { Content = "Load public keys", HorizontalContentAlignment = HorizontalAlignment.Center }
            .Id("ForwardPreview");
        var previewRow = Across(status, preview);
        body.Children.Add(previewRow);
        var list = new StackPanel { Spacing = 6 };
        var fingerprints = new StackPanel { Spacing = 4 };
        var scroll = new ScrollViewer { Content = list, MaxHeight = 260 }.Id("ForwardKeyList");
        body.Children.Add(scroll);
        var warning = Label("", 13).Id("ForwardWarning");
        body.Children.Add(warning);

        CheckBox[] checks = [];
        AgentOrigin? reviewed = null;
        CancellationTokenSource? loading = null;
        string? error = null;
        var done = Action("Use selection", "ForwardSave", Save, true);
        body.Children.Add(Actions(done, Action(Strings.Get("Cancel"), "Cancel", window.Close)));
        AgentOrigin Origin() => (AgentSource)source.SelectedIndex switch
        {
            AgentSource.System => new(AgentSource.System),
            AgentSource.Wsl => new(AgentSource.Wsl, distro.Text?.Trim(), socket.Text?.Trim()),
            _ => hosted
        };
        async void Save()
        {
            if (mode.SelectedIndex == 0) { window.Close(ForwardChoice.Off); return; }
            var origin = Origin();
            if (reviewed != origin || checks.Length == 0) return;
            string[] selected = mode.SelectedIndex == 1 ? Selected(checks) : [];
            if (mode.SelectedIndex == 1 && selected.Length == 0) { await Warn(window, "Select at least one key."); return; }
            window.Close(new ForwardChoice((AgentMode)mode.SelectedIndex, selected, origin == hosted ? null : origin));
        }
        void Populate(AgentOrigin origin, AgentIdentity[] keys)
        {
            reviewed = origin;
            checks = Keys(keys, list, selections.GetValueOrDefault(origin) ?? [], "ForwardKey");
            foreach (var key in keys)
            {
                var value = Label(key.Fingerprint, 12);
                value.FlowDirection = FlowDirection.LeftToRight;
                value.Classes.Add("muted");
                fingerprints.Children.Add(new StackPanel { Children = { Label(key.Label), value } });
            }
        }
        void Clear()
        {
            if (reviewed != null) selections[reviewed] = Selected(checks);
            loading?.Cancel();
            loading = null;
            reviewed = null;
            error = null;
            list.Children.Clear();
            fingerprints.Children.Clear();
            checks = [];
        }
        void ChangeSource()
        {
            Clear();
            if (Origin() == hosted) Populate(hosted, eligible);
            Refresh();
        }
        async Task Load()
        {
            var origin = Origin();
            Clear();
            using var attempt = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            loading = attempt;
            Refresh();
            try
            {
                var result = await api.Request<AgentPicker>("forward.get", request with { Origin = origin }, attempt.Token);
                if (loading != attempt || origin != Origin()) return;
                if (result.Keys.Length == 0) error = "No keys available. Add a key to this agent and try again.";
                else Populate(origin, result.Keys.Select(k => k with { Label = AgentPrompt.Display(k.Label) }).ToArray());
            }
            catch (OperationCanceledException) { if (loading == attempt) error = "The agent did not respond. Try again."; }
            catch (Exception ex) { if (loading == attempt) error = AgentPrompt.Display(ex.Message); }
            finally
            {
                if (loading == attempt) { loading = null; Refresh(); }
            }
        }
        void Refresh()
        {
            var origin = Origin();
            bool enabled = mode.SelectedIndex > 0;
            bool external = origin != hosted;
            bool selected = mode.SelectedIndex == 1;
            sourceRow.IsVisible = previewRow.IsVisible = enabled;
            preview.IsVisible = external;
            warning.IsVisible = enabled && (external || eligible.Length > 0);
            wsl.IsVisible = enabled && origin.Source == AgentSource.Wsl;
            bool incomplete = wsl.IsVisible && (string.IsNullOrWhiteSpace(origin.Distro) ||
                origin.Socket is not { Length: > 1 } path || path[0] != '/');
            preview.IsEnabled = loading == null && !incomplete;
            status.Classes.Set("danger", error != null || !external && eligible.Length == 0);
            status.Text = !external ? HostedStatus(eligible.Length, picker.Keys.Length) :
                error ?? (loading != null ? "Loading public keys…" :
                incomplete ? "Enter a distribution and a path starting with /." :
                reviewed != null ? checks.Length == 1 ? "1 public key found." : $"{checks.Length} public keys found." :
                wsl.IsVisible ? "Loading keys starts this WSL distribution." : "Review the agent’s public keys before saving.");
            scroll.MaxHeight = wsl.IsVisible ? 124 : external ? 208 : 260;
            scroll.Content = selected ? list : fingerprints;
            scroll.IsVisible = enabled && reviewed == origin && checks.Length > 0;
            done.IsEnabled = !enabled || scroll.IsVisible;
            warning.Text = (selected ? "This server can use the selected keys to sign in elsewhere while connected. " :
                "This server can sign in elsewhere with all available keys, including keys added before future connections. ") + (external
                    ? "The external agent controls signing and may ask for approval. BoostSSH application rules do not apply."
                    : "This permission stays on this device. It does not change your login key.");
        }
        preview.Click += (_, _) => _ = Load();
        mode.SelectionChanged += (_,_) => Refresh();
        source.SelectionChanged += (_, _) => ChangeSource();
        distro.TextChanged += (_, _) => ChangeSource();
        socket.TextChanged += (_, _) => ChangeSource();
        window.Closed += (_, _) => Clear();
        ChangeSource();
        return await window.ShowDialog<ForwardChoice?>(owner);
    }

    private static string HostedStatus(int count, int total)
    {
        if (total == 0) return "No BoostSSH keys available. Import a private key in Manage → Identities or choose a different source.";
        if (count == 0) return "No usable BoostSSH keys. Check key formats and saved passphrases in Manage → Identities or choose a different source.";
        string message = count == 1 ? "1 eligible key." : $"{count} eligible keys.";
        return count == total ? message : message + $" {total - count} unavailable. Check key formats and saved passphrases in Identities.";
    }

    private static CheckBox[] Keys(AgentIdentity[] keys, StackPanel list, string[] active, string prefix)
    {
        if (keys.Length == 0) list.Children.Add(Label("Import a private key in Identities to use the agent.", 13));
        if (active.Except(keys.Select(k => k.Id)).Any())
            list.Children.Add(Label("A previous key is unavailable. Review this selection.", 13));
        return keys.Select(key =>
        {
            var check = Check(key.Label, prefix + key.Id, active.Contains(key.Id));
            check.Tag = key.Id;
            var value = Label(key.Fingerprint, 12);
            value.FlowDirection = FlowDirection.LeftToRight;
            value.Classes.Add("muted");
            list.Children.Add(new StackPanel { Children = { check, value } });
            return check;
        }).ToArray();
    }

    private static string[] Selected(CheckBox[] checks) =>
        checks.Where(x => x.IsChecked == true).Select(x => (string)x.Tag!).ToArray();

    private static async Task ShowCommand(Window owner, string title, string hint, string command)
    {
        var win = Dialog(title, out var body, 550);
        body.Children.Add(Label(hint));
        var input = Field("", "AgentCommand", command);
        input.IsReadOnly = true;
        input.FlowDirection = FlowDirection.LeftToRight;
        input.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        AutomationProperties.SetName(input, title);
        body.Children.Add(input);
        body.Children.Add(Actions(Action(Strings.Get("Copy"), "CopyAgentCommand", async () =>
        {
            if (win.Clipboard != null) await win.Clipboard.SetTextAsync(command);
        }, true), Action(Strings.Get("Close"), "Close", win.Close)));
        await win.ShowDialog(owner);
    }

    private static async Task Aliases(Window owner, Account account, AgentSettings settings, bool wsl)
    {
        var window = Dialog("Use connections with OpenSSH", out var body, 500);
        var ids = wsl ? settings.WslKeys : settings.Keys;
        var choices = account.State.Connections.Where(c => c.Protocol == "ssh" && c.ViaId == null &&
            c.IdentityId != null && ids.Contains(c.IdentityId) && !account.State.BlockedConnections.Contains(c.Id)).ToList();
        if (choices.Count == 0) { await Warn(owner, "Save a direct SSH connection using an enabled agent key first."); return; }
        body.Children.Add(Label("Choose direct connections to export. This creates a separate OpenSSH configuration with hostnames, usernames and public keys. Your existing files stay unchanged."));
        var entries = choices.Select(x => Check($"{AgentEndpoint.Alias(x)}   ·   {x.Username}@{x.Host}:{x.Port}",
            "Alias" + x.Id, false)).ToArray();
        var aliases = new StackPanel();
        foreach (var entry in entries) aliases.Children.Add(entry);
        body.Children.Add(new ScrollViewer { Content = aliases, MaxHeight = 300 });
        var export = Action(Strings.Get("Export…"), "ExportAgentAliases", async () =>
        {
            try
            {
                var picked = choices.Where((_,i) => entries[i].IsChecked == true).ToArray();
                var file = await account.Broker!.Request<string>("aliases", new ExportAliases(wsl, picked.Select(x => x.Id).ToArray()));
                string prefix = wsl ? "ssh -F \"$(wslpath -u '" + file.Replace("'", "'\\''") + "')\" " :
                    "ssh -F '" + file.Replace("'", "''") + "' ";
                string example = AgentEndpoint.Alias(picked[0]);
                string hint = picked.Length == 1 ? "Run this command to connect." :
                    "Run this command for the first connection. You can replace the last word with " +
                    string.Join(", ", picked.Skip(1).Select(AgentEndpoint.Alias));
                await ShowCommand(window, "OpenSSH configuration", hint, prefix + example);
                window.Close();
            }
            catch (Exception e) { await Warn(window, e.Message); }
        }, true);
        export.IsEnabled = false;
        foreach (var entry in entries)
            entry.IsCheckedChanged += (_, _) => export.IsEnabled = entries.Any(x => x.IsChecked == true);
        body.Children.Add(Actions(export, Action(Strings.Get("Cancel"), "Cancel", window.Close)));
        await window.ShowDialog(owner);
    }

    internal static async Task Settings(Window owner, Account account)
    {
        var window = Dialog(Strings.Get("SSH agent"), out var body, 552);
        var page = await CreateSettingsPage(window, account);
        body.Children.Add(page.Body);
        body.Children.Add(Actions(Action(Strings.Get("Close"), "Close", window.Close)));
        await window.ShowDialog(owner);
    }

    internal static async Task<AgentSettingsPage> CreateSettingsPage(Window window, Account account)
    {
        var api = account.Broker!;
        var config = await api.Request<AgentSettings>("agent.get");
        var keys = await api.Request<AgentIdentity[]>("agent.keys");
        var reviewed = keys.ToDictionary(k => k.Id, k => k.Version);
        var body = new StackPanel { Spacing = 10 };
        var enable = Check("Use the Windows agent", "EnableWindowsAgent", config.Windows);
        var wsl = Check("Allow requests from WSL", "EnableWslAgent", config.Wsl);
        var tray = Check("Keep the agent in the notification area after closing all windows",
            "KeepAgentInTray", config.WantsTray());
        tray.IsVisible = OperatingSystem.IsWindows();
        var desktop = Avalonia.Application.Current as App;
        if (desktop?.Account != account) desktop = null;
        var policy = config.Policy;
        var nativeList = new StackPanel { Spacing = 4 };
        var linuxList = new StackPanel { Spacing = 4 };
        var native = Keys(keys, nativeList, config.Keys, "WindowsKey");
        var linux = Keys(keys, linuxList, config.WslKeys, "WslKey");
        var windowsKeys = new ScrollViewer { Content = nativeList }.Id("WindowsAgentKeys");
        var wslKeys = new ScrollViewer { Content = linuxList }.Id("WslAgentKeys");
        var summary = Label("", 13);
        var status = Label("", 13).Id("AgentStatus");
        status.Classes.Add("muted");
        async void Filter()
        {
            policy = await AgentPrompt.Settings(window, policy) ?? policy;
            Refresh();
        }
        async Task Run(Func<Task> task)
        {
            try { await task(); }
            catch (Exception e) { await Warn(window, e.Message); }
        }
        var tools = Actions(Action("Open trusted shell", "TrustedShell", () => _ = Run(async () =>
            await api.Request<bool>("shell"))),
            Action("Windows setup…", "WindowsAgentSetup", () => _ = ShowCommand(window, "Windows PowerShell",
                "Run this command in the PowerShell window that should use BoostSSH. The Windows SSH service stays unchanged.",
                "$env:SSH_AUTH_SOCK = '\\\\.\\pipe\\" + AgentEndpoint.PipeName(false) + "'")),
            Action("Aliases…", "WindowsAliases", () => _ = Run(() => Aliases(window, account, config, false))));
        var linuxTools = Actions(Action("Set up WSL…", "WslAgentSetup", () => _ = Run(async () =>
            await ShowCommand(window, "Set up WSL", "Run this in your WSL shell with Python 3 and Windows interop enabled.",
                await api.Request<string>("wsl.install")))),
            Action("WSL aliases…", "WslAliases", () => _ = Run(() => Aliases(window, account, config, true))));
        Button apply = null!;
        bool applied = true;
        Task? applying = null;
        async Task Apply()
        {
            if (applying != null) { await applying; return; }
            applying = ApplyCore();
            try { await applying; }
            finally { applying = null; }
        }
        async Task ApplyCore()
        {
            if (!apply.IsEnabled) throw new InvalidOperationException(AgentSettings.WslConflict);
            var draft = new AgentSettings(enable.IsChecked == true, wsl.IsChecked == true,
                Selected(native), Selected(linux), policy, reviewed, config.Revision,
                tray.IsVisible && tray.IsEnabled && tray.IsChecked == true);
            body.IsEnabled = false;
            try
            {
                config = await api.Request<AgentSettings>("agent.save", draft);
                desktop?.UpdateAgentTray(config);
                policy = config.Policy;
                Refresh();
            }
            finally { body.IsEnabled = true; }
        }
        apply = Action("Apply agent changes", "ApplyAgent", () => _ = Run(Apply), true);
        void Refresh()
        {
            windowsKeys.IsVisible = enable.IsChecked == true;
            wslKeys.IsVisible = wsl.IsChecked == true;
            tray.IsEnabled = windowsKeys.IsVisible || wslKeys.IsVisible;
            if (!tray.IsEnabled) tray.IsChecked = false;
            windowsKeys.MaxHeight = wslKeys.MaxHeight = windowsKeys.IsVisible && wslKeys.IsVisible ? 110 : 245;
            bool conflict = wslKeys.IsVisible && !AgentSettings.AllowsWsl(policy);
            apply.IsEnabled = !conflict;
            var active = (config.Windows ? config.Keys : []).Concat(config.Wsl ? config.WslKeys : []);
            bool changed = active.Any(id => !reviewed.TryGetValue(id, out var stamp) ||
                stamp.Length == 0 || stamp != config.Versions?.GetValueOrDefault(id));
            applied = !conflict && !changed && tray.IsChecked == config.WantsTray() &&
                policy == config.Policy && windowsKeys.IsVisible == config.Windows &&
                wslKeys.IsVisible == config.Wsl &&
                Selected(native).ToHashSet().SetEquals(config.Keys) &&
                Selected(linux).ToHashSet().SetEquals(config.WslKeys);
            tools.IsVisible = config.Windows && applied;
            linuxTools.IsVisible = config.Wsl && applied;
            status.Text = conflict ? AgentSettings.WslConflict :
                changed ? "Agent keys changed. Review the fingerprints before applying." :
                !applied ? "Apply changes to enable setup and shell actions." :
                config.WantsTray() ? desktop?.AgentTrayActive == true
                    ? "The agent stays available until you lock or exit BoostSSH."
                    : "Notification area unavailable. Keep a BoostSSH window open." :
                config.Windows || config.Wsl ? "Agent settings saved on this PC. Keep BoostSSH open." : "Local agent disabled.";
            summary.Text = (policy.TrustedOnly ? "Trusted shells only · " : "") + (policy.Mode switch
            {
                AgentCallerMode.Prompt => "Ask about unknown applications",
                AgentCallerMode.AllowList => "Allow listed applications only",
                AgentCallerMode.BlockList => "Block listed applications",
                _ => "Keep explicit blocks only"
            });
        }
        enable.IsCheckedChanged += (_,_) => Refresh();
        wsl.IsCheckedChanged += (_,_) => Refresh();
        tray.IsCheckedChanged += (_,_) => Refresh();
        foreach (var key in native.Concat(linux)) key.IsCheckedChanged += (_, _) => Refresh();
        body.Children.Add(Section("Access on this PC"));
        body.Children.Add(Across(summary, Action("Application rules…", "AgentRulesEdit", Filter)));
        body.Children.Add(enable);
        body.Children.Add(windowsKeys);
        body.Children.Add(tools);
        body.Children.Add(wsl);
        body.Children.Add(wslKeys);
        body.Children.Add(linuxTools);
        body.Children.Add(tray);
        body.Children.Add(status);
        body.Children.Add(Actions(apply));
        Refresh();
        return new AgentSettingsPage(body, async () => { if (!applied) await Apply(); });
    }
}
