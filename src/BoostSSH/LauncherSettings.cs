using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class Launcher
{
    private async void Settings()
    {
        var dialog = new Window
        {
            Title = Strings.Get("Settings"), Width = 880, Height = 680, MaxHeight = 740,
            MinWidth = 320, CanResize = false, CanMaximize = false, CanMinimize = false,
            ShowInTaskbar = false, FlowDirection = Ui.Direction, WindowStartupLocation = WindowStartupLocation.CenterOwner
        }.Id("SettingsDialog");
        var initial = app.Options;
        var general = new StackPanel { Spacing = 12 };
        general.Children.Add(Section(Strings.Get("Windows & tabs")));
        var tabs = Check(Strings.Get("Open connections as tabs"), "Tabs", initial.Tabs);
        var compact = Check("Show only icons on inactive tabs when space is tight", "CompactTabs", initial.CompactTabs);
        ToolTip.SetTip(compact, "The active tab always keeps its label. Hover over any tab to see its destination.");
        var ask = Check(Strings.Get("Ask before disconnecting"), "AskBeforeClosing", initial.Ask);
        var pq = Check("Require post-quantum SSH key exchange", "PQ", initial.PqOnly);
        var dark = Check(Strings.Get("Use dark theme"), "Dark", app.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);
        foreach (Control control in new Control[] { tabs, compact, ask }) general.Children.Add(control);
        general.Children.Add(UiDivider());
        general.Children.Add(Section(Strings.Get("Appearance")));
        general.Children.Add(dark);
        var searchConnections = Check("Show saved connections in PowerToys search", "SearchConnections", initial.SearchConnections);
        searchConnections.IsVisible = OperatingSystem.IsWindows();
        ToolTip.SetTip(searchConnections, "Publishes connection names, destinations, usernames and groups on this PC. Credentials stay in BoostSSH. Hidden while PIN-locked.");
        if (OperatingSystem.IsWindows())
        {
            general.Children.Add(UiDivider());
            general.Children.Add(Section("PowerToys"));
            general.Children.Add(searchConnections);
            PowerToysSettings(dialog, general, searchConnections);
        }
        static WrapPanel Options(params Control[] buttons)
        {
            var panel = Actions(buttons);
            panel.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Margin = default;
            return panel;
        }
        var security = new StackPanel { Spacing = 12 };
        security.Children.Add(Section(Strings.Get("SSH connections")));
        security.Children.Add(pq);
        security.Children.Add(UiDivider());
        security.Children.Add(Section(Strings.Get("App lock")));
        var lockStatus = Label("", 13).Id("AppLockStatus");
        void RefreshLock() => lockStatus.Text = app.Store.Get<LockCode>("pin") == null
            ? "No app PIN is set on this PC."
            : "BoostSSH locks on launch and after one minute in the background.";
        RefreshLock();
        security.Children.Add(lockStatus);
        security.Children.Add(Options(Action("Configure app lock…", "Security", async () =>
        {
            await Security(dialog);
            RefreshLock();
        })));
        var terminal = new TerminalSettingsPage(app.TerminalOptions, dialog);
        dialog.Closed += (_, _) => terminal.Dispose();
        var agent = new AgentSettingsHost(dialog, Account);

        var backup = new StackPanel { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        backup.Children.Add(Section(Strings.Get("Encrypted backup files")));
        backup.Children.Add(Options(Action(Strings.Get("Import…"), "Import", () => Backup(dialog, false)),
            Action(Strings.Get("Export…"), "Export", () => Backup(dialog, true))));
        backup.Children.Add(UiDivider());
        backup.Children.Add(Section("Google Drive"));
        var driveStatus = Label(Account.Status, 13).Id("DriveStatus");
        driveStatus.Classes.Add("muted");
        backup.Children.Add(driveStatus);
        var signOut = Action(Strings.Get("Sign out"), "SignOut", async () =>
        {
            try { Account.SignOut(); dialog.Close(); }
            catch (Exception e) { await Warn(dialog, e.Message); }
        });
        var connectDrive = Action(Strings.Get("Connect Google Drive…"), "ConnectDrive", async () => await SyncFrom(dialog));
        var recover = Action(Strings.Get("Recover…"), "RecoverLinked", async () =>
        {
            var code = await Ask(dialog, "Recover linked vault", "Current recovery code for this Google Drive vault", true);
            if (string.IsNullOrWhiteSpace(code)) return;
            if (await Choose(dialog, "Confirm recovery",
                "Reopen the same vault and merge saved local changes? This will sync those changes to your other devices.",
                "Recover", "Cancel") != "Recover") return;
            try
            {
                await RunDriveSync(dialog, code);
                if (!dialog.IsVisible) return;
                dialog.Close();
                if (Account.State.Conflicts.Count > 0) await Review();
            }
            catch (Exception e) { await Warn(dialog.IsVisible ? dialog : this, Account.Failure(e)); }
        });
        void RefreshDrive()
        {
            driveStatus.Text = Account.Status;
            connectDrive.IsEnabled = Account.SigningIn || !Account.Busy;
            connectDrive.Content = Account.SigningIn ? Strings.Get("Cancel sign-in") :
                Account.State.IsLinked && Account.CanSignOut ? Strings.Get("Sync now") : Strings.Get("Connect Google Drive…");
            signOut.IsEnabled = Account.CanSignOut;
            recover.IsEnabled = Account.State.IsLinked && !Account.Busy;
        }
        RefreshDrive();
        Account.Changed += RefreshDrive;
        dialog.Closed += (_, _) => Account.Changed -= RefreshDrive;
        backup.Children.Add(Options(connectDrive, recover, signOut));

        var assistants = new McpSettingsPage(dialog, app);
        static TabItem Page(string name, string id, Control content) => new TabItem
        {
            Header = Strings.Get(name), Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = new Border { Padding = new Thickness(24, 20), Child = content }
            }
        }.Id(id);
        var agentTab = Page("SSH agent", "SettingsAgent", agent.Body);
        var navigation = new TabControl
        {
            ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel
                { Orientation = Orientation.Horizontal }),
            ItemsSource = new[]
            {
                Page("General", "SettingsGeneral", general),
                Page("Terminal", "SettingsTerminal", terminal.Body),
                Page("Security", "SettingsSecurity", security),
                agentTab,
                Page("Sync & backup", "SettingsSync", backup),
                Page("AI assistants", "SettingsAssistants", assistants.Body)
            },
            SelectedIndex = 0, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        }.Id("SettingsTabs");
        navigation.Classes.Add("settingsTabs");
        navigation.SelectionChanged += async (_, _) =>
        {
            if (navigation.SelectedItem == agentTab) await agent.Load();
        };
        Button save = null!;
        save = Action(Strings.Get("Save"), "SaveSettings", async () =>
        {
            save.IsEnabled = false;
            try
            {
                static bool Keep(bool draft, bool before, bool now) => draft == before ? now : draft;
                var current = app.Options;
                var draft = terminal.Draft;
                var options = current with
                {
                    Tabs = Keep(tabs.IsChecked == true, initial.Tabs, current.Tabs),
                    Ask = Keep(ask.IsChecked == true, initial.Ask, current.Ask),
                    PqOnly = Keep(pq.IsChecked == true, initial.PqOnly, current.PqOnly),
                    Dark = Keep(dark.IsChecked == true, initial.Dark, current.Dark),
                    CompactTabs = Keep(compact.IsChecked == true, initial.CompactTabs, current.CompactTabs),
                    SearchConnections = Keep(searchConnections.IsChecked == true, initial.SearchConnections, current.SearchConnections),
                    Font = draft.Size
                };
                await agent.Save();
                assistants.Save(app);
                app.Configure(options, draft, terminal.Original);
                dialog.Close();
            }
            catch (Exception error) { await Warn(dialog, error.Message); }
            finally { save.IsEnabled = true; }
        }, true);
        var cancel = Action(Strings.Get("Cancel"), "Cancel", dialog.Close);
        cancel.IsCancel = true;
        var footer = new Border { Padding = new Thickness(24, 12), Child = Actions(save, cancel) };
        footer.Classes.Add("footer");
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        layout.Children.Add(navigation);
        Grid.SetRow(footer, 1);
        layout.Children.Add(footer);
        dialog.Content = layout;
        dialog.Opened += (_, _) =>
        {
            var screen = dialog.Screens.ScreenFromWindow(dialog);
            if (screen == null) return;
            dialog.Width = Math.Max(320, Math.Min(880, screen.WorkingArea.Width / screen.Scaling - 32));
            dialog.MaxHeight = Math.Max(320, Math.Min(740, screen.WorkingArea.Height / screen.Scaling - 48));
            dialog.Height = Math.Min(680, dialog.MaxHeight);
        };
        await dialog.ShowDialog(this);
    }
}
