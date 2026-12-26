using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace BoostSSH.Tests;

public sealed class WindowPolishTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static Control Find(Window w, string id) => w.GetVisualDescendants().OfType<Control>()
        .Single(c => AutomationProperties.GetAutomationId(c) == id);

    [Theory]
    [InlineData("SSH", "user", "host", 22, "ssh://user@host")]
    [InlineData("ssh", "user@team", "fe80::42", 2200, "ssh://user%40team@[fe80::42]:2200")]
    [InlineData("telnet", "", "[::1]", 23, "telnet://[::1]")]
    [InlineData("telnet", "", "gateway", 22, "telnet://gateway:22")]
    [InlineData("mosh", "dev", "host", 22, "mosh://dev@host")]
    [InlineData("local", "", "cmd", 22, "cmd")]
    public void ConnectionAddressUsesSchemeAndOptionalPort(string scheme, string user, string host, int port, string expected)
        => Assert.Equal(expected, ConnectionAddress.Format(scheme, user, host, port));

    [AvaloniaFact]
    public void SessionTitleOmitsRedundantHostAndCaretIsCentered()
    {
        using var d = new WindowTests.Desktop();
        var packet = Supervisor.SessionHeader(new(Op.Open, Text: "  ", Start: new("host.test", 22, "name", "ssh")));
        Assert.Equal("host.test", packet.Text);
        var s = d.Add(packet.Text!, address: packet.Address);
        s.ConnectionReady();
        Assert.Equal("ssh://name@host.test · BoostSSH", s.Window.Title);
        d.Add("Lab", s.Window, address: packet.Address);
        Assert.StartsWith("Lab · ssh://name@host.test", s.Window.Title);
        var button = Find(s.Window, "AllTabs");
        var arrow = Find(s.Window, "TabCaret");
        Assert.True(arrow.IsEffectivelyVisible);
        var center = arrow.TranslatePoint(new Rect(arrow.Bounds.Size).Center, button)!.Value;
        Assert.InRange(Math.Abs(center.Y - button.Bounds.Height / 2), 0, 1);
        Assert.InRange(Math.Abs(center.X - button.Bounds.Width / 2), 0, 1);
        Assert.Equal("bash", Supervisor.SessionHeader(new(Op.Open, Start: new("bash", 22, "", "local"))).Text);
    }

    [AvaloniaFact]
    public void StarKeepsTransparentEdgesAndArtworkFollowsActiveProfile()
    {
        using var d = new WindowTests.Desktop();
        var star = new ConnectionIcon("network", "⭐");
        var profile = Guid.NewGuid();
        d.Account.Edit(state => star.Save(state, profile.ToString()));
        var s = d.Add("Star", address: new("SSH", "ssh://server", profile));
        var w = s.Window;
        Assert.NotNull(w.Icon);
        var original = w.Icon;
        var other = d.Add("Other", w);
        var fallback = w.Icon;
        Assert.NotSame(original, fallback);
        w.Resume(s);
        Assert.Same(original, w.Icon);
        d.App.Configure(d.App.Options with { Dark = true });
        Assert.NotSame(original, w.Icon);
        var night = w.Icon;
        d.Account.Edit(state => new ConnectionIcon("network", "🇺🇸").Save(state, profile.ToString()));
        Assert.NotSame(night, w.Icon);
        d.App.Move(s, Guid.NewGuid());
        Assert.Same(w, other.Window);
        Assert.NotSame(fallback, w.Icon); // theme changed
        Assert.NotNull(s.Window.Icon);
        d.Account.Edit(state => new ConnectionIcon("none").Save(state, profile.ToString()));
        Assert.Same(d.Main.Icon, s.Window.Icon); // explicit None uses application icon

        using var art = SessionWindow.RenderArtwork(star, true);
        using var buffer = new MemoryStream();
        art.Save(buffer, PngBitmapEncoderOptions.Default);
        var png = buffer.ToArray();
        if (Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") == "1")
            File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "star-icon.png"), png);
        using var pixels = SKBitmap.Decode(png);
        Assert.Equal(64, pixels.Width);
        Assert.Contains(pixels.Pixels, p => p.Alpha > 200 && p.Red > 220 && p.Green > 150 && p.Blue < 120);
        Assert.Contains(pixels.Pixels, p => p.Alpha > 120 && p.Blue > p.Red && p.Green > 100);
        Assert.DoesNotContain(pixels.Pixels, p => p.Alpha > 200 && p.Red > 240 && p.Green > 240 && p.Blue > 240);
        Assert.Equal(0, pixels.GetPixel(63, 63).Alpha);
    }

    [AvaloniaFact]
    public void WindowDropPreservesTabOrderActiveSelectionAndWorkers()
    {
        using var d = new WindowTests.Desktop();
        var left = d.Add("Left");
        var right = d.Add("Right");
        var source = right.Window;
        var target = left.Window;
        d.Add("Minimized").Window.WindowState = WindowState.Minimized;
        var more = d.Add("More", source, false);
        var title = target.PointToScreen(new Point(100, 8));
        var body = target.PointToScreen(new Point(100, 180));
        Assert.Same(target, source.DropWindow(title, true));
        Assert.Null(source.DropWindow(body, true));
        Assert.Same(target, source.DropWindow(body, false));
        source.PreviewWindowMerge(title);
        source.PreviewWindowMerge(title);
        Assert.True(Find(source, "MergeHint").IsVisible);
        Assert.True(Find(target, "MergeHint").IsVisible);
        source.PreviewWindowMerge(body);
        Assert.False(Find(target, "MergeHint").IsVisible);
        source.MergeWindowInto(source);
        Assert.Equal(2, source.LiveSessions.Count());
        source.PreviewWindowMerge(title);
        source.MergeWindowInto(target);
        Pump();
        Assert.False(Find(target, "MergeHint").IsVisible);
        Assert.False(d.App.Windows.ContainsKey(source.Group));
        Assert.Equal([left, right, more], target.LiveSessions);
        Assert.Equal("Right", target.Caption);
        Assert.Same(target, more.Window);
        Assert.True(right.LastPlacement!.Active);
        Assert.Equal(2, more.LastPlacement!.Index);
        Assert.Equal(target.Group, more.LastPlacement.Group);
        d.App.Move(more, Guid.NewGuid());
        more.Window.MergeWindowInto(target);
        Assert.Equal("More", target.Caption);
        Assert.Equal([left, right, more], target.LiveSessions);
    }

    [AvaloniaFact]
    public void WindowsMoveLoopCommitsOnlyAfterAValidDrop()
    {
        using var d = new WindowTests.Desktop();
        var target = d.Add("Server").Window;
        var source = d.Add("Database").Window;
        var point = target.PointToScreen(new Point(60, 14));
        const uint enter = 0x231, move = 0x216, exit = 0x232, cancel = 0x1f, sizing = 0x214;
        PixelPoint? cursor = point;
        bool mouse = false, escape = false;
        void Send(uint message) => source.ProcessWindowMove(message, key => key == 1 ? mouse : escape, () => cursor);
        void Start()
        {
            Send(enter);
            Send(move);
            Assert.True(Find(target, "MergeHint").IsVisible);
        }
        void CheckSeparate()
        {
            Pump();
            Assert.False(Find(target, "MergeHint").IsVisible);
            Assert.Single(target.LiveSessions);
            Assert.Single(source.LiveSessions);
        }

        Send(enter); Send(move); Send(exit); // keyboard move
        mouse = true;
        Send(enter); Send(sizing); Send(exit);
        CheckSeparate();
        Start(); Send(cancel); Send(exit);
        CheckSeparate();
        Start(); escape = true; Send(exit);
        escape = false;
        CheckSeparate();
        Start(); cursor = null; Send(move); Send(exit);
        CheckSeparate();
        cursor = point;
        Start(); cursor = null; Send(exit);
        CheckSeparate();
        cursor = point;
        Start(); cursor = new PixelPoint(point.X - 500, point.Y); Send(exit);
        CheckSeparate();
        cursor = point;
        Start();
        Pump();
        if (Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") == "1")
        {
            using var frame = target.CaptureRenderedFrame();
            frame!.Save(Path.Combine(AppContext.BaseDirectory, "merge.png"), PngBitmapEncoderOptions.Default);
        }
        mouse = false;
        Send(exit);
        Assert.True(source.IsVisible); // wait until outside the native callback
        Pump();
        Assert.False(source.IsVisible);
        Assert.Equal("Database", target.Caption);
        Assert.Equal(2, target.LiveSessions.Count());
    }

    [AvaloniaFact]
    public void WindowMoveChecksForDialogsAndClosedTargetsBeforeCommitting()
    {
        using var d = new WindowTests.Desktop();
        var s = d.Add("Left");
        var w = d.Add("Right").Window;
        var above = w.PointToScreen(new Point(15, -100));
        Assert.Null(s.Window.DropWindow(above, true));
        Assert.Null(s.Window.DropWindow(w.PointToScreen(new Point(w.Bounds.Width + 10, 10)), true));
        var dialog = new Window();
        dialog.Show(w);
        s.Window.MergeWindowInto(w);
        Assert.Single(s.Window.LiveSessions);
        dialog.Close();
        w.WindowState = WindowState.Minimized;
        s.Window.MergeWindowInto(w);
        Assert.Single(w.LiveSessions);
        w.WindowState = WindowState.Normal;
        s.Window.Hide();
        s.Window.MergeWindowInto(w);
        Assert.Single(w.LiveSessions);
    }

    [AvaloniaFact]
    public void UnnamedSessionsAndBadgeOnlyProfilesRemainIdentifiable()
    {
        using var d = new WindowTests.Desktop();
        var profile = Guid.NewGuid();
        d.Account.Edit(state => new ConnectionIcon("none", "⭐").Save(state, profile.ToString()));
        var empty = d.Add("");
        Assert.Equal("Terminal", empty.Name);
        var s = d.Add("", empty.Window, address: new("SSH", "ssh://test.example", profile));
        Assert.Equal("ssh://test.example", s.Name);
        var star = s.Window.Icon;
        Assert.NotNull(star);
        d.Account.Edit(state => new ConnectionIcon("", "🇺🇸").Save(state, profile.ToString()));
        Assert.NotSame(star, s.Window.Icon);
        Assert.Contains(s.Window.GetVisualDescendants().OfType<EmojiBadge>(), t => t.Text == "🇺🇸");
        var fresh = d.App.GetWindow(new Placement(Guid.NewGuid()));
        Assert.Equal("Terminal", fresh.Caption);
        fresh.UpdateTitle();
        fresh.CloseIfEmpty();
    }

    [AvaloniaFact]
    public void DropSkipsObscuredOrUnavailableTargets()
    {
        using var d = new WindowTests.Desktop();
        var source = d.Add().Window;
        var target = d.Add().Window;
        var other = d.Add().Window;
        other.Position = target.Position;
        Pump();
        var title = target.PointToScreen(new Point(80, 9));
        Assert.Null(source.DropWindow(title, true));
        Assert.Null(source.DropWindow(target.PointToScreen(new Point(120, 180)), false));
        other.Hide();
        Assert.Same(target, source.DropWindow(title, true));
        target.Hide();
        source.MergeWindowInto(target);
        Assert.Single(source.LiveSessions);
        Assert.Null(source.DropWindow(title, true));
    }
}
