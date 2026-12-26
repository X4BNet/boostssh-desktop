using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public partial class ConnectionIconTests
{
    [Fact]
    public void SharedIconContractUsesTheSameKeysAndCanonicalFormsAsAndroid()
    {
        using var data = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "ConnectionIcons.json")));
        var root = data.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        var id = root.GetProperty("id").GetString()!;
        Assert.Equal(root.GetProperty("connectionKey").GetString(), SyncState.ConnectionIconKey(id));
        Assert.Equal(root.GetProperty("clusterKey").GetString(), SyncState.ConnectionIconKey(id, true));
        var cases = root.GetProperty("cases").EnumerateArray();
        Assert.NotEmpty(cases);
        foreach (var row in cases)
            Assert.Equal(row.GetProperty("canonical").GetString(),
                ConnectionIcon.Decode(row.GetProperty("saved").GetString()).Encode());
    }

    [Fact]
    public void AndroidSymbolAndEmojiBoundaries()
    {
        foreach (var symbol in ConnectionIcon.Symbols.Append(""))
        foreach (var text in new[] { "", "😀", "⭐", "🇦🇺", "👩‍💻", "👍🏽", "👩‍👩‍👧‍👦", "⚙️", "🧪" })
        {
            var value = new ConnectionIcon(symbol, text);
            Assert.Equal(value, ConnectionIcon.Decode(value.Encode()));
        }
        foreach (var key in "#*0123456789")
        {
            Assert.True(ConnectionIcon.ValidEmoji(key + "\u20e3"));
            Assert.True(ConnectionIcon.ValidEmoji(key + "\ufe0f\u20e3"));
            Assert.False(ConnectionIcon.ValidEmoji(key.ToString()));
        }
        foreach (var invalid in new[] { "🇦", "🇦😀", "🇦🇺⭐", "🇦\uD800X", "a", "🏽", "😀😀", "⭐\u200d",
                     "⭐\u0301", "🧪\n", "☀a", "\uD800", new string('x', 65) })
            Assert.False(ConnectionIcon.ValidEmoji(invalid));
        foreach (var saved in new[] { null, "", "server", new string('x', 81), "SERVER|text" })
            Assert.Equal(new ConnectionIcon(), ConnectionIcon.Decode(saved));
        Assert.Equal(new ConnectionIcon("server"), ConnectionIcon.Decode("server|text"));
        Assert.Equal(new ConnectionIcon("", "⭐"), ConnectionIcon.Decode("invalid|⭐"));
    }

    [Fact]
    public void ConnectionAndClusterKeysAreIndependentAndDeletedWithTheirOwner()
    {
        var state = SyncState.CreateLocal();
        string id = Guid.NewGuid().ToString();
        state.Upsert(new SyncedConnection(id, "Server", "test.local"));
        string key = "terminal:connection_icon:" + id;
        new ConnectionIcon().Save(state, id);
        Assert.Null(state.GetPreference(key));
        Assert.Throws<ArgumentException>(() => new ConnectionIcon("server", "text").Save(state, id));
        new ConnectionIcon("folder", "⭐").Save(state, id);
        new ConnectionIcon("none", "🧪").Save(state, id, true);
        Assert.Equal("folder|⭐", state.GetPreference(key));
        Assert.Equal("none|🧪", state.GetPreference("terminal:connection_icon:kube:" + id));
        state.DeleteConnection(id);
        Assert.Null(state.GetPreference(key));
        Assert.Equal(new ConnectionIcon("none", "🧪"), ConnectionIcon.Read(state, id, true));
        state.Upsert(new SyncedConnection(id, "Recreated", "test.local"));
        new ConnectionIcon("network").Save(state, id);
        Assert.Equal("network|", state.GetPreference(key));
        new ConnectionIcon().Save(state, id);
        Assert.Equal("", state.GetPreference(key));
    }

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
        var button = Find<Button>(window, id);
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static void Capture(Window window, string file)
    {
        if (Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") != "1") return;
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(AppContext.BaseDirectory, file + ".png"), PngBitmapEncoderOptions.Default);
    }

    [AvaloniaFact]
    public void NewConnectionStagesBothSelectionsUntilProfileSave()
    {
        using var d = new WindowTests.Desktop();
        Click(d.Main, "NewProfile");
        var editor = Assert.Single(d.Main.OwnedWindows);
        Find<TextBox>(editor, "ProfileName").Text = "Production database";
        Find<TextBox>(editor, "ProfileHost").Text = "db.example.test";
        Click(editor, "EditConnectionIcon");
        var picker = Assert.Single(editor.OwnedWindows);
        Assert.True(Find<Button>(picker, "IconServer").IsFocused);
        Click(picker, "IconDatabase");
        Find<TextBox>(picker, "IconEmoji").Text = "⭐";
        Pump();
        Assert.Contains("chosen", Find<Button>(picker, "IconDatabase").Classes);
        Assert.Equal("Selected", AutomationProperties.GetItemStatus(Find<Button>(picker, "IconDatabase")));
        Assert.Equal("", AutomationProperties.GetItemStatus(Find<Button>(picker, "IconServer")));
        var preview = Find<Grid>(picker, "ConnectionIconPreview");
        Assert.Equal("Database ⭐", AutomationProperties.GetName(preview));
        Assert.Equal(VerticalAlignment.Bottom, preview.Children.OfType<EmojiBadge>().Single().VerticalAlignment);
        Capture(picker, "connection-icon");
        picker.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Pump();
        Capture(picker, "connection-icon-dark");
        Click(picker, "SaveIcon");
        Assert.Empty(d.Account.State.Connections);
        Click(editor, "EditConnectionIcon");
        picker = Assert.Single(editor.OwnedWindows);
        Click(picker, "ResetIcon");
        Assert.Contains("chosen", Find<Button>(picker, "IconServer").Classes);
        Assert.Contains("chosen", Find<Button>(picker, "IconClear").Classes);
        Click(picker, "Cancel");
        Click(editor, "SaveProfile");
        var profile = Assert.Single(d.Account.State.Connections);
        Assert.Equal(new ConnectionIcon("database", "⭐"), ConnectionIcon.Read(d.Account.State, profile.Id));
        var list = Find<ListBox>(d.Main, "Connections");
        list.SelectedIndex = 0;
        Pump();
        Assert.Equal("Database ⭐", AutomationProperties.GetName(Find<Grid>(d.Main, "ConnectionIconPreview")));
        LauncherMenuTests.Choose(d.Main, "More", "DuplicateProfile");
        Click(Assert.Single(d.Main.OwnedWindows), "SaveProfile");
        Assert.Equal(2, d.Account.State.Connections.Count);
        Assert.All(d.Account.State.Connections, p =>
            Assert.Equal(new ConnectionIcon("database", "⭐"), ConnectionIcon.Read(d.Account.State, p.Id)));
    }

    [AvaloniaFact]
    public void RowMenuCanHideASymbolOrShowOnlyOneCustomEmoji()
    {
        using var d = new WindowTests.Desktop();
        string id = Guid.NewGuid().ToString();
        d.Account.Edit(s => s.Upsert(new SyncedConnection(id, "Test", "test.example")));
        Find<ListBox>(d.Main, "Connections").SelectedIndex = 0;
        Pump();
        LauncherMenuTests.Choose(d.Main, "More", "ConnectionIcon");
        var picker = Assert.Single(d.Main.OwnedWindows);
        Click(picker, "IconNone");
        Assert.False(Find<Grid>(picker, "ConnectionIconPreview").IsVisible);
        Find<TextBox>(picker, "IconEmoji").Text = "🇦🇺";
        Pump();
        var badge = Assert.Single(Find<Grid>(picker, "ConnectionIconPreview").Children);
        Assert.Equal("🇦🇺", AutomationProperties.GetName(badge));
        Assert.Equal(VerticalAlignment.Center, badge.VerticalAlignment);
        Click(picker, "IconClear");
        var field = Find<TextBox>(picker, "IconEmoji");
        field.Text = "too many";
        Pump();
        Assert.True(Find<TextBlock>(picker, "IconError").IsVisible);
        Assert.False(Find<Button>(picker, "SaveIcon").IsEnabled);
        field.Text = "👩‍💻";
        Pump();
        Click(picker, "SaveIcon");
        Assert.Equal(new ConnectionIcon("none", "👩‍💻"), ConnectionIcon.Read(d.Account.State, id));
        Click(d.Main, "Edit");
        var editor = Assert.Single(d.Main.OwnedWindows);
        Click(editor, "EditConnectionIcon");
        picker = Assert.Single(editor.OwnedWindows);
        Click(picker, "IconServer");
        Click(picker, "SaveIcon");
        Click(editor, "Cancel");
        Assert.Equal(new ConnectionIcon("none", "👩‍💻"), ConnectionIcon.Read(d.Account.State, id));
        LauncherMenuTests.Choose(d.Main, "More", "ConnectionIcon");
        picker = Assert.Single(d.Main.OwnedWindows);
        Click(picker, "ResetIcon");
        Click(picker, "SaveIcon");
        Assert.Equal(new ConnectionIcon(), ConnectionIcon.Read(d.Account.State, id));
    }

    [AvaloniaFact]
    public async Task ClusterDefaultsAndConcurrentChangesAreRespected()
    {
        using var d = new WindowTests.Desktop();
        string id = Guid.NewGuid().ToString();
        Task Open() => d.Main.EditIcon(d.Main, id, "Cluster", "test.example", true);
        var pending = Open();
        Pump();
        var picker = Assert.Single(d.Main.OwnedWindows);
        Assert.Contains("chosen", Find<Button>(picker, "IconKubernetes").Classes);
        Click(picker, "Cancel");
        await pending;
        pending = Open();
        Pump();
        picker = Assert.Single(d.Main.OwnedWindows);
        Find<TextBox>(picker, "IconEmoji").Text = "🧪";
        Pump();
        Click(picker, "SaveIcon");
        await pending;
        Assert.Equal(new ConnectionIcon("", "🧪"), ConnectionIcon.Read(d.Account.State, id, true));
        pending = Open();
        Pump();
        picker = Assert.Single(d.Main.OwnedWindows);
        Click(picker, "IconCloud");
        d.Account.Edit(s => new ConnectionIcon("folder").Save(s, id, true));
        Click(picker, "SaveIcon");
        Click(Assert.Single(d.Main.OwnedWindows), "OK");
        await pending;
        Assert.Equal(new ConnectionIcon("folder"), ConnectionIcon.Read(d.Account.State, id, true));
    }
}
