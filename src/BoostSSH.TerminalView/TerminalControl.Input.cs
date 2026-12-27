using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using BoostSSH.Terminal;

namespace BoostSSH.TerminalView;

public sealed partial class TerminalControl
{
    private (CellPosition Start, CellPosition End)? selection;
    private CellPosition? dragStart;
    private CellPosition dragCell;
    private int mouseButton = 3;
    public string TerminalType { get; set; } = "linux";
    public int BackspaceCharacter { get; set; } = 127;
    public event Action<Uri>? LinkRequested;

    public string SelectedText => selection is { } s ? snapshot!.Select(s.Start, s.End) : "";

    public void SelectAll()
    {
        if (snapshot == null) return;
        selection = (new(0, 0), new(snapshot.Columns - 1, snapshot.Rows - 1));
        InvalidateVisual();
    }

    private void ClearSelection()
    {
        selection = null;
        dragStart = null;
        InvalidateVisual();
    }

    public async Task CopyAsync()
    {
        var text = SelectedText;
        if (text.Length > 0 && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    public async Task PasteAsync()
    {
        if (IsReadOnly) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard &&
            await clipboard.TryGetTextAsync() is { } text)
            Send(TerminalInput.Paste(text, snapshot?.BracketedPaste == true));
    }

    private void Send(string? text)
    {
        if (IsReadOnly || string.IsNullOrEmpty(text)) return;
        SendUserInput((UseUtf8 ? Encoding.UTF8 : Encoding.Latin1).GetBytes(text));
    }

    /// <summary>Send already encoded user input through the same path as typing.</summary>
    public void SendUserInput(byte[] input)
    {
        if (IsReadOnly || input.Length == 0) return;
        ClearSelection();
        if (snapshot?.ScrollOffset > 0) ScrollRequested?.Invoke(0);
        Input?.Invoke(input);
    }

    private void Scroll(int lines)
    {
        if (snapshot != null)
            ScrollRequested?.Invoke(Math.Clamp(snapshot.ScrollOffset + lines, 0, snapshot.HistoryCount));
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        Send(e.Text);
        e.Handled = true;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (!IsReadOnly && snapshot?.ReportFocus == true) Input?.Invoke("\e[I"u8.ToArray());
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        if (!IsReadOnly && snapshot?.ReportFocus == true) Input?.Invoke("\e[O"u8.ToArray());
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var key = e.Key;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        e.Handled = true;
        if (ctrl && ((shift && key == Key.C) || key == Key.Insert)) { _ = CopyAsync(); return; }
        if (shift && ((ctrl && key == Key.V) || key == Key.Insert)) { _ = PasteAsync(); return; }
        if (ctrl && shift && key == Key.A) { SelectAll(); return; }
        if ((shift || IsReadOnly) && key is Key.PageUp or Key.PageDown)
        {
            Scroll((snapshot?.Rows ?? 1) * (key == Key.PageUp ? 1 : -1));
            return;
        }
        if (IsReadOnly)
        {
            switch (key)
            {
                case Key.Up: Scroll(1); break;
                case Key.Down: Scroll(-1); break;
                case Key.Home: Scroll(snapshot?.HistoryCount ?? 0); break;
                case Key.End: Scroll(-(snapshot?.ScrollOffset ?? 0)); break;
                default: e.Handled = false; break;
            }
            return;
        }

        string? sequence = null;
        if (snapshot?.ApplicationKeypad == true) sequence = Keypad(e.PhysicalKey);
        sequence ??= key switch
        {
            Key.Enter => "\r", Key.Escape => "\e", Key.Tab => shift ? "\e[Z" : "\t",
            Key.Back => BackspaceCharacter == 8 ? "\b" : "\x7f",
            Key.Insert => "\e[2~", Key.Delete => "\e[3~",
            Key.PageUp => "\e[5~", Key.PageDown => "\e[6~",
            Key.Home => TerminalType.StartsWith("xterm", StringComparison.Ordinal) ? "\eOH" : "\e[1~",
            Key.End => TerminalType.StartsWith("xterm", StringComparison.Ordinal) ? "\eOF" : "\e[4~",
            Key.Up => Arrow('A'), Key.Down => Arrow('B'), Key.Right => Arrow('C'), Key.Left => Arrow('D'),
            >= Key.F1 and <= Key.F12 => TerminalInput.FunctionKey(key - Key.F1 + 1, TerminalType),
            _ => null
        };
        if (sequence == null && ctrl && !alt)
        {
            char symbol = key switch
            {
                >= Key.A and <= Key.Z => (char)('a' + (key - Key.A)),
                >= Key.D0 and <= Key.D9 => (char)('0' + (key - Key.D0)),
                Key.Space => ' ',
                _ => e.KeySymbol is { Length: 1 } ? e.KeySymbol[0] : '\0'
            };
            sequence = TerminalInput.Control(symbol, TerminalType);
        }
        if (sequence == null && alt && !ctrl && !string.IsNullOrEmpty(e.KeySymbol))
            sequence = "\e" + e.KeySymbol;
        e.Handled = sequence != null;
        Send(sequence);

        string Arrow(char direction) =>
            TerminalInput.Cursor(direction, snapshot?.ApplicationCursorKeys == true, shift, alt, ctrl);
    }

    private static string? Keypad(PhysicalKey key) => key switch
    {
        >= PhysicalKey.NumPad0 and <= PhysicalKey.NumPad9 => "\eO" + (char)('p' + (key - PhysicalKey.NumPad0)),
        PhysicalKey.NumPadDivide => "\eOo", PhysicalKey.NumPadMultiply => "\eOj",
        PhysicalKey.NumPadSubtract => "\eOm", PhysicalKey.NumPadAdd => "\eOk",
        PhysicalKey.NumPadEnter => "\eOM", PhysicalKey.NumPadEqual => "\eOX",
        PhysicalKey.NumPadDecimal => "\eOn", PhysicalKey.NumPadComma => "\eOl",
        _ => null
    };

    private CellPosition Position(Point point) => new(
        Math.Clamp((int)((point.X - Inset) / cellWidth), 0, snapshot!.Columns - 1),
        Math.Clamp((int)((point.Y - Inset) / cellHeight), 0, snapshot.Rows - 1));

    private bool ForwardMouse(PointerEventArgs e, int button, bool release = false, bool motion = false)
    {
        // A press already sent to the remote program still needs its release,
        // even if Shift was pressed or the viewport scrolled in the meantime.
        if (IsReadOnly || snapshot is not { MouseMode: > 0 } ||
            (!release && (snapshot.ScrollOffset != 0 || e.KeyModifiers.HasFlag(KeyModifiers.Shift))))
            return false;
        var p = e.GetPosition(this);
        int mods = (e.KeyModifiers.HasFlag(KeyModifiers.Control) ? 16 : 0)
            | (e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? 8 : 0);
        var data = TerminalInput.Mouse(snapshot, button, Position(p), release, motion,
            Math.Max(0, (int)(p.X - Inset)), Math.Max(0, (int)(p.Y - Inset)), mods);
        if (data.Length > 0) Input?.Invoke(data);
        e.Handled = true;
        return true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var props = e.GetCurrentPoint(this).Properties;
        int button = props.IsRightButtonPressed ? 2 : props.IsMiddleButtonPressed ? 1 : 0;
        if (ForwardMouse(e, button))
        {
            mouseButton = button;
            e.Pointer.Capture(this);
            return;
        }
        if (snapshot == null || button != 0) return;
        ClearSelection();
        var cell = Position(e.GetPosition(this));
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && snapshot.WebLinkAt(cell) is { } uri)
        {
            LinkRequested?.Invoke(uri);
            e.Handled = true;
            return;
        }
        if (e.ClickCount == 2) selection = snapshot.WordAt(cell);
        else if (e.ClickCount >= 3)
            selection = (new(0, cell.Row), new(snapshot.Columns - 1, cell.Row));
        dragStart = dragCell = cell;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (dragStart is not { } first)
        {
            ForwardMouse(e, mouseButton, motion: true);
            return;
        }
        var cell = Position(e.GetPosition(this));
        if (cell != dragCell)
        {
            dragCell = cell;
            selection = (first, cell);
            InvalidateVisual();
        }
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (mouseButton != 3) ForwardMouse(e, mouseButton, release: true);
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        mouseButton = 3;
        dragStart = null;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Delta.Y == 0) return;
        if (ForwardMouse(e, e.Delta.Y > 0 ? 64 : 65)) return;
        Scroll(3 * Math.Sign(e.Delta.Y));
        e.Handled = true;
    }
}
