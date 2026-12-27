using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoostSSH.Tests;

public sealed class StyleTests
{
    private static Button Find(Window parent, string id) =>
        parent.GetVisualDescendants().OfType<Button>().Single(x => AutomationProperties.GetAutomationId(x) == id);

    private static void HasColor(string hex, IBrush? actual) =>
        Assert.Equal(Color.Parse(hex), Assert.IsAssignableFrom<ISolidColorBrush>(actual).Color);

    [AvaloniaFact]
    public void ChangingThemeKeepsPrimaryActionAndAccessibleLabels()
    {
        using var d = new WindowTests.Desktop();
        var connect = Find(d.Main, "Connect");
        var surface = connect.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
            .Single(c => c.Name == "PART_ContentPresenter");
        HasColor("#FFE24C", surface.Background);
        HasColor("#073642", surface.Foreground);
        HasColor("#FFE24C", connect.Background);
        HasColor("#073642", connect.Foreground);
        HasColor("#FFFFFF", d.Main.Background);
        foreach (string id in new[] { "Sync", "Settings", "Logs", "More" })
            Assert.Equal(id, AutomationProperties.GetName(Find(d.Main, id)));

        d.App.Configure(d.App.Options with { Dark = true });
        Dispatcher.UIThread.RunJobs();
        HasColor("#161C20", d.Main.Background);
        HasColor("#FFE24C", surface.Background);
        HasColor("#FFE24C", connect.Background);
        HasColor("#073642", connect.Foreground);
    }

    [AvaloniaFact]
    public void SettingsStaysBoundedOnWideScreensAndScrollsOnShortScreens()
    {
        using var d = new WindowTests.Desktop();
        d.Main.Width = 3440;
        void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
        Pump();
        Assert.True(d.Main.CanResize && d.Main.CanMaximize);
        Find(d.Main, "Settings").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        var settings = Assert.Single(d.Main.OwnedWindows);
        Assert.False(settings.CanResize);
        Assert.False(settings.CanMaximize);
        Assert.False(settings.CanMinimize);
        Assert.Equal(SizeToContent.Manual, settings.SizeToContent);
        Assert.Equal(880, settings.Bounds.Width);
        Assert.True(Find(settings, "SaveSettings").IsEffectivelyVisible);

        // A short available client area simulates reduced logical space at high DPI.
        settings.MaxHeight = 320;
        Pump();
        var tabs = settings.GetVisualDescendants().OfType<TabControl>().Single();
        tabs.SelectedItem = tabs.ItemsSource!.Cast<TabItem>().Single(t => AutomationProperties.GetAutomationId(t) == "SettingsTerminal");
        Pump();
        var scroll = Assert.IsType<ScrollViewer>(Assert.IsType<TabItem>(tabs.SelectedItem).Content);
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
        scroll.ScrollToEnd();
        Pump();
        var cancel = Find(settings, "Cancel");
        var top = cancel.TranslatePoint(new Point(), settings)!.Value.Y;
        Assert.InRange(top, 0, settings.Bounds.Height - cancel.Bounds.Height);
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        Assert.Empty(d.Main.OwnedWindows);
    }

    [AvaloniaFact]
    public async Task DisconnectKeepsFocusOnTheSafeChoice()
    {
        using var d = new WindowTests.Desktop();
        var question = Ui.Choose(d.Main, "Close connection", "Disconnect this session?",
            "Disconnect", "Cancel");
        Dispatcher.UIThread.RunJobs();
        var dialog = Assert.Single(d.Main.OwnedWindows);
        Assert.False(dialog.CanResize);
        Assert.False(dialog.CanMaximize);
        Assert.True(Find(dialog,"Cancel").IsFocused);
        var confirm = Find(dialog,"Disconnect");
        Assert.Contains("danger", confirm.Classes);
        Assert.DoesNotContain("accent", confirm.Classes);
        dialog.Close();
        Assert.Null(await question);
        Assert.Throws<ArgumentException>(() => Ui.Decorate(confirm, "unavailable"));
    }
}
