using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using static BoostSSH.Ui;

namespace BoostSSH;

internal static class AgentPrompt
{
    // Process filenames and WSL claims are external input. Strip control and
    // directional formatting characters before placing them beside trusted UI.
    internal static string Display(string value) => string.Concat(value.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '�' : c));

    public static async Task<AgentCallerAnswer> Ask(Window owner, AgentCallerRequest request,
        CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return new();
        var dialog = Panel("SSH agent request", out var body, 570);
        var caller = request.Chain[0];
        string app = Display(caller.Name);
        bool signing = request.Operation == "Sign";
        body.Children.Add(Section(signing ? $"Allow {app} to sign with this key?" :
            $"Allow {app} to list your public SSH keys?"));
        if (signing)
        {
            var fingerprint = Label(request.KeyId, 13).Id("AgentFingerprint");
            fingerprint.FlowDirection = FlowDirection.LeftToRight;
            body.Children.Add(fingerprint);
            body.Children.Add(Label("Approve only if you started this request. The agent cannot verify the destination.", 13));
        }
        if (request.Wsl)
        {
            body.Children.Add(Label("WSL relay. Windows can verify the relay only.", 14, true));
            if (!string.IsNullOrWhiteSpace(request.WslInfo))
                body.Children.Add(Label("Reported by WSL · " + Display(request.WslInfo), 13).Id("AgentWslInfo"));
        }
        if (request.Trusted) body.Children.Add(Label("Started in a trusted shell."));
        if (request.Restricted) body.Children.Add(Label("Windows reports a restricted client."));
        if (request.Incomplete)
            body.Children.Add(Label("Part of this application's launch history is unavailable.").Id("AgentUnknown"));
        body.Children.Add(Label("Select the application or process group for this decision.", 13));
        var tree = new TreeView { MaxHeight = 193, AutoScrollToSelectedItem = true }.Id("AgentProcessTree");
        AutomationProperties.SetName(tree, "Requesting application and parents");
        var nodes = new TreeViewItem[request.Chain.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            var node = request.Chain[i];
            string caption = $"{Display(node.Name)}  ·  PID {node.Pid}";
            if (node.Assistant is { } assistant) caption += "  ·  AI / " + assistant;
            if (i == 0) caption += "  ·  Requester";
            if (i == request.Suggested) caption += "  ·  Suggested";
            nodes[i] = new TreeViewItem
            {
                Header = Label(caption, 13, i == request.Suggested), IsExpanded = true, Tag = i
            }.Id("AgentGroup" + i);
            AutomationProperties.SetName(nodes[i], caption);
            if (i > 0) nodes[i].Items.Add(nodes[i - 1]);
        }
        tree.Items.Add(nodes[^1]);
        body.Children.Add(tree);
        var path = Label("", 13).Id("AgentTarget");
        path.FlowDirection = FlowDirection.LeftToRight;
        var remember = Check("Remember this decision on this PC", "AgentRemember", false);
        remember.IsEnabled = request.CanRemember;
        var hint = Label("", 13);
        hint.Classes.Add("muted");
        body.Children.Add(path);
        body.Children.Add(remember);
        body.Children.Add(hint);
        int selected = request.Suggested;

        void Update()
        {
            selected = tree.SelectedItem is TreeViewItem { Tag: int index } ? index : 0;
            path.Text = Display(request.Chain[selected].Path);
            hint.Text = !request.CanRemember ? "Only this request can be approved." :
                selected == 0 ? "Remembered approvals apply to this client and operation. A block covers this application." :
                $"Remembered approvals cover this operation by {app} under this group. A block covers the group and all its children.";
        }

        void Decide(bool allow) =>
            dialog.Close(new AgentCallerAnswer(allow, selected, remember.IsEnabled && remember.IsChecked == true));
        tree.SelectionChanged += (_, _) => Update();
        var deny = Action("Deny", "AgentDeny", () => Decide(false));
        var allow = Action("Allow once", "AgentAllow", () => Decide(true), true);
        remember.IsCheckedChanged += (_, _) =>
        {
            allow.Content = remember.IsChecked == true ? "Allow and remember" : "Allow once";
            deny.Content = remember.IsChecked == true ? "Block and remember" : "Deny";
        };
        body.Children.Add(Actions(deny, allow));
        dialog.Opened += (_, _) =>
        {
            tree.SelectedItem = nodes[request.Suggested];
            Update();
            deny.Focus();
        };
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(90));
        using var timeout = lifetime.Token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        var answer = await dialog.ShowDialog<AgentCallerAnswer?>(owner);
        return lifetime.IsCancellationRequested ? new() : answer ?? new();
    }

    private static async Task<string?> ChooseApplication(Window dialog)
    {
        var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose an application", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Windows application") { Patterns = ["*.exe"] }]
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<AgentCallerPolicy?> Settings(Window owner, AgentCallerPolicy current,
        Func<Window, Task<string?>>? chooseApplication = null)
    {
        var dialog = Panel("SSH agent access", out var body, 565);
        body.Children.Add(Section("Which applications can use the agent?"));
        var mode = new ComboBox
        {
            ItemsSource = new[] { "Ask about unknown applications", "Allow listed applications only",
                "Allow applications except blocked ones", "Skip application checks, keep explicit blocks" },
            SelectedIndex = (int)current.Mode,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        }.Id("AgentMode");
        AutomationProperties.SetName(mode, "Application filtering");
        var trusted = Check("Require a trusted shell opened by BoostSSH", "AgentTrustedOnly", current.TrustedOnly);
        var ai = Check("Block recognized AI tools and their children", "AgentBlockAi", current.BlockAi);
        var codex = Check("Block Codex and its children", "AgentBlockCodex", current.BlockCodex);
        var sandbox = Check("Block recognized Codex sandboxes", "AgentBlockSandbox", current.BlockSandbox);
        var restricted = Check("Block restricted and AppContainer clients", "AgentBlockRestricted", current.BlockRestricted);
        body.Children.Add(mode);
        var rules = new ListBox { MaxHeight = 132, MinHeight = 40 }.Id("AgentRules");
        AutomationProperties.SetName(rules, "Application rules");
        var policy = current;
        var note = Label("Blocks override approvals. AI and Codex blocks also reject incomplete launch histories " +
            "outside trusted shells. Each restriction above blocks WSL relays.", 13);
        note.Classes.Add("muted");
        var protections = new StackPanel { Children = { trusted, ai, codex, sandbox, restricted, note } };
        body.Children.Add(protections);
        body.Children.Add(UiDivider());
        body.Children.Add(Section("Remembered and added rules"));
        body.Children.Add(rules);
        var children = Check("Include children when adding an application", "AgentChildren", true);
        body.Children.Add(children);

        void Refresh()
        {
            rules.Items.Clear();
            foreach (var rule in policy.Rules ?? [])
            {
                var scope = rule.Children ? " and children" : "";
                string title = (rule.Allow ? "Allow " : "Block ") + Display(Path.GetFileName(rule.Path)) + scope;
                string description = Display(rule.Path);
                if (rule.Operation != null)
                {
                    title += $" · {rule.Operation} · {Display(Path.GetFileName(rule.Client!))}";
                    if (!string.IsNullOrEmpty(rule.KeyId)) description += "\n" + rule.KeyId;
                }
                if (rule.Assistant != null) description += "\nUnder " + Display(rule.Assistant);
                var row = new StackPanel { Children = { Label(title, 14, true), Label(description, 12) } };
                rules.Items.Add(new ListBoxItem { Content = row, Tag = rule });
            }
            if (rules.Items.Count == 0) rules.Items.Add(new ListBoxItem { Content = "No saved application rules", IsEnabled = false });
        }
        async Task Add(bool allow)
        {
            body.IsEnabled = false;
            try
            {
                if (await (chooseApplication ?? ChooseApplication)(dialog) is not string path) return;
                bool include = children.IsChecked == true;
                var rule = await Task.Run(() => AgentCallerRule.ForApp(path, allow, include));
                policy = policy.WithRule(rule);
                Refresh();
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            {
                await Warn(dialog, "Cannot verify this executable. Choose a readable application on this PC.");
            }
            finally { body.IsEnabled = true; }
        }

        Refresh();
        body.Children.Add(Actions(
            Action("Allow app…", "AgentAddAllow", () => _ = Add(true)),
            Action("Block app…", "AgentAddBlock", () => _ = Add(false)),
            Action(Strings.Get("Remove"), "AgentRemove", () =>
            {
                if (rules.SelectedItem is ListBoxItem { Tag: AgentCallerRule rule })
                {
                    policy = policy with { Rules = policy.Rules!.Where(r => r != rule).ToArray() };
                    Refresh();
                }
            })));
        body.Children.Add(Actions(Action(Strings.Get("Cancel"), "AgentCancel", dialog.Close),
            Action(Strings.Get("Save"), "AgentSave", () => dialog.Close(policy with
            {
                Mode = (AgentCallerMode)mode.SelectedIndex, TrustedOnly = trusted.IsChecked == true,
                BlockAi = ai.IsChecked == true, BlockCodex = codex.IsChecked == true,
                BlockSandbox = sandbox.IsChecked == true, BlockRestricted = restricted.IsChecked == true
            }), true)));
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        return await dialog.ShowDialog<AgentCallerPolicy?>(owner);
    }
}
