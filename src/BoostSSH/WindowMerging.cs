using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class SessionWindow
{
    private readonly Border mergeCue = new Border
    {
        IsVisible = false, IsHitTestVisible = false, Background = new SolidColorBrush(Color.Parse("#FFE24C")),
        VerticalAlignment = VerticalAlignment.Top, Height = TabBarHeight, Padding = new Thickness(12, 4)
    }.Id("MergeHint");
    private readonly TextBlock mergeText = new()
    {
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.SemiBold,
        Foreground = new SolidColorBrush(Color.Parse("#073642"))
    };
    private SessionWindow? mergeTarget;
    private bool movingByTitle;

    private void EnableWindowMerging()
    {
        mergeCue.Child = mergeText;
        // Only native title-bar drags enter the system move loop. Ordinary
        // layout changes, restoration, snapping and resizes must not join tabs.
        Opened += OnOpened;
        void OnOpened(object? sender, EventArgs e)
        {
            Opened -= OnOpened; // Register one native hook per window.
            if (!OperatingSystem.IsWindows() || TryGetPlatformHandle()?.HandleDescriptor != "HWND") return;
            Win32Properties.AddWndProcHookCallback(this, OnWindowMove);
            Closed += (_, _) =>
            {
                ClearMergeHint();
                Win32Properties.RemoveWndProcHookCallback(this, OnWindowMove);
            };
        }
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PixelPoint point);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);

    private nint OnWindowMove(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        ProcessWindowMove(message, static key => GetKeyState(key) < 0,
            static () => GetCursorPos(out var point) ? point : null);
        return 0;
    }

    // Resolve input only during a move loop. Each coordinate is a screen pixel,
    // including when the pointer crosses monitors with different scale factors.
    internal void ProcessWindowMove(uint message, Func<int, bool> pressed, Func<PixelPoint?> position)
    {
        const uint enterSizeMove = 0x231, moving = 0x216, exitSizeMove = 0x232, cancelMode = 0x1f;
        switch (message)
        {
            case enterSizeMove:
                movingByTitle = pressed(1); // Left button, not keyboard Move
                break;
            case moving when movingByTitle:
                if (position() is { } cursor) PreviewWindowMerge(cursor);
                else ClearMergeHint();
                break;
            case cancelMode when movingByTitle:
            case exitSizeMove when movingByTitle:
                movingByTitle = false;
                var target = mergeTarget;
                ClearMergeHint();
                if (message == exitSizeMove && target != null && !pressed(0x1b) &&
                    position() is { } released && target.InHeader(released))
                {
                    // Never close the source HWND inside its own window procedure.
                    Dispatcher.UIThread.Post(() => MergeWindowInto(target));
                }
                break;
        }
    }

    private bool AcceptsDrop => IsVisible && WindowState != WindowState.Minimized &&
        !asking && OwnedWindows.Count == 0 && tabs.Count != 0;

    private bool InHeader(PixelPoint cursor)
    {
        if (!AcceptsDrop) return false;
        var point = this.PointToClient(cursor);
        // The system caption of a single terminal is above its client origin.
        // Keep the same drop area at the top when there is no tab strip.
        return cursor.Y >= Position.Y && point.X >= 0 && point.X < Bounds.Width && point.Y < TabBarHeight;
    }

    internal SessionWindow? DropWindow(PixelPoint screen, bool headerOnly)
    {
        SessionWindow? header = null, body = null;
        int bodies = 0;
        foreach (var candidate in app.Windows.Values)
        {
            if (candidate == this || !candidate.AcceptsDrop) continue;
            if (candidate.InHeader(screen))
            {
                if (header != null) return null; // Don't guess between overlapping tab bars.
                header = candidate;
            }
            else if (!headerOnly && new Rect(candidate.Bounds.Size).Contains(candidate.PointToClient(screen)))
            {
                body = candidate;
                bodies++;
            }
        }
        return header ?? (bodies == 1 ? body : null);
    }

    internal void PreviewWindowMerge(PixelPoint cursor)
    {
        var target = DropWindow(cursor, headerOnly: true);
        if (target == mergeTarget) return;
        ClearMergeHint();
        if (target == null) return;
        mergeTarget = target;
        mergeText.Text = $"Release to join {target.Caption}  ·  Esc to cancel";
        target.mergeText.Text = $"Add {Caption} as {(tabs.Count == 1 ? "a tab" : $"{tabs.Count} tabs")}";
        mergeCue.IsVisible = target.mergeCue.IsVisible = true;
    }

    internal void ClearMergeHint()
    {
        mergeCue.IsVisible = false;
        if (mergeTarget != null) mergeTarget.mergeCue.IsVisible = false;
        mergeTarget = null;
    }

    internal void MergeWindowInto(SessionWindow target)
    {
        ClearMergeHint();
        if (target == this || !AcceptsDrop || !target.AcceptsDrop || active == null) return;
        var selected = active;
        foreach (var session in tabs.ToArray()) app.Move(session, target.Group);
        target.Select(selected);
        target.Activate();
    }
}
