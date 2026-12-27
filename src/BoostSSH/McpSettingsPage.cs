using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed class McpSettingsPage
{
    private readonly McpSettings original;
    private readonly CheckBox enabled;
    private readonly ComboBox other;
    private McpRule[] rules;
    private McpAlias[] aliases;
    internal StackPanel Body { get; } = new() { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };

    internal McpSettingsPage(Window owner, App app, Func<Window, Task<string?>>? choose = null,
                             Func<CancellationToken, Task<string>>? register = null)
    {
        original = app.Assistant.Settings;
        rules = original.Rules;
        aliases = original.Aliases;
        enabled = Check("Enable local AI assistants (MCP)", "McpEnabled", original.Enabled);
        Body.Children.Add(enabled);
        Body.Children.Add(Label("Assistants can request connections, suggest edits and read text you share. Their models may run online.", 13));
        Body.Children.Add(UiDivider());
        Body.Children.Add(Section("Application access"));
        other = Access("McpUnlisted", "Unlisted applications", [McpAccess.Prompt, McpAccess.Never]);
        other.SelectedItem = original.DefaultAccess;
        Body.Children.Add(Across(Label("Unlisted applications"), other));
        var ruleCount = Label("", 13);
        var sharedCount = Label("", 13);
        var applications = Action("Application rules…", "McpRules", async () =>
        {
            var result = await Rules(owner, rules, choose ?? PickApplication);
            if (result != null && !result.SequenceEqual(rules)) rules = result;
            UpdateCounts();
        });
        var connections = Action("Shared connections…", "McpConnections", async () =>
        {
            var result = await Connections(owner, aliases, app.Account);
            if (result != null && !result.SequenceEqual(aliases)) aliases = result;
            UpdateCounts();
        });
        void UpdateCounts()
        {
            ruleCount.Text = rules.Length == 1 ? "1 rule" : $"{rules.Length} rules";
            sharedCount.Text = $"{aliases.Length} shared";
        }
        UpdateCounts();
        Body.Children.Add(Row(applications, ruleCount));
        Body.Children.Add(Row(connections, sharedCount));
        Body.Children.Add(UiDivider());
        Body.Children.Add(Section("Codex"));
        var status = Label(Paths.IsPackaged
            ? "Registers this Store version. After an update, remove the old entry in Codex and install again."
            : "Register this copy of BoostSSH in Codex. Installation does not grant access.", 13).Id("McpInstallStatus");
        status.Classes.Add("muted");
        var closing = new CancellationTokenSource();
        owner.Closed += (_, _) => { closing.Cancel(); closing.Dispose(); };
        var install = new Button { Content = "Install in Codex" }.Id("McpInstall");
        install.Click += async (_, _) =>
        {
            install.IsEnabled = false;
            status.Text = "Checking Codex…";
            try
            {
                status.Text = await (register ?? InstallCodex)(closing.Token);
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
            catch (Exception e) when (e is InvalidOperationException or TimeoutException)
            {
                status.Text = e.Message;
            }
            catch (Exception)
            {
                status.Text = "Could not install BoostSSH. Check that the Codex CLI is available and try again.";
            }
            finally { install.IsEnabled = true; }
        };
        Body.Children.Add(install);
        Body.Children.Add(status);
    }

    private static Task<string> InstallCodex(CancellationToken token)
    {
        var cli = CodexInstaller.FindCli(Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows())
            ?? throw new InvalidOperationException("Codex CLI not found. Install the CLI, add it to PATH and restart BoostSSH.");
        var executable = Environment.ProcessPath!;
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Launch the standalone BoostSSH app to install in Codex.");
        return CodexInstaller.Install(cli, executable, Paths.Root, token);
    }

    internal void Save(App app)
    {
        var draft = new McpSettings(enabled.IsChecked == true, (McpAccess)other.SelectedItem!, rules, aliases);
        if (draft == original) return;
        if (app.Assistant.Settings != original)
            throw new InvalidOperationException("Application access changed. Reopen Settings to review it.");
        app.Assistant.Apply(draft);
    }

    private static ComboBox Access(string id, string name, McpAccess[] choices)
    {
        var policy = new ComboBox { ItemsSource = choices, Width = 130 }.Id(id);
        AutomationProperties.SetName(policy, name);
        return policy;
    }

    private static async Task<string?> PickApplication(Window owner)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose the assistant application",
            FileTypeFilter = OperatingSystem.IsWindows()
                ? [new FilePickerFileType("Application") { Patterns = ["*.exe"] }] : null
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    private static async Task<McpRule[]?> Rules(Window owner, McpRule[] source, Func<Window, Task<string?>> choose)
    {
        var dialog = Panel("AI application rules", out var body, 520);
        body.Children.Add(Label("Choose the application that starts BoostSSH. Always allows it to connect without asking. Never blocks it. Prompt asks you first."));
        var list = new ListBox { Height = 190 }.Id("McpRuleList");
        AutomationProperties.SetName(list, "Application rules");
        var policy = Access("McpAccess", "Selected application access", [McpAccess.Always, McpAccess.Never, McpAccess.Prompt]);
        var remove = Action("Remove", "McpRemoveRule", () =>
        {
            if (list.SelectedIndex >= 0) list.Items.RemoveAt(list.SelectedIndex);
        });
        var add = Action("Add application…", "McpAddRule", async () =>
        {
            try
            {
                var path = await choose(dialog);
                if (path == null) return;
                var match = list.Items.OfType<ListBoxItem>().FirstOrDefault(item =>
                    string.Equals(((McpRule)item.Tag!).Path, path, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                list.SelectedItem = match ?? AddRule(new(path, McpAccess.Prompt));
                list.ScrollIntoView(list.SelectedIndex);
            }
            catch (Exception) { await Warn(dialog, "Choose a local application file."); }
        });

        ListBoxItem AddRule(McpRule rule)
        {
            var item = new ListBoxItem();
            UpdateRule(item, rule);
            list.Items.Add(item);
            return item;
        }
        static void UpdateRule(ListBoxItem item, McpRule rule)
        {
            item.Tag = rule;
            item.Content = new StackPanel
            {
                Children = { Label($"{Path.GetFileName(rule.Path)} · {rule.Access}", 14, true), Label(rule.Path, 12) }
            };
        }
        void Selection()
        {
            var rule = (list.SelectedItem as ListBoxItem)?.Tag as McpRule;
            policy.IsEnabled = remove.IsEnabled = rule != null;
            policy.SelectedItem = rule?.Access;
        }
        list.SelectionChanged += (_, _) => Selection();
        policy.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is ListBoxItem { Tag: McpRule rule } item &&
                policy.SelectedItem is McpAccess access && rule.Access != access)
                UpdateRule(item, new McpRule(rule.Path, access));
        };
        foreach (var rule in source) AddRule(rule);
        list.SelectedIndex = 0;
        Selection();
        body.Children.Add(list);
        body.Children.Add(Across(Row(add, remove), policy));
        body.Children.Add(Label("Use Done to return, then Save in Settings to apply these rules.", 13));
        body.Children.Add(Actions(Action("Done", "McpRulesDone", () =>
            dialog.Close(list.Items.OfType<ListBoxItem>().Select(item => (McpRule)item.Tag!).ToArray()), true),
            Cancel(dialog)));
        return await dialog.ShowDialog<McpRule[]?>(owner);
    }

    private static Button Cancel(Window dialog)
    {
        var cancel = Action("Cancel", "Cancel", dialog.Close);
        cancel.IsCancel = true;
        return cancel;
    }

    private static async Task<McpAlias[]?> Connections(Window owner, McpAlias[] source, Account account)
    {
        var dialog = Panel("Shared SSH connections", out var body, 500);
        var state = account.State;
        var draft = source.Where(x => state.Connections.Any(p => p.Protocol == "ssh" && p.Id == x.ConnectionId))
            .ToDictionary(x => x.ConnectionId, x => x.Name);
        var list = new ListBox { Height = 210 }.Id("McpConnectionList");
        AutomationProperties.SetName(list, "Saved SSH connections");
        foreach (var connection in state.Connections.Where(x => x.Protocol == "ssh")
                     .OrderBy(x => x.DisplayName(), StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new ListBoxItem { Tag = connection };
            Refresh(item);
            list.Items.Add(item);
        }
        void Refresh(ListBoxItem item)
        {
            var p = (Sync.SyncedConnection)item.Tag!;
            var name = p.DisplayName() == p.Host ? p.Host : $"{p.DisplayName()} · {p.Host}";
            item.Content = new StackPanel
            {
                Children = { Label(name, 14, true), Label(draft.TryGetValue(p.Id, out string? alias)
                    ? $"Shared as {alias}" : "Not shared", 13) }
            };
        }
        body.Children.Add(Label("Give a connection an alias to share it. Assistants see the alias. Clear it to stop sharing."));
        var field = Field("Alias for assistants", "McpAlias");
        var clear = Action("Clear", "McpUnshare", () => field.Text = "");
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is ListBoxItem { Tag: Sync.SyncedConnection profile })
                field.Text = draft.GetValueOrDefault(profile.Id, "");
        };
        field.MaxLength = 128;
        field.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty) return;
            if (list.SelectedItem is not ListBoxItem { Tag: Sync.SyncedConnection profile } item) return;
            var text = field.Text?.Trim() ?? "";
            if (text.Length == 0) draft.Remove(profile.Id);
            else draft[profile.Id] = text;
            Refresh(item);
        };
        if (list.ItemCount == 0) body.Children.Add(Label("Save an SSH connection to share it here."));
        else
        {
            list.SelectedIndex = 0;
            body.Children.Add(list);
            body.Children.Add(Label("Alias for the selected connection"));
            body.Children.Add(Across(field, clear));
        }
        body.Children.Add(Label("Use Done to return, then Save in Settings to apply your choices.", 13));
        body.Children.Add(Actions(Action("Done", "McpAliasesDone", async () =>
        {
            if (draft.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != draft.Count)
            {
                await Warn(dialog, "Each connection needs a different alias.");
                return;
            }
            dialog.Close(draft.Select(p => new McpAlias(p.Key, p.Value)).ToArray());
        }, true), Cancel(dialog)));
        return await dialog.ShowDialog<McpAlias[]?>(owner);
    }
}
