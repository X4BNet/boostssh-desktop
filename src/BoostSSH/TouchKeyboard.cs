using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.TerminalView;

namespace BoostSSH;

/// <summary>Observe actual taps, including handled events inside custom terminal views.
/// Mouse clicks, pen gestures and programmatic focus never summon a keyboard.</summary>
internal sealed class TouchKeyboard : IDisposable
{
    private readonly IDisposable taps;
    private readonly Func<Window, bool> tryShow;
    private readonly Func<long> clock;
    private WeakReference<Window>? previous;
    private long lastRequest;
    private bool disposed;

    internal static TouchKeyboard Install() => new(WindowsInputPane.TryShow, () => Environment.TickCount64);

    internal TouchKeyboard(Func<Window, bool> tryShow, Func<long> clock)
    {
        this.tryShow = tryShow;
        this.clock = clock;
        taps = InputElement.TappedEvent.AddClassHandler<Window>(
            OnTap, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnTap(Window window, TappedEventArgs e)
    {
        if (e.Pointer is not { Type: PointerType.Touch, IsPrimary: true }) return;
        for (var node = e.Source as Visual; node != null; node = node.GetVisualParent())
        {
            // A text box can contain its own buttons or scroll bars.
            if (node is Button or ScrollBar) return;
            if (node is not (TextBox or TerminalControl)) continue;
            var editor = (Control)node;
            // Wait for the control to finish handling the tap and updating the caret.
            Dispatcher.UIThread.Post(() => Request(window, editor), DispatcherPriority.Input);
            return;
        }
    }

    private void Request(Window window, Control editor)
    {
        if (disposed || !window.IsActive || !editor.IsFocused || !editor.IsEffectivelyEnabled ||
            !editor.IsEffectivelyVisible || editor is TextBox { IsReadOnly: true } or TerminalControl { IsReadOnly: true } ||
            TopLevel.GetTopLevel(editor) != window || window.InputPane?.State == InputPaneState.Open) return;

        // Coalesce taps during the keyboard animation. A later tap can reopen a
        // manually dismissed keyboard even if the editor never lost focus.
        long now = clock();
        if (previous != null && previous.TryGetTarget(out var last) && last == window && now - lastRequest < 500) return;
        previous = new(window);
        lastRequest = now;
        if (tryShow(window)) editor.BringIntoView();
    }

    internal static void TrackDockedPane(SessionWindow window)
    {
        if (window.InputPane is not { } pane || window.Content is not Control content) return;
        var original = content.Margin;
        void Update(object? sender, EventArgs args)
        {
            var covered = pane.State == InputPaneState.Open ? DockedOverlap(window.ClientSize, pane.OccludedRect) : 0;
            content.Margin = new Thickness(original.Left, original.Top, original.Right, Math.Max(original.Bottom, covered));
        }
        pane.StateChanged += Update;
        window.SizeChanged += Update;
        window.Closed += (_, _) =>
        {
            pane.StateChanged -= Update;
            window.SizeChanged -= Update;
        };
        Update(null, EventArgs.Empty);
    }

    // Avalonia supplies client-relative DIPs. Reserve only the intersection at the
    // bottom edge, never the full keyboard height or a floating pane's rectangle.
    internal static double DockedOverlap(Size client, Rect pane)
    {
        const double tolerance = 1; // fractional DPI rounding
        if (pane.Top <= 0 || pane.Bottom < client.Height - tolerance ||
            pane.Left > tolerance || pane.Right < client.Width - tolerance) return 0;
        return Math.Max(0, client.Height - pane.Top);
    }

    public void Dispose()
    {
        disposed = true;
        taps.Dispose();
    }
}
