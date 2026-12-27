using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using Desktop = BoostSSH.Tests.WindowTests.Desktop;

namespace BoostSSH.Tests;

public sealed class McpSettingsPageTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == id);

    private static Window Child(Window parent) => Assert.Single(parent.OwnedWindows);

    private static void Click(Window window, string id)
    {
        Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static Window Settings(Desktop d)
    {
        Click(d.Main, "Settings");
        var dialog = Child(d.Main);
        Find<TabControl>(dialog, "SettingsTabs").SelectedItem = Find<TabItem>(dialog, "SettingsAssistants");
        Pump();
        return dialog;
    }

    [AvaloniaFact]
    public void AccessIsOptInLocalAndOnlySavedWithSettings()
    {
        using var d = new Desktop();
        var dialog = Settings(d);
        var enabled = Find<CheckBox>(dialog, "McpEnabled");
        var other = Find<ComboBox>(dialog, "McpUnlisted");
        Assert.False(enabled.IsChecked);
        Assert.Equal(McpAccess.Prompt, other.SelectedItem);
        Assert.Equal(2, other.ItemCount);
        enabled.IsChecked = true;
        other.SelectedItem = McpAccess.Never;
        Click(dialog, "McpConnections");
        var empty = Child(dialog);
        Assert.Empty(empty.GetVisualDescendants().OfType<TextBox>());
        Click(empty, "Cancel");
        Click(dialog, "Cancel");
        Assert.False(d.App.Assistant.Settings.Enabled);
        Assert.Equal(McpAccess.Prompt, d.App.Assistant.Settings.DefaultAccess);

        dialog = Settings(d);
        Find<CheckBox>(dialog, "McpEnabled").IsChecked = true;
        Find<ComboBox>(dialog, "McpUnlisted").SelectedItem = McpAccess.Never;
        Click(dialog, "SaveSettings");
        Assert.True(d.App.Assistant.Settings.Enabled);
        Assert.Equal(McpAccess.Never, d.App.Assistant.Settings.DefaultAccess);
        dialog = Settings(d);
        Assert.True(Find<CheckBox>(dialog, "McpEnabled").IsChecked);
        Assert.Equal(McpAccess.Never, Find<ComboBox>(dialog, "McpUnlisted").SelectedItem);
        Find<CheckBox>(dialog, "McpEnabled").IsChecked = false;
        d.App.Assistant.Apply(McpSettings.Off);
        Click(dialog, "SaveSettings");
        Click(Child(dialog), "OK");
        Assert.Equal(McpAccess.Prompt, d.App.Assistant.Settings.DefaultAccess);
        Click(dialog, "Cancel");
    }

    [AvaloniaFact]
    public void OnlyExplicitUniqueAliasesShareSavedSshConnections()
    {
        using var d = new Desktop();
        var one = new SyncedConnection(Guid.NewGuid().ToString(), "Build", "a.invalid");
        d.Account.Edit(state =>
        {
            state.Upsert(one);
            state.Upsert(new SyncedConnection(Guid.NewGuid().ToString(), "", "z.invalid"));
            state.Upsert(new SyncedConnection(Guid.NewGuid().ToString(), "Local", "shell", Protocol: "local"));
        });
        var dialog = Settings(d);
        Click(dialog, "McpConnections");
        var editor = Child(dialog);
        var list = Find<ListBox>(editor, "McpConnectionList");
        Assert.Equal(2, list.ItemCount);
        var field = Find<TextBox>(editor, "McpAlias");
        field.Text = " Release ";
        list.SelectedIndex = 1;
        Assert.Equal("", field.Text);
        field.Text = "release";
        Click(editor, "McpAliasesDone");
        Click(Child(editor), "OK");
        Click(editor, "McpUnshare");
        list.SelectedIndex = 0;
        Assert.Equal("Release", field.Text);
        Click(editor, "McpAliasesDone");
        Assert.Empty(d.App.Assistant.Settings.Aliases);
        Click(dialog, "SaveSettings");
        Assert.Equal(new McpAlias(one.Id, "Release"), Assert.Single(d.App.Assistant.Settings.Aliases));

        dialog = Settings(d);
        Click(dialog, "McpConnections");
        editor = Child(dialog);
        Assert.Equal("Release", Find<TextBox>(editor, "McpAlias").Text);
        Click(editor, "McpUnshare");
        Click(editor, "McpAliasesDone");
        Click(dialog, "SaveSettings");
        Assert.Empty(d.App.Assistant.Settings.Aliases);
    }

    [AvaloniaFact]
    public void ExplicitProcessRulesCanBeAddedEditedCancelledAndRemoved()
    {
        using var d = new Desktop();
        var owner = new Window();
        var exe = Path.Combine(d.Folder, "app.exe");
        File.WriteAllText(exe, "test fixture");
        var choices = new Queue<string?>([null, exe, exe]);
        var page = new McpSettingsPage(owner, d.App, _ => Task.FromResult(choices.Dequeue()));
        owner.Content = page.Body;
        owner.Show(d.Main);
        Pump();

        Click(owner, "McpRules");
        var editor = Child(owner);
        var access = Find<ComboBox>(editor, "McpAccess");
        Assert.False(access.IsEnabled);
        Click(editor, "McpAddRule");
        Assert.False(access.IsEnabled);
        Click(editor, "McpAddRule");
        Assert.Equal(McpAccess.Prompt, access.SelectedItem);
        access.SelectedItem = McpAccess.Never;
        Click(editor, "McpAddRule");
        Assert.Single(Find<ListBox>(editor, "McpRuleList").Items);
        Assert.Equal(McpAccess.Never, access.SelectedItem);
        Click(editor, "McpRulesDone");
        Click(owner, "McpRules");
        editor = Child(owner);
        Find<ComboBox>(editor, "McpAccess").SelectedItem = McpAccess.Always;
        Click(editor, "McpRulesDone");
        page.Save(d.App);
        var rule = Assert.Single(d.App.Assistant.Settings.Rules);
        Assert.Equal(exe, rule.Path);
        Assert.Equal(McpAccess.Always, rule.Access);
        Assert.NotNull(rule.Digest);
        owner.Close();

        var dialog = Settings(d);
        Click(dialog, "McpRules");
        editor = Child(dialog);
        Click(editor, "McpRemoveRule");
        Click(editor, "Cancel");
        Click(dialog, "McpRules");
        editor = Child(dialog);
        Assert.Equal(McpAccess.Always, Find<ComboBox>(editor, "McpAccess").SelectedItem);
        Click(editor, "McpRemoveRule");
        Click(editor, "McpRulesDone");
        Click(dialog, "SaveSettings");
        Assert.Empty(d.App.Assistant.Settings.Rules);
    }

    [AvaloniaFact]
    public void CodexButtonDisplaysTheResultAndCancelsOnCloseWithoutGrantingAccess()
    {
        using var d = new Desktop();
        var owner = new Window();
        CancellationToken active = default;
        int calls = 0;
        async Task<string> Register(CancellationToken token)
        {
            active = token;
            if (++calls == 1) throw new InvalidOperationException("Check configuration");
            if (calls == 2) throw new IOException("private details");
            if (calls == 3) return "Installed";
            await Task.Delay(Timeout.Infinite, token);
            return "";
        }
        var page = new McpSettingsPage(owner, d.App, register: Register);
        owner.Content = page.Body;
        owner.Show(d.Main);
        Pump();
        var status = Find<TextBlock>(owner, "McpInstallStatus");
        Click(owner, "McpInstall");
        Assert.Equal("Check configuration", status.Text);
        Click(owner, "McpInstall");
        Assert.DoesNotContain("private details", status.Text);
        Click(owner, "McpInstall");
        Assert.Equal("Installed", status.Text);
        Assert.False(d.App.Assistant.Settings.Enabled);
        Click(owner, "McpInstall");
        Assert.False(Find<Button>(owner, "McpInstall").IsEnabled);
        owner.Close();
        Pump();
        Assert.True(active.IsCancellationRequested);
    }
}
