using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;

namespace BoostSSH.Tests;

public sealed class SettingsWindowTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);
    private static void Click(Window window, string id)
    {
        Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }
    private static void Select(Window window, string id)
    {
        Find<TabControl>(window, "SettingsTabs").SelectedItem = Find<TabItem>(window, id);
        Pump();
    }

    [AvaloniaFact]
    public void SettingsTabsStayOnOneLineAndKeepTheFooterVisible()
    {
        using var desktop = new WindowTests.Desktop();
        Click(desktop.Main, "Settings");
        var window = Assert.Single(desktop.Main.OwnedWindows);
        Assert.False(window.CanResize);
        Assert.InRange(window.Width, 760, 900);
        var tabs = Find<TabControl>(window, "SettingsTabs");
        var pages = tabs.ItemsSource!.Cast<TabItem>().ToArray();
        Assert.Equal(new[] { "General", "Terminal", "Security", "SSH agent", "Sync & backup", "AI assistants" }, pages.Select(p => p.Header));
        double? top = null;
        foreach (var page in pages)
        {
            tabs.SelectedItem = page;
            Pump();
            var point = page.TranslatePoint(default, window)!.Value;
            top ??= point.Y;
            Assert.Equal(top.Value, point.Y, 1);
            Assert.InRange(page.FontSize, 13, 15);
            var save = Find<Button>(window, "SaveSettings");
            var origin = save.TranslatePoint(default, window)!.Value;
            Assert.True(origin.Y + save.Bounds.Height <= window.ClientSize.Height + 1);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetAutomationId(b) == "Logs");
        }
        Assert.True(Find<Button>(desktop.Main, "Logs").IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public async Task TerminalPreviewCancelsCleanlyAndSaveUpdatesTheRunningSession()
    {
        using var desktop = new WindowTests.Desktop();
        var session = desktop.Attach(Guid.NewGuid());
        Assert.Equal(2, (await desktop.Read(Op.Theme).WaitAsync(TimeSpan.FromSeconds(3))).A);
        var before = desktop.Account.State.Export();
        Click(desktop.Main, "Settings");
        var window = Assert.Single(desktop.Main.OwnedWindows);
        Select(window, "SettingsTerminal");
        Find<ComboBox>(window, "TerminalTheme").SelectedIndex = 2;
        Find<ComboBox>(window, "TerminalFont").SelectedIndex = 6;
        Find<NumericUpDown>(window, "TerminalFontSize").Value = 20;
        Find<NumericUpDown>(window, "TerminalMargin").Value = 9;
        Pump();
        Assert.Equal(0xfdf6e3, Find<TerminalControl>(window, "TerminalPreview").Snapshot!.Background);
        Assert.Equal(20, Find<TerminalControl>(window, "TerminalPreview").FontSize);
        Assert.Equal(before, desktop.Account.State.Export());
        Assert.Equal(15, session.View.FontSize);
        Click(window, "Cancel");
        Assert.Equal(before, desktop.Account.State.Export());

        Click(desktop.Main, "Settings");
        window = Assert.Single(desktop.Main.OwnedWindows);
        Select(window, "SettingsTerminal");
        Find<ComboBox>(window, "TerminalTheme").SelectedIndex = 2;
        Find<ComboBox>(window, "TerminalFont").SelectedIndex = 6;
        Find<NumericUpDown>(window, "TerminalFontSize").Value = 20;
        Find<NumericUpDown>(window, "TerminalMargin").Value = 9;
        Find<ComboBox>(window, "TerminalBackspace").SelectedIndex = 1;
        Click(window, "SaveSettings");
        Assert.Empty(desktop.Main.OwnedWindows);
        Assert.Equal("4", desktop.Account.State.GetPreference("terminal:theme"));
        Assert.Equal(TerminalPreferences.Fonts[6].Value, desktop.Account.State.GetPreference("terminal:font"));
        Assert.Null(desktop.Account.State.GetPreference("terminal:font_size"));
        Assert.Equal(20, session.View.FontSize);
        Assert.Equal(9, session.View.TerminalMargin);
        Assert.Equal(8, session.View.BackspaceCharacter);
        Assert.Equal(4, (await desktop.Read(Op.Theme).WaitAsync(TimeSpan.FromSeconds(3))).A);
    }

    [AvaloniaFact]
    public void EveryBundledFontResolvesToItsOwnEmbeddedFamily()
    {
        using var desktop = new WindowTests.Desktop();
        foreach (var font in TerminalPreferences.Fonts.Skip(1))
        {
            var face = new Typeface(font.Typeface).GlyphTypeface;
            Assert.Equal(font.Family, face.FamilyName);
        }
    }

    [AvaloniaFact]
    public void ConflictingSyncKeepsTheDraftAndAllowsReviewBeforeRetry()
    {
        using var desktop = new WindowTests.Desktop();
        desktop.Account.Edit(state => state.SetPreference("terminal:theme", "2"));
        Click(desktop.Main, "Settings");
        var window = Assert.Single(desktop.Main.OwnedWindows);
        Select(window, "SettingsTerminal");
        Find<ComboBox>(window, "TerminalTheme").SelectedIndex = 2;
        Find<NumericUpDown>(window, "TerminalFontSize").Value = 20;
        desktop.Account.Edit(state => state.SetPreference("terminal:theme", "5"));
        Click(window, "SaveSettings");
        var warning = Assert.Single(window.OwnedWindows);
        Assert.Contains(warning.GetVisualDescendants().OfType<TextBlock>(), text =>
            text.Text?.Contains("changed on another device", StringComparison.Ordinal) == true);
        Assert.Equal("5", desktop.Account.State.GetPreference("terminal:theme"));
        Assert.Equal(15, desktop.App.Options.Font);
        Assert.Equal(20, Find<NumericUpDown>(window, "TerminalFontSize").Value);
        Click(warning, "OK");
        Assert.True(Find<Button>(window, "SaveSettings").IsEnabled);
        Find<ComboBox>(window, "TerminalTheme").SelectedIndex = 5;
        Click(window, "SaveSettings");
        Assert.Empty(desktop.Main.OwnedWindows);
        Assert.Equal("5", desktop.Account.State.GetPreference("terminal:theme"));
        Assert.Equal(20, desktop.App.Options.Font);
    }

    [Fact]
    public void PreferenceEditsMergeUnrelatedSyncAndRejectConflictingAppearanceChanges()
    {
        var state = SyncState.CreateLocal();
        state.SetPreference("terminal:theme", "2");
        var original = TerminalPreferences.Read(state, 15);
        state.SetPreference("terminal:backspace", "8");
        (original with { Theme = 4 }).ApplyChanges(state, original);
        Assert.Equal("8", state.GetPreference("terminal:backspace"));
        Assert.Equal("4", state.GetPreference("terminal:theme"));
        state.SetPreference("terminal:theme", "5");
        Assert.Throws<InvalidOperationException>(() => (original with { Theme = 4 }).ApplyChanges(state, original));
        Assert.Equal("5", state.GetPreference("terminal:theme"));
        state.SetPreference("terminal:font", TerminalPreferences.Fonts[1].Value);
        var before = state.Export();
        Assert.Throws<InvalidOperationException>(() => (original with { Theme = 5, Font = TerminalPreferences.Fonts[2].Value }).ApplyChanges(state, original));
        Assert.Equal(before, state.Export());
    }

    [Fact]
    public void BrokerLaunchAndRecoveryKeepTheNegotiatedTerminalOptions()
    {
        using var profile = new ProfileFixture();
        using var broker = new CredentialBroker(profile.Store);
        broker.Account.Edit(state =>
        {
            state.SetPreference("terminal:type", "vt100"); state.SetPreference("terminal:utf8", "false");
            state.SetPreference("terminal:theme", "1");
            state.Upsert(new SyncedConnection(Guid.NewGuid().ToString(), "Test", "server.invalid", Username: "operator"));
        });
        var target = Assert.Single(broker.Account.State.Connections);
        var id = Guid.NewGuid();
        var ticket = broker.Issue(new(id, target, broker.View().Revision));
        var open = broker.Redeem(new(Op.Open, id, ticket));
        Assert.Equal("vt100", open.Start!.TerminalType);
        Assert.False(open.Start.Utf8);
        Assert.Equal(1, open.Start.Theme);
        var attached = Supervisor.SessionHeader(open);
        Assert.Equal("vt100", attached.Address!.TerminalType);
        Assert.False(attached.Address.Utf8);
        Assert.Equal(1, attached.Address.Theme);
    }

    [Fact]
    public void InvalidSyncedTerminalPreferencesUseSafeDefaultsAndLimits()
    {
        var state = SyncState.CreateLocal();
        state.SetPreference("terminal:theme", "-1");
        state.SetPreference("terminal:font", "../../outside.ttf");
        state.SetPreference("terminal:type", "unknown-terminal");
        state.SetPreference("terminal:margin", "500");
        state.SetPreference("terminal:bell_mode", "-3");
        state.SetPreference("terminal:backspace", "9");
        state.SetPreference("terminal:utf8", "0");
        var options = TerminalPreferences.Read(state, double.NaN);
        Assert.Equal(new TerminalPreferences(Margin: 100, Utf8: false), options);
        state.SetPreference("terminal:margin", "invalid");
        state.SetPreference("terminal:theme", "invalid");
        state.SetPreference("terminal:bell_mode", "invalid");
        Assert.Equal(0, TerminalPreferences.Read(state, 3).Margin);
        Assert.Equal(8, TerminalPreferences.Read(state, 3).Size);
        Assert.Equal(42, TerminalPreferences.Read(state, 60).Size);
        Assert.Equal(TerminalPreferences.Fonts[0], (options with { Font = "missing" }).SelectedFont);
    }
}
