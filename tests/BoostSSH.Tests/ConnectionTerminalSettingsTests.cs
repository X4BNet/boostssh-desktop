using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class ConnectionTerminalSettingsTests
{
    private static string Add(SyncState state)
    {
        string id = Guid.NewGuid().ToString();
        state.Upsert(new SyncedConnection(id, "Test", "server.invalid"));
        new ConnectionTerminalProfile(false, []).Save(state, id);
        return id;
    }

    [Fact]
    public void FirstEditCopiesGlobalSettingsAndThenRemainsIndependent()
    {
        var state = SyncState.CreateLocal();
        state.SetPreference("terminal:theme", "1");
        state.SetPreference("terminal:keyboard_layout", "android-order");
        string id = Add(state);
        Assert.Empty(ConnectionTerminalProfile.Read(state, id).Values);
        state.SetPreference("terminal:margin", "12");
        var original = TerminalPreferences.Read(state, 17, id);
        (original with { Size = 21 }).ApplyChanges(state, original, id);
        var profile = ConnectionTerminalProfile.Read(state, id);
        Assert.Equal("android-order", profile.Values["keyboard_layout"]);
        Assert.Equal("21", profile.Values["desktop_font_size"]);
        Assert.Equal("8", profile.Values["font_size"]);
        Assert.Equal("12", profile.Values["margin"]);
        Assert.Null(state.GetPreference("terminal:desktop_font_size"));
        state.SetPreference("terminal:margin", "4");
        state.SetPreference("terminal:theme", "5");
        Assert.Equal(original with { Size = 21 }, TerminalPreferences.Read(state, 15, id));
        new ConnectionTerminalProfile(true, profile.Values).Save(state, id);
        Assert.Equal(5, TerminalPreferences.Read(state, 15, id).Theme);
        new ConnectionTerminalProfile(false, profile.Values).Save(state, id);
        Assert.Equal(1, TerminalPreferences.Read(state, 15, id).Theme);
    }

    [Fact]
    public void SnapshotSurvivesVaultAndBackupRoundTripsAndIsDeletedWithConnection()
    {
        var state = SyncState.CreateLocal();
        string id = Add(state);
        var before = TerminalPreferences.Read(state, 15, id);
        (before with { Font = TerminalPreferences.Fonts[2].Value, Size = 22 }).ApplyChanges(state, before, id);
        string encoded = state.GetPreference(ConnectionTerminalProfile.Key(id))!;
        var reopened = SyncState.Import(state.Export());
        Assert.Equal(encoded, reopened.GetPreference(ConnectionTerminalProfile.Key(id)));
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) BackupRows.Write(state, writer, 1024 * 1024, TestContext.Current.CancellationToken);
        stream.Position = 0;
        var restored = BackupRows.Merge(SyncState.CreateLocal(), stream, TestContext.Current.CancellationToken);
        Assert.Equal(encoded, restored.GetPreference(ConnectionTerminalProfile.Key(id)));
        restored.DeleteConnection(id);
        Assert.Null(restored.GetPreference(ConnectionTerminalProfile.Key(id)));
    }

    [Fact]
    public void BrokerNegotiatesTheConnectionSnapshot()
    {
        using var fixture = new ProfileFixture();
        using var broker = new CredentialBroker(fixture.Store);
        broker.Account.Edit(state =>
        {
            string id = Add(state);
            new ConnectionTerminalProfile(false, new() { ["type"] = "vt100", ["utf8"] = "false", ["theme"] = "1" }).Save(state, id);
        });
        var target = Assert.Single(broker.Account.State.Connections);
        var id = Guid.NewGuid();
        var ticket = broker.Issue(new(id, target, broker.View().Revision));
        var open = broker.Redeem(new(Op.Open, id, ticket));
        Assert.Equal("vt100", open.Start!.TerminalType);
        Assert.False(open.Start.Utf8);
        Assert.Equal(1, open.Start.Theme);
    }

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);
    private static void Click(Window window, string id)
    {
        Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task ConnectionCheckboxSavesScopeWithoutTakingAnEarlySnapshot()
    {
        using var desktop = new WindowTests.Desktop();
        var target = new SyncedConnection(Guid.NewGuid().ToString(), "Test", "server.invalid");
        desktop.Account.Edit(state => state.Upsert(target));
        var edit = Editors.Profile(desktop.Main, desktop.Account, target);
        Dispatcher.UIThread.RunJobs();
        var dialog = Assert.Single(desktop.Main.OwnedWindows);
        var scope = Find<CheckBox>(dialog, "ConnectionTerminalSettings");
        Assert.False(scope.IsChecked);
        scope.IsChecked = true;
        Click(dialog, "SaveProfile");
        Assert.True(await edit);
        var profile = ConnectionTerminalProfile.Read(desktop.Account.State, target.Id);
        Assert.False(profile.UseGlobal);
        Assert.Empty(profile.Values);
    }

    [AvaloniaFact]
    public void SessionMenuSavesTheConnectionAndGlobalEditsDoNotReplaceItsFont()
    {
        using var desktop = new WindowTests.Desktop();
        string connection = "";
        desktop.Account.Edit(state => connection = Add(state));
        var id = Guid.NewGuid();
        desktop.App.Dispatch(new(Op.Attached, id, Address: new("SSH", "server.invalid", Guid.Parse(connection))));
        Dispatcher.UIThread.RunJobs();
        var session = desktop.App.Windows.Values.SelectMany(w => w.LiveSessions).Single(s => s.Id == id);
        try
        {
            TerminalMenu.Open(session.Window);
            TerminalMenu.Invoke(session.Window, "TerminalSettings");
            var dialog = Assert.Single(session.Window.OwnedWindows);
            dialog.Width = 390;
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            var font = Find<ComboBox>(dialog, "TerminalFont");
            var preview = Find<BoostSSH.TerminalView.TerminalControl>(dialog, "TerminalPreview");
            Assert.True(preview.TranslatePoint(default, dialog)!.Value.Y > font.TranslatePoint(default, dialog)!.Value.Y);
            Find<NumericUpDown>(dialog, "TerminalFontSize").Value = 23;
            Find<ComboBox>(dialog, "TerminalFont").SelectedIndex = 6;
            Click(dialog, "SaveTerminalSettings");
            Assert.Empty(session.Window.OwnedWindows);
            Assert.Equal(23, session.View.FontSize);
            desktop.App.Configure(desktop.App.Options with { Font = 18 }, desktop.App.TerminalOptions with { Size = 18 });
            Assert.Equal(23, session.View.FontSize);
            Assert.Equal(TerminalPreferences.Fonts[6].Typeface, session.View.FontFamily);
        }
        finally { session.Window.Remove(session); }
    }
}
