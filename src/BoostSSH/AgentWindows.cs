using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using BoostSSH.Sync;
using static BoostSSH.Ui;

namespace BoostSSH;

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
        var picker = await api.Request<AgentPicker>("forward.get", new RequestForwarding(id ?? "", collection));
        current ??= picker.Choice;
        var window = Dialog("Forward SSH keys", out var body, 534);
        body.Children.Add(Section("Which keys can this server use?"));
        var mode = new ComboBox
        {
            ItemsSource = new[] { "Off", "Selected keys", "All available private keys" },
            SelectedIndex = (int)current.Mode, HorizontalAlignment = HorizontalAlignment.Stretch
        }.Id("ForwardMode");
        AutomationProperties.SetName(mode, "SSH agent forwarding");
        body.Children.Add(mode);
        var list = new StackPanel { Spacing = 6 };
        var checks = Keys(picker.Keys, list, current.Keys, "ForwardKey");
        var scroll = new ScrollViewer { Content = list, MaxHeight = 260 }.Id("ForwardKeyList");
        body.Children.Add(scroll);
        var warning = Label("While the terminal is open, this host can use these keys to sign in elsewhere. " +
            "Your login key is independent. This permission stays on this device.", 13);
        body.Children.Add(warning);
        var done = Action("Use selection", "ForwardSave", async () =>
        {
            string[] selected = mode.SelectedIndex == 1 ? Selected(checks) : [];
            if (mode.SelectedIndex == 1 && selected.Length == 0) { await Warn(window, "Select at least one private key."); return; }
            window.Close(new ForwardChoice((AgentMode)mode.SelectedIndex, selected));
        }, true);
        void Refresh()
        {
            warning.IsVisible = mode.SelectedIndex != 0;
            scroll.IsVisible = mode.SelectedIndex == 1;
        }
        mode.SelectionChanged += (_,_) => Refresh();
        Refresh();
        body.Children.Add(Actions(done, Action("Cancel", "Cancel", window.Close)));
        return await window.ShowDialog<ForwardChoice?>(owner);
    }

    private static CheckBox[] Keys(AgentIdentity[] keys, StackPanel list, string[] active, string prefix)
    {
        if (keys.Length == 0) list.Children.Add(Label("Import a private key in Identities to use the agent.", 13));
        if (active.Except(keys.Select(k => k.Id)).Any())
            list.Children.Add(Label("A previous key is unavailable. Review this selection.", 13));
        return keys.Select(key =>
        {
            var check = Check(key.Label, prefix + key.Id, active.Contains(key.Id));
            check.Content = Label(key.Label);
            AutomationProperties.SetName(check, key.Label);
            check.Tag = key.Id;
            var value = Label(key.Fingerprint, 12);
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
        input.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        AutomationProperties.SetName(input, title);
        body.Children.Add(input);
        body.Children.Add(Actions(Action("Copy", "CopyAgentCommand", async () =>
        {
            if (win.Clipboard != null) await win.Clipboard.SetTextAsync(command);
        }, true), Action("Close", "Close", win.Close)));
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
        var export = Action("Export…", "ExportAgentAliases", async () =>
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
        body.Children.Add(Actions(export, Action("Cancel", "Cancel", window.Close)));
        await window.ShowDialog(owner);
    }

    internal static async Task Settings(Window owner, Account account)
    {
        var api = account.Broker!;
        var config = await api.Request<AgentSettings>("agent.get");
        var keys = await api.Request<AgentIdentity[]>("agent.keys");
        var reviewed = keys.ToDictionary(k => k.Id, k => k.Version);
        var window = Dialog("SSH agent", out var body, 552);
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
        apply = Action("Apply", "ApplyAgent", () => _ = Run(async () =>
        {
            var draft = new AgentSettings(enable.IsChecked == true, wsl.IsChecked == true,
                Selected(native), Selected(linux), policy, reviewed, config.Revision,
                tray.IsVisible && tray.IsEnabled && tray.IsChecked == true);
            config = await api.Request<AgentSettings>("agent.save", draft);
            desktop?.UpdateAgentTray(config);
            policy = config.Policy;
            Refresh();
        }), true);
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
            bool applied = !conflict && !changed && tray.IsChecked == config.WantsTray() &&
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
        body.Children.Add(Actions(apply, Action("Close", "Close", window.Close)));
        Refresh();
        await window.ShowDialog(owner);
    }
}
