using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using BoostSSH.TerminalView;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(BoostSSH.Terminal.Tests.TestApp))]

namespace BoostSSH.Terminal.Tests;

public sealed class TestApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>().UseHeadless(new());
}

public sealed class TerminalControlTests
{
    [AvaloniaFact]
    public void MarginsResizeTheViewportAndLegacyInputUsesSingleBytes()
    {
        using var fixture = new Fixture();
        fixture.Display("ready");
        fixture.Window.UpdateLayout();
        var before = fixture.Sizes.Last();
        fixture.Control.TerminalMargin = 20;
        fixture.Window.UpdateLayout();
        Assert.True(fixture.Sizes.Last().Item1 < before.Item1);
        var bytes = new List<byte>();
        fixture.Control.Input += packet => bytes.AddRange(packet);
        fixture.Control.UseUtf8 = false;
        fixture.Window.KeyTextInput("café");
        Assert.Equal(new byte[] { 99, 97, 102, 233 }, bytes);
        bytes.Clear();
        fixture.Control.UseUtf8 = true;
        fixture.Window.KeyTextInput("é");
        Assert.Equal(new byte[] { 195, 169 }, bytes);
    }

    [AvaloniaFact]
    public void BellRequestsOnlySoundForNewBellEventsWhenEnabled()
    {
        using var fixture = new Fixture();
        int rings = 0;
        fixture.Control.SoundBellRequested += () => rings++;
        fixture.Control.BellMode = 1;
        fixture.Display("\a");
        Assert.Equal(0, rings);
        fixture.Display("\a");
        Assert.Equal(1, rings);
        fixture.Control.BellMode = 0;
        fixture.Display("\a");
        fixture.Control.BellMode = 2;
        fixture.Display("\a");
        Assert.Equal(1, rings);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly TerminalEngine Engine = new(32, 4);
        internal readonly TerminalControl Control = new();
        internal readonly Window Window = new() { Width = 550, Height = 170 };
        internal readonly StringBuilder Typed = new();
        internal readonly List<int> Scrolls = [];
        internal readonly List<(int, int)> Sizes = [];

        internal Fixture()
        {
            Control.Input += bytes => Typed.Append(Encoding.UTF8.GetString(bytes));
            Control.ScrollRequested += Scrolls.Add;
            Control.ResizeRequested += (x, y) => Sizes.Add((x, y));
            Window.Content = Control;
            Window.Show();
            Control.Focus();
        }

        internal void Display(string text)
        {
            Engine.Feed(Encoding.UTF8.GetBytes(text));
            Control.Snapshot = Engine.Snapshot();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        internal void Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None,
                            PhysicalKey physical = PhysicalKey.None, string? symbol = null)
        {
            Window.KeyPress(key, modifiers, physical, symbol);
            Window.KeyRelease(key, modifiers, physical, symbol);
        }

        internal string Read()
        {
            string data = Typed.ToString();
            Typed.Clear();
            return data;
        }

        public void Dispose()
        {
            Window.Close();
            Engine.Dispose();
        }
    }

    [AvaloniaFact]
    public void StandaloneViewSupportsResizeAndInputBeforeHostIsAttached()
    {
        using var engine = new TerminalEngine(5, 1);
        engine.Feed("row\r\nnew\e[?1004h"u8);
        var view = new TerminalControl { Snapshot = engine.Snapshot(1) };
        var window = new Window { Width = 300, Height = 190, Content = view };
        try
        {
            window.Show();
            view.Focus();
            window.KeyTextInput("x");
            window.MouseWheel(new(9, 9), new(0, 1));
            window.Width = 320;
            window.UpdateLayout();
            view.Snapshot = engine.Snapshot();
            view.Arrange(new Rect(0, 0, 4, 16));
            view.Arrange(new Rect(0, 0, 16, 4));
            view.Arrange(new Rect(0, 0, 100, 50));
            view.Arrange(new Rect(0, 0, 100.1, 50));
            Assert.Equal("new", view.Snapshot.VisibleText());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LayoutAndAutomationTrackActualDisplay()
    {
        using var f = new Fixture();
        var view = f.Control;
        Assert.NotEmpty(f.Sizes);
        Assert.Equal("Terminal", AutomationProperties.GetAutomationId(view));
        Assert.Equal("Terminal", AutomationProperties.GetName(view));
        var peer = ControlAutomationPeer.CreatePeerForElement(view)!;
        Assert.Equal("TerminalControl", peer.GetClassName());
        Assert.Equal(AutomationControlType.Document, peer.GetAutomationControlType());
        var provider = Assert.IsAssignableFrom<IValueProvider>(peer);
        Assert.True(provider.IsReadOnly);
        Assert.Equal("", provider.Value);
        Assert.Throws<InvalidOperationException>(() => provider.SetValue("no"));
        f.Display("test\r\n\e[1;2;3;4;9;31;45mcolored\e[m text 界");
        Assert.Equal("test\ncolored text 界", provider.Value);
        Assert.Equal(15, view.FontSize);
        view.FontFamily = new FontFamily("Consolas");
        Assert.Equal("Consolas", view.FontFamily.Name);
        view.FontSize = 25;
        f.Window.UpdateLayout();
        Assert.True(f.Sizes.Count >= 2);
        Assert.InRange(f.Sizes[^1].Item1, 1, 400);
        Assert.InRange(f.Sizes[^1].Item2, 1, 200);
        view.Snapshot = null;
        Assert.Equal("", provider.Value);
    }

    [AvaloniaFact]
    public async Task RenderBothFocusStatesAndSurviveDetachingWhileAwaitingInput()
    {
        using var f = new Fixture();
        var view = f.Control;
        using var drawing = new DrawingGroup().Open();
        view.Render(drawing);
        f.Press(Key.Up);
        Assert.Equal("\e[A", f.Read());
        f.Display("\e[?1004h\e[1;2;3;4;9;31;45mcolored\e[m text 界");
        view.SelectAll();
        view.Render(drawing);
        f.Window.Width = 560;
        f.Window.UpdateLayout();
        f.Window.Content = null;
        Assert.False(view.IsFocused);
        view.Render(drawing);
        await view.CopyAsync();
        await view.PasteAsync();
        f.Window.Content = view;
        view.Focus();
        Assert.EndsWith("\e[I", f.Read());
        f.Engine.Resize(15, 5);
        f.Display("\e[?25l");
        view.Render(drawing);
        Assert.Empty(view.SelectedText);
        f.Engine.Resize(15, 3);
        f.Display("\e[?1049h");
        f.Engine.Resize(15, 2);
        f.Display("new");
        Assert.True(view.Snapshot!.AlternateScreen);
    }

    [AvaloniaFact]
    public void WebLinkRequiresAnExplicitModifierClick()
    {
        using var f = new Fixture();
        f.Display("https://example.test/");
        Uri? target = null;
        f.Control.LinkRequested += uri => target = uri;
        f.Window.MouseDown(new(6, 6), MouseButton.Left);
        f.Window.MouseUp(new(6, 6), MouseButton.Left);
        Assert.Null(target);
        f.Window.MouseDown(new(6, 6), MouseButton.Left, RawInputModifiers.Control);
        f.Window.MouseUp(new(6, 6), MouseButton.Left, RawInputModifiers.Control);
        Assert.Equal("https://example.test/", target!.AbsoluteUri);
    }

    [AvaloniaFact]
    public void InputHandlesImeCommitNavigationAndControlCombinations()
    {
        using var f = new Fixture();
        f.Display("> ");
        f.Window.KeyTextInput("こんにちは🙂");
        Assert.Equal("こんにちは🙂", f.Read());
        var mappings = new (Key, string)[]
        {
            (Key.Enter, "\r"), (Key.Escape, "\e"), (Key.Tab, "\t"), (Key.Back, "\x7f"),
            (Key.Insert, "\e[2~"), (Key.Delete, "\e[3~"), (Key.PageUp, "\e[5~"), (Key.PageDown, "\e[6~"),
            (Key.Home, "\e[1~"), (Key.End, "\e[4~"), (Key.Up, "\e[A"), (Key.Down, "\e[B"),
            (Key.Right, "\e[C"), (Key.Left, "\e[D"), (Key.F1, "\e[[A"), (Key.F12, "\e[24~")
        };
        foreach (var (key, text) in mappings)
        {
            f.Press(key);
            Assert.Equal(text, f.Read());
        }

        f.Control.TerminalType = "xterm";
        f.Control.BackspaceCharacter = 8;
        f.Press(Key.Back);
        f.Press(Key.Home);
        f.Press(Key.End);
        f.Press(Key.Tab, RawInputModifiers.Shift);
        f.Press(Key.C, RawInputModifiers.Control);
        f.Press(Key.D2, RawInputModifiers.Control);
        f.Press(Key.Space, RawInputModifiers.Control);
        f.Press(Key.OemOpenBrackets, RawInputModifiers.Control, symbol: "[");
        f.Press(Key.M, RawInputModifiers.Alt, symbol: "m");
        Assert.Equal("\b\eOH\eOF\e[Z\x03\0\0\e\em", f.Read());

        f.Display("\e[?1h\e=");
        f.Press(Key.Up);
        f.Press(Key.Up, RawInputModifiers.Control);
        f.Press(Key.None);
        f.Press(Key.RightShift, RawInputModifiers.Control);
        f.Press(Key.LeftAlt, RawInputModifiers.Alt);
        f.Press(Key.Q, RawInputModifiers.Control | RawInputModifiers.Alt, symbol: "@");
        Assert.Equal("\eOA\e[1;5A", f.Read());
        foreach (var (key, code) in new[] {
            (PhysicalKey.NumPad0, "p"), (PhysicalKey.NumPad9, "y"), (PhysicalKey.NumPadDivide, "o"),
            (PhysicalKey.NumPadMultiply, "j"), (PhysicalKey.NumPadSubtract, "m"), (PhysicalKey.NumPadAdd, "k"),
            (PhysicalKey.NumPadEnter, "M"), (PhysicalKey.NumPadEqual, "X"),
            (PhysicalKey.NumPadDecimal, "n"), (PhysicalKey.NumPadComma, "l") })
        {
            f.Press(Key.None, physical: key);
            Assert.Equal("\eO" + code, f.Read());
        }
    }

    [AvaloniaFact]
    public async Task ClipboardShortcutsPreserveSelectionAndUseNegotiatedPaste()
    {
        using var f = new Fixture();
        var control = f.Control;
        control.SelectAll();
        Assert.Empty(control.SelectedText);
        await control.CopyAsync();
        f.Display("a\r\nb\r\nc\r\nd\e[?2004h");
        f.Press(Key.A, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.Equal("a\r\nb\r\nc\r\nd", control.SelectedText);
        await control.CopyAsync();
        Assert.Equal(control.SelectedText, await f.Window.Clipboard!.TryGetTextAsync());
        f.Press(Key.C, RawInputModifiers.Control | RawInputModifiers.Shift);
        f.Press(Key.Insert, RawInputModifiers.Control);
        f.Press(Key.V, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.Equal("\e[200~a\rb\rc\rd\e[201~", f.Read());
        Assert.Empty(control.SelectedText);
        await f.Window.Clipboard!.SetTextAsync("one\r\ntwo");
        f.Press(Key.Insert, RawInputModifiers.Shift);
        Assert.Equal("\e[200~one\rtwo\e[201~", f.Read());
        f.Display("\e[?2004l");
        await control.PasteAsync();
        Assert.Equal("one\rtwo", f.Read());
    }

    [AvaloniaFact]
    public void EncodedInputReturnsToLiveAndClearsSelectionOnlyForNonemptyInput()
    {
        using var f = new Fixture();
        f.Display("a\r\nb\r\nc\r\nd\r\ne");
        var view = f.Control;
        Assert.False(view.IsReadOnly);
        view.Snapshot = f.Engine.Snapshot(1);
        view.SelectAll();
        view.SendUserInput([]);
        Assert.NotEmpty(view.SelectedText);
        Assert.Empty(f.Scrolls);
        var packets = new List<byte[]>();
        view.Input += packets.Add;
        byte[] snippet = [0x63, 0x61, 0x66, 0xe9, 0x0d];
        view.SendUserInput(snippet);
        Assert.Equal(snippet, Assert.Single(packets));
        Assert.Equal(0, Assert.Single(f.Scrolls));
        Assert.Empty(view.SelectedText);
    }

    [AvaloniaFact]
    public async Task ReadOnlyStreamsAllowCopyButRejectTypingPasteFocusReportsAndSnippets()
    {
        using var f = new Fixture();
        var view = f.Control;
        view.IsReadOnly = true;
        f.Display("a\r\nb\r\nc\r\nd\e[?1004h\e[?2004h");
        Assert.True(view.Snapshot!.ReportFocus);
        Assert.False(InputMethod.GetIsInputMethodEnabled(view));
        f.Window.Content = null;
        f.Window.Content = view;
        view.Focus();
        const RawInputModifiers shortcut = RawInputModifiers.Control | RawInputModifiers.Shift;
        f.Press(Key.A, shortcut);
        Assert.Equal("a\r\nb\r\nc\r\nd", view.SelectedText);
        f.Press(Key.C, shortcut);
        Assert.Equal(view.SelectedText, await f.Window.Clipboard!.TryGetTextAsync());
        f.Press(Key.V, shortcut);
        f.Press(Key.Insert, RawInputModifiers.Shift);
        await view.PasteAsync();
        f.Window.KeyTextInput("こんにちは");
        f.Press(Key.Enter);
        f.Press(Key.C, RawInputModifiers.Control);
        view.SendUserInput("command\r"u8.ToArray());
        Assert.Equal("a\r\nb\r\nc\r\nd", view.SelectedText);
        Assert.Empty(f.Read());
        Assert.Empty(f.Scrolls);
        view.IsReadOnly = false;
        Assert.True(InputMethod.GetIsInputMethodEnabled(view));
        f.Window.KeyTextInput("x");
        Assert.Equal("x", f.Read());
    }

    [AvaloniaFact]
    public void ReadOnlyStreamsKeepLinksSelectionAndHistoryLocalEvenInMouseMode()
    {
        using var f = new Fixture();
        f.Control.IsReadOnly = true;
        f.Display("a\r\nb\r\nc\r\nd\r\ne\r\nhttps://example.test/\r\ng\r\nh\r\ni\e[?1002h\e[?1006h");
        Assert.True(f.Control.Snapshot!.MouseMode > 0);
        Uri? link = null;
        f.Control.LinkRequested += uri => link = uri;
        f.Window.MouseDown(new(6, 6), MouseButton.Left, RawInputModifiers.Control);
        f.Window.MouseUp(new(6, 6), MouseButton.Left, RawInputModifiers.Control);
        Assert.Equal("https://example.test/", link!.AbsoluteUri);
        f.Window.MouseDown(new(490, 6), MouseButton.Left);
        f.Window.MouseMove(new(6, 6), RawInputModifiers.LeftMouseButton);
        f.Window.MouseUp(new(6, 6), MouseButton.Left);
        Assert.Equal("https://example.test/", f.Control.SelectedText);
        f.Window.MouseWheel(new(6, 6), new(0, 1));
        f.Press(Key.PageUp);
        f.Press(Key.Home);
        f.Control.Snapshot = f.Engine.Snapshot(4);
        f.Press(Key.Up);
        f.Press(Key.Down);
        f.Press(Key.PageDown);
        f.Press(Key.End);
        Assert.Equal(new[] { 3, 4, 5, 5, 3, 0, 0 }, f.Scrolls);
        Assert.Empty(f.Read());
    }

    [AvaloniaFact]
    public void WheelHistoryPageNavigationAndTypingReturnToLive()
    {
        using var f = new Fixture();
        f.Press(Key.PageUp, RawInputModifiers.Shift);
        f.Display("a\r\nb\r\nc\r\nd\r\ne\r\nf\r\ng\r\nh\r\ni");
        f.Window.MouseWheel(new(20, 20), new(0, 1));
        Assert.Equal(3, f.Scrolls[^1]);
        f.Control.Snapshot = f.Engine.Snapshot(3);
        f.Press(Key.PageUp, RawInputModifiers.Shift);
        Assert.Equal(5, f.Scrolls[^1]);
        f.Press(Key.PageDown, RawInputModifiers.Shift);
        Assert.Equal(0, f.Scrolls[^1]);
        f.Window.MouseWheel(new(20, 20), new(0, -1));
        Assert.Equal(0, f.Scrolls[^1]);
        f.Window.KeyTextInput("x");
        Assert.Equal(0, f.Scrolls[^1]);
        Assert.Equal("x", f.Read());
    }

    [AvaloniaFact]
    public void HorizontalWheelDoesNotScrollHistoryOrSendRemoteWheelDown()
    {
        using var f = new Fixture();
        f.Display("local");
        f.Window.MouseWheel(new(6, 6), new(1, 0));
        f.Display("\e[?1002h\e[?1006h");
        f.Window.MouseWheel(new(6, 6), new(-1, 0));
        Assert.Empty(f.Read());
        Assert.Empty(f.Scrolls);
    }

    [AvaloniaFact]
    public void PressingShiftDuringRemoteDragStillReleasesTheButton()
    {
        using var f = new Fixture();
        f.Display("\e[?1002h\e[?1006h");
        f.Window.MouseDown(new(6, 6), MouseButton.Left);
        f.Window.MouseUp(new(6, 6), MouseButton.Left, RawInputModifiers.Shift);
        Assert.Equal("\e[<0;1;1M\e[<0;1;1m", f.Read());
    }

    [AvaloniaFact]
    public void SmallPointerMovesDoNotCollapseWordAndRowSelections()
    {
        using var f = new Fixture();
        f.Display("First line");
        var w = f.Window;
        w.MouseDown(new(6, 6), MouseButton.Left);
        w.MouseUp(new(6, 6), MouseButton.Left);
        foreach (var expected in new[] { "First", "First line" })
        {
            w.MouseDown(new(6, 6), MouseButton.Left);
            Assert.Equal(expected, f.Control.SelectedText);
            w.MouseMove(new(7, 6), RawInputModifiers.LeftMouseButton);
            w.MouseUp(new(7, 6), MouseButton.Left);
            Assert.Equal(expected, f.Control.SelectedText);
        }
    }

    [AvaloniaFact]
    public void RepaintingCannotSilentlyReplaceSelectedText()
    {
        using var f = new Fixture();
        f.Display("first line");
        f.Window.MouseDown(new(6, 6), MouseButton.Left);
        f.Window.MouseMove(new(490, 6), RawInputModifiers.LeftMouseButton);
        f.Window.MouseUp(new(490, 6), MouseButton.Left);
        Assert.Equal("first line", f.Control.SelectedText);
        f.Display("\r\nmore output");
        Assert.Equal("first line", f.Control.SelectedText);
        f.Display("\e[Hsecond one");
        Assert.Empty(f.Control.SelectedText);
    }

    [AvaloniaFact]
    public void DragSelectionAndRemoteMouseAreMutuallyExclusive()
    {
        using var f = new Fixture();
        var w = f.Window;
        w.MouseDown(new(8, 8), MouseButton.Left);
        w.MouseUp(new(8, 8), MouseButton.Left);
        f.Display("First line\r\nSecond line");
        w.MouseDown(new(8, 8), MouseButton.Right);
        w.MouseUp(new(8, 8), MouseButton.Right);
        w.MouseDown(new(490, 32), MouseButton.Left);
        w.MouseMove(new(6, 6), RawInputModifiers.LeftMouseButton);
        w.MouseUp(new(6, 6), MouseButton.Left);
        Assert.StartsWith("First line", f.Control.SelectedText);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        f.Display("\e[?1002h\e[?1006h");
        w.MouseDown(new(6, 6), MouseButton.Middle, RawInputModifiers.Control);
        w.MouseMove(new(45, 7), RawInputModifiers.MiddleMouseButton);
        w.MouseUp(new(45, 7), MouseButton.Middle);
        Assert.StartsWith("\e[<17;1;1M\e[<33;", f.Read());
        w.MouseDown(new(6, 6), MouseButton.Left, RawInputModifiers.Alt);
        w.MouseUp(new(6, 6), MouseButton.Left);
        Assert.Equal("\e[<8;1;1M\e[<0;1;1m", f.Read());
        w.MouseWheel(new(6, 6), new(0, -1));
        Assert.Equal("\e[<65;1;1M", f.Read());
        w.MouseMove(new(8, 8));
        w.MouseDown(new(6, 6), MouseButton.Left, RawInputModifiers.Shift);
        w.MouseMove(new(490, 6), RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
        w.MouseUp(new(490, 6), MouseButton.Left, RawInputModifiers.Shift);
        Assert.Equal("First line", f.Control.SelectedText);
        Assert.Empty(f.Read());
    }
}
