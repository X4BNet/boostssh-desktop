using System.Text;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;

namespace BoostSSH.Tests;

public sealed class TouchKeyboardTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static Window Show(Control editor)
    {
        var window = new Window { Width = 360, Height = 120, Content = editor };
        window.Show();
        window.Activate();
        Pump();
        return window;
    }

    private static void Tap(Window window, int x)
    {
        var point = new Point(x, 48);
        var finger = window.TouchBegin(point, RawInputModifiers.None);
        window.TouchEnd(finger, point, RawInputModifiers.None);
        Pump();
    }

    // All WinRT operations are synthetic, including thread initialization and COM release.
    private sealed class PaneRuntime(string outcome) : WindowsInputPane.Runtime
    {
        internal readonly List<string> Calls = [];

        private int Acquire(string operation, nint handle, out nint result)
        {
            Calls.Add(operation);
            result = outcome == operation || outcome == operation + "-null" ? 0 : handle;
            return outcome == operation ? -1 : 0;
        }

        public override int Initialize()
        {
            Calls.Add("init");
            // S_FALSE means the STA already existed and must still be balanced.
            return outcome switch { "init" => -1, "already-initialized" => 1, _ => 0 };
        }

        public override int ClassId(out nint name) => Acquire("name", 1, out name);
        public override int Factory(nint name, out nint factory)
        {
            Assert.Equal((nint)1, name);
            return Acquire("factory", 2, out factory);
        }

        public override int ForWindow(nint factory, nint hwnd, out nint pane)
        {
            Assert.Equal((nint)2, factory);
            Assert.Equal((nint)42, hwnd);
            return Acquire("pane", 3, out pane);
        }

        public override int Request(nint pane, out byte shown)
        {
            Assert.Equal((nint)3, pane);
            Calls.Add("show");
            if (outcome == "throw") throw new InvalidOperationException("Synthetic input pane failure");
            shown = outcome == "declined" ? (byte)0 : (byte)1;
            return outcome == "show" ? -1 : 0;
        }

        public override void Release(nint pointer) => Calls.Add($"release{pointer}");
        public override void DeleteString(nint name) => Calls.Add($"delete{name}");
        public override void Uninitialize() => Calls.Add("uninit");
    }

    [Fact]
    public void MissingOrUnsupportedHandlesNeverInitializeWindowsRuntime()
    {
        var runtime = new PaneRuntime("success");
        Assert.False(WindowsInputPane.TryShow(null, runtime));
        Assert.False(WindowsInputPane.TryShow(new PlatformHandle(42, "XID"), runtime));
        Assert.False(WindowsInputPane.TryShow(new PlatformHandle(0, "HWND"), runtime));
        Assert.Empty(runtime.Calls);
    }

    [Theory]
    [InlineData("init", "init")]
    [InlineData("name", "init name uninit")]
    [InlineData("name-null", "init name uninit")]
    [InlineData("factory", "init name factory delete1 uninit")]
    [InlineData("factory-null", "init name factory delete1 uninit")]
    [InlineData("pane", "init name factory pane release2 delete1 uninit")]
    [InlineData("pane-null", "init name factory pane release2 delete1 uninit")]
    public void FailedActivationOnlyReleasesAcquiredResources(string failure, string expected)
    {
        var runtime = new PaneRuntime(failure);
        Assert.False(WindowsInputPane.TryShow(new PlatformHandle(42, "HWND"), runtime));
        Assert.Equal(expected, string.Join(" ", runtime.Calls));
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("already-initialized", true)]
    [InlineData("declined", false)]
    [InlineData("show", false)]
    [InlineData("throw", false)]
    public void PaneRequestRunsOnceAndAlwaysReleasesInReverseOrder(string outcome, bool expected)
    {
        var runtime = new PaneRuntime(outcome);
        var hwnd = new PlatformHandle(42, "HWND");
        if (outcome == "throw")
            Assert.Throws<InvalidOperationException>(() => WindowsInputPane.TryShow(hwnd, runtime));
        else
            Assert.Equal(expected, WindowsInputPane.TryShow(hwnd, runtime));
        Assert.Equal("init name factory pane show release3 release2 delete1 uninit", string.Join(" ", runtime.Calls));
    }

    [AvaloniaFact]
    public void InstalledHandlerLeavesHeadlessEditorsUsableWithoutANativeHandle()
    {
        var field = new TextBox();
        var window = Show(field);
        try
        {
            Assert.NotEqual("HWND", window.TryGetPlatformHandle()?.HandleDescriptor);
            using var handler = TouchKeyboard.Install();
            Tap(window, 80);
            window.KeyTextInput("typed");
            Pump();
            Assert.Equal("typed", field.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DisposingBeforeThePostedRequestRunsCancelsIt()
    {
        int requests = 0;
        using var keyboard = new TouchKeyboard(_ => { requests++; return true; }, () => 1);
        var window = Show(new TextBox());
        try
        {
            bool tapped = false;
            window.AddHandler(InputElement.TappedEvent, (_, _) =>
            {
                tapped = true;
                keyboard.Dispose();
            }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
            Tap(window, 100);
            Assert.True(tapped);
            Assert.Equal(0, requests);
        }
        finally { window.Close(); }
    }

    [Theory]
    [InlineData(800, 300)]
    [InlineData(620, 120)]
    [InlineData(500, 0)]
    [InlineData(450, 0)]
    public void DockedPaneReservesOnlyThePartWindowsHasNotAlreadyRemoved(double height, double expected)
    {
        var keyboard = new Rect(-80, 500, 1400, 420);
        Assert.Equal(expected, TouchKeyboard.DockedOverlap(new Size(1000, height), keyboard));
    }

    [Fact]
    public void FloatingHiddenAndOffscreenPanesLeaveTheTerminalUnchanged()
    {
        var client = new Size(1000, 800);
        Assert.Equal(0, TouchKeyboard.DockedOverlap(client, default));
        Assert.Equal(0, TouchKeyboard.DockedOverlap(client, new Rect(200, 420, 600, 380)));
        Assert.Equal(0, TouchKeyboard.DockedOverlap(client, new Rect(0, 400, 1000, 300)));
        Assert.Equal(0, TouchKeyboard.DockedOverlap(client, new Rect(0, 900, 1000, 300)));
    }

    [AvaloniaFact]
    public void TouchShowsOnceDuringAnimationAndCanReopenOnTheSameFocusedField()
    {
        long now = 1000;
        var requested = new List<Window>();
        using var keyboard = new TouchKeyboard(w => { requested.Add(w); return true; }, () => now);
        var field = new TextBox { PasswordChar = '●' };
        var window = Show(field);
        try
        {
            field.Focus();
            window.MouseDown(new(20, 48), MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(new(20, 48), MouseButton.Left, RawInputModifiers.None);
            Pump();
            Assert.Empty(requested);
            Tap(window, 60);
            Assert.Same(window, Assert.Single(requested));
            now += 100;
            Tap(window, 140);
            Assert.Single(requested);
            now += 600;
            Tap(window, 220);
            Assert.Equal(2, requested.Count);
            Assert.True(field.IsFocused);
            Assert.Empty(field.Text ?? "");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ReadOnlyViewsAndNonEditorsIgnoreTouchAndDisposalRemovesTheHandler()
    {
        int requests = 0;
        using var keyboard = new TouchKeyboard(_ => { requests++; return true; }, () => 1);
        var field = new TextBox { IsReadOnly = true, Text = "Fingerprint" };
        var window = Show(field);
        try
        {
            Tap(window, 44);
            window.Content = new Button { Content = "Close" };
            Pump();
            Tap(window, 108);
            field.IsReadOnly = false;
            window.Content = field;
            Pump();
            keyboard.Dispose();
            Tap(window, 240);
            Assert.Equal(0, requests);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ReadOnlyTerminalCanReceiveTouchFocusWithoutRequestingAKeyboard()
    {
        int requests = 0;
        using var keyboard = new TouchKeyboard(_ => { requests++; return true; }, () => 1);
        using var engine = new TerminalEngine(30, 4);
        var terminal = new TerminalControl { IsReadOnly = true, Snapshot = engine.Snapshot() };
        var window = Show(terminal);
        try
        {
            Tap(window, 48);
            Assert.True(terminal.IsFocused);
            Assert.Equal(0, requests);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TerminalRespectsADeclinedRequestAndAcceptsTouchTypingAfterUndocking()
    {
        bool docked = true;
        long now = 1000;
        int requests = 0;
        using var keyboard = new TouchKeyboard(_ => { requests++; return !docked; }, () => now);
        using var engine = new TerminalEngine(30, 4);
        var terminal = new TerminalControl { Snapshot = engine.Snapshot() };
        var input = new List<byte>();
        terminal.Input += input.AddRange;
        var window = Show(terminal);
        try
        {
            Tap(window, 48);
            Assert.Equal(1, requests);
            Assert.True(terminal.IsFocused);
            Assert.Empty(input);
            docked = false;
            now += 600;
            Tap(window, 160);
            Assert.Equal(2, requests);
            window.KeyTextInput("hello");
            Pump();
            Assert.Equal("hello", Encoding.UTF8.GetString(input.ToArray()));

            var peer = ControlAutomationPeer.CreatePeerForElement(terminal)!;
            Assert.Equal(AutomationControlType.Document, peer.GetAutomationControlType());
            Assert.True(Assert.IsAssignableFrom<IValueProvider>(peer).IsReadOnly);
        }
        finally { window.Close(); }
    }
}
