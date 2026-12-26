using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace BoostSSH.Tests;

public partial class ConnectionIconTests
{
    [Fact]
    public void RecentEmojiAreLocalUniqueAndBounded()
    {
        using var user = new ProfileFixture();
        var recent = new RecentConnectionEmoji(user.Store);
        recent.Record("");
        recent.Record("invalid");
        Assert.Empty(recent.Get());
        string[] values = ["⭐", "☁", "🐧", "🇦🇺", "🧪", "💻", "🌏", "📁", "💾", "📱", "☎️", "🤖", "🐝"];
        foreach (var value in values) recent.Record(value);
        var reopened = new RecentConnectionEmoji(user.Store);
        Assert.Equal(values.Skip(1).Reverse(), reopened.Get());
        reopened.Record("☁️");
        Assert.Equal(new[] { "☁️" }.Concat(values.Skip(2).Reverse()), recent.Get());
        using var other = new ProfileFixture();
        Assert.Empty(new RecentConnectionEmoji(other.Store).Get());
    }

    [AvaloniaFact]
    public async Task OfflineSearchKeepsSelectedBadgeUntilAResultIsChosen()
    {
        using var d = new WindowTests.Desktop();
        var pending = ConnectionIconPicker.Open(d.Main, "Build host", "builder.example.test", new());
        Pump();
        var picker = Assert.Single(d.Main.OwnedWindows);
        foreach (var key in new[] { "Kubernetes", "Telephone", "Internet", "Firewall", "Apple", "Windows", "Linux" })
        {
            Click(picker, "Icon" + key);
            Assert.Equal("Symbol · " + key, Find<TextBlock>(picker, "SelectedSymbol").Text);
        }
        Assert.Equal("Suggested", Find<TextBlock>(picker, "EmojiHeading").Text);
        Click(picker, "IconStar");
        var input = Find<TextBox>(picker, "IconEmoji");
        input.Text = "cloud";
        Pump();
        var wait = System.Diagnostics.Stopwatch.StartNew();
        var results = Find<ScrollViewer>(picker, "EmojiResults");
        while (!results.IsVisible && wait.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
            Pump();
        }
        Assert.True(results.IsVisible, Find<TextBlock>(picker, "IconError").Text);
        Assert.False(Find<Button>(picker, "SaveIcon").IsEnabled);
        Assert.Equal("Linux ⭐", AutomationProperties.GetName(Find<Grid>(picker, "ConnectionIconPreview")));
        Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(Find<Button>(picker, "IconResult0"))));
        Capture(picker, "connection-search");
        input.Text = "face";
        Pump();
        var more = Find<Button>(picker, "EmojiMore");
        Assert.True(more.IsVisible);
        Assert.Equal(24, results.GetVisualDescendants().OfType<Button>().Count(b => b.Tag is string));
        Click(picker, "EmojiMore");
        Assert.Equal(48, results.GetVisualDescendants().OfType<Button>().Count(b => b.Tag is string));
        input.Text = "test tube";
        Pump();
        Click(picker, "IconTest");
        Assert.Equal("🧪", input.Text);
        Assert.True(Find<Button>(picker, "SaveIcon").IsEnabled);
        Click(picker, "SaveIcon");
        Assert.Equal(new ConnectionIcon("linux", "🧪"), await pending);

        pending = ConnectionIconPicker.Open(d.Main, "Cluster", "cluster.example.test", new(), true);
        Pump();
        picker = Assert.Single(d.Main.OwnedWindows);
        Assert.Contains("chosen", Find<Button>(picker, "IconKubernetes").Classes);
        Assert.Equal("Recently saved", Find<TextBlock>(picker, "EmojiHeading").Text);
        Click(picker, "IconServer");
        Click(picker, "IconTest");
        Click(picker, "SaveIcon");
        Assert.Equal(new ConnectionIcon("server", "🧪"), await pending);
        var recent = new RecentConnectionEmoji(d.Store);
        Assert.Equal(["🧪"], recent.Get());

        pending = ConnectionIconPicker.Open(d.Main, "", "", new("server", "🧪"));
        Pump();
        picker = Assert.Single(d.Main.OwnedWindows);
        Click(picker, "EmojiLicense");
        var license = Assert.Single(picker.OwnedWindows);
        Assert.Contains(license.GetVisualDescendants().OfType<TextBlock>(),
            t => t.Text?.Contains("UNICODE", StringComparison.OrdinalIgnoreCase) == true);
        Click(license, "CloseLicense");
        Find<TextBox>(picker, "IconEmoji").Text = "🇦🇺";
        Pump();
        Click(picker, "Cancel");
        Assert.Null(await pending);
        Assert.Equal(["🧪"], recent.Get());
    }
}
