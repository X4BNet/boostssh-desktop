using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace BoostSSH.Tests;

public sealed class TabArtworkTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static Button ButtonFor(Window window, string id) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == id);

    private static Button Tab(Session session) => ButtonFor(session.Window, "Tab-" + session.Id);

    private static Grid? Preview(Session session) => Tab(session).GetVisualDescendants().OfType<Grid>()
        .SingleOrDefault(g => AutomationProperties.GetAutomationId(g) == "ConnectionIconPreview");

    private static void CheckIcon(Session session, string name)
    {
        var preview = Assert.IsType<Grid>(Preview(session));
        Assert.True(preview.IsEffectivelyVisible);
        Assert.Equal(name, AutomationProperties.GetName(preview));
        Assert.Equal(session.Name, AutomationProperties.GetName(Tab(session)));
    }

    private static bool HasLabel(Session session) => Tab(session).GetVisualDescendants().OfType<TextBlock>()
        .Any(t => t.Text == session.Name && t.IsEffectivelyVisible);

    [AvaloniaFact]
    public void QuickAndSavedTabsShareTheDefaultServerWhileLocalUsesTerminal()
    {
        using var d = new WindowTests.Desktop();
        var saved = d.Add("Application", address: new("SSH", "ssh://app.test", Guid.NewGuid()));
        var window = saved.Window;
        var server = window.Icon;
        Assert.NotNull(server);
        var quick = d.Add("Jump", window);
        Assert.Same(server, window.Icon);
        var local = d.Add("Console", window, address: new("Local", "cmd"));
        Assert.NotSame(server, window.Icon);
        CheckIcon(saved, "Server");
        CheckIcon(quick, "Server");
        CheckIcon(local, "Terminal");
        foreach (var session in window.LiveSessions)
            Assert.DoesNotContain(Tab(session).GetVisualDescendants().OfType<TextBlock>(), t => t.Text == session.Name[..1]);
    }

    [AvaloniaFact]
    public void NoneKeepsItsLabelInCompactModeAndBadgeChangesRefitTheStrip()
    {
        using var d = new WindowTests.Desktop();
        var id = Guid.NewGuid();
        void Change(ConnectionIcon icon)
        {
            d.Account.Edit(state => icon.Save(state, id.ToString()));
            Pump();
        }
        Change(new("none"));
        var labelOnly = d.Add("Build", address: new("SSH", "ssh://build.test", id));
        var window = labelOnly.Window;
        var quick = d.Add("Second", window);
        var active = d.Add("Active", window);
        window.Width = 550;
        d.App.Configure(d.App.Options with { CompactTabs = true });
        Pump();
        void CheckLabelOnly()
        {
            Assert.Null(Preview(labelOnly));
            Assert.True(HasLabel(labelOnly));
            Assert.True(ButtonFor(window, "CloseTab-" + labelOnly.Id).IsEffectivelyVisible);
            Assert.DoesNotContain(Tab(labelOnly).GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "B");
        }
        CheckLabelOnly();
        CheckIcon(quick, "Server");
        Assert.False(HasLabel(quick));
        Assert.True(HasLabel(active));
        Change(new("none", "⭐"));
        CheckIcon(labelOnly, "⭐");
        Assert.False(HasLabel(labelOnly));
        Change(new("none"));
        CheckLabelOnly();
        Change(new());
        CheckIcon(labelOnly, "Server");
        Assert.False(HasLabel(labelOnly));
    }

    [AvaloniaFact]
    public void CustomPictureBadgeAndNativeIconFollowDragDetachAndMerge()
    {
        using var d = new WindowTests.Desktop();
        using var bitmap = new SKBitmap(16, 16);
        bitmap.Erase(SKColors.Red);
        using var picture = SKImage.FromBitmap(bitmap);
        using var png = picture.Encode(SKEncodedImageFormat.Png, 100);
        using var source = new MemoryStream(png.ToArray());
        var icon = new ConnectionIcon(ConnectionIconImage.Import(source), "⭐");
        var id = Guid.NewGuid();
        d.Account.Edit(state => icon.Save(state, id.ToString()));
        var saved = d.Add("Deploy", address: new("SSH", "ssh://deploy.test", id));
        var window = saved.Window;
        var native = window.Icon;
        var second = d.Add("Second", window);
        var third = d.Add("Third", window);
        Assert.NotSame(native, window.Icon);
        Point Center(Session session)
        {
            var tab = Tab(session);
            return tab.TranslatePoint(new Rect(tab.Bounds.Size).Center, window)!.Value;
        }
        var target = Center(third);
        window.MouseDown(Center(saved), MouseButton.Left);
        window.MouseMove(target, RawInputModifiers.LeftMouseButton);
        window.MouseUp(target, MouseButton.Left);
        Pump();
        Assert.Equal(new[] { second, third, saved }, window.LiveSessions);
        CheckIcon(saved, "Custom ⭐");
        Assert.Same(native, window.Icon);

        TerminalMenu.Invoke(window, "Detach");
        Assert.NotSame(window, saved.Window);
        Assert.Same(native, saved.Window.Icon);
        Assert.NotSame(native, window.Icon);
        saved.Window.MergeWindowInto(window);
        Pump();
        Assert.Same(window, saved.Window);
        Assert.Same(native, window.Icon);
        CheckIcon(saved, "Custom ⭐");
        Assert.NotNull(Assert.IsType<Image>(Preview(saved)!.Children[0]).Source);
        CheckIcon(second, "Server");
    }
}
