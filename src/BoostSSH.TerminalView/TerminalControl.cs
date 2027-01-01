using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using BoostSSH.Terminal;

namespace BoostSSH.TerminalView;

/// <summary>The desktop displays a viewport. Only the connection worker parses PTY output.</summary>
public sealed partial class TerminalControl : Control
{
    private double Inset => 5 + terminalMargin;
    private int terminalMargin;
    private bool readOnly;
    private bool bellFlash;
    private IDisposable? bellReset;
    private TerminalSnapshot? snapshot;
    private FontFamily fontFamily = new("Cascadia Mono, Consolas, DejaVu Sans Mono");
    private double fontSize = 15;
    private double cellWidth, cellHeight;
    private (int Columns, int Rows) requested;
    private readonly TerminalIme ime;

    public event Action<byte[]>? Input;
    public event Action<int, int>? ResizeRequested;
    public event Action<int>? ScrollRequested;
    public event Action? SoundBellRequested;
    /// <summary>Display a stream with local selection and navigation only.</summary>
    public bool IsReadOnly
    {
        get => readOnly;
        set
        {
            if (readOnly == value) return;
            readOnly = value;
            InputMethod.SetIsInputMethodEnabled(this, !value);
            InvalidateVisual();
        }
    }

    public bool UseUtf8 { get; set; } = true;
    public int BellMode { get; set; }
    public int BackgroundColor { get; set; } = 0x10141c;
    public int CursorColor { get; set; } = 0xe9efff;
    public int TerminalMargin
    {
        get => terminalMargin;
        set { int next = Math.Clamp(value, 0, 100); if (next == terminalMargin) return; terminalMargin = next; MetricsChanged(); }
    }

    public TerminalControl()
    {
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetAutomationId(this, "Terminal");
        AutomationProperties.SetName(this, "Terminal");
        ime = new TerminalIme(this);
        TextInputMethodClientRequested += (_, args) => { if (!IsReadOnly) args.Client = ime; };
        DetachedFromVisualTree += (_, _) => { bellReset?.Dispose(); bellReset = null; bellFlash = false; };
    }

    public TerminalSnapshot? Snapshot
    {
        get => snapshot;
        set
        {
            var before = snapshot;
            snapshot = value;
            if (before != null && value?.BellCount > before.BellCount)
            {
                if (BellMode == 1) SoundBellRequested?.Invoke();
                else if (BellMode == 2) FlashBell();
            }
            // A repaint can replace the selected text without moving the viewport.
            if (before?.ScrollOffset != value?.ScrollOffset || before?.Columns != value?.Columns ||
                before?.AlternateScreen != value?.AlternateScreen || before?.Rows != value?.Rows ||
                selection is { } range && before?.Select(range.Start, range.End) != value?.Select(range.Start, range.End))
                ClearSelection();
            ime.UpdateCursor();
            if (ControlAutomationPeer.FromElement(this) is TerminalPeer peer)
                peer.Notify(before?.VisibleText() ?? "");
            InvalidateVisual();
        }
    }

    public FontFamily FontFamily
    {
        get => fontFamily;
        set { fontFamily = value; MetricsChanged(); }
    }

    public double FontSize
    {
        get => fontSize;
        set { fontSize = Math.Clamp(value, 4, 96); MetricsChanged(); }
    }

    private void MetricsChanged()
    {
        cellWidth = 0;
        InvalidateArrange();
        InvalidateVisual();
    }

    private FormattedText Format(string text, TerminalStyle style, IBrush foreground)
    {
        var face = new Typeface(fontFamily,
            style.HasFlag(TerminalStyle.Italic) ? FontStyle.Italic : FontStyle.Normal,
            style.HasFlag(TerminalStyle.Bold) ? FontWeight.Bold : FontWeight.Normal);
        return new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, fontSize, foreground);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (cellWidth == 0)
        {
            var measure = Format("M", TerminalStyle.None, Brushes.White);
            cellWidth = Math.Max(1, measure.Width);
            cellHeight = Math.Ceiling(Math.Max(fontSize * 1.15, measure.Height));
        }
        int cols = Math.Clamp((int)((finalSize.Width - 2 * Inset) / cellWidth), 1, TerminalEngine.MaxColumns);
        int rows = Math.Clamp((int)((finalSize.Height - 2 * Inset) / cellHeight), 1, TerminalEngine.MaxRows);
        if (requested != (cols, rows) && finalSize.Width > 2 * Inset && finalSize.Height > 2 * Inset)
        {
            requested = (cols, rows);
            ResizeRequested?.Invoke(cols, rows);
        }
        return finalSize;
    }

    private Rect CellRect(int x, int y, int width = 1) =>
        new(Inset + x * cellWidth, Inset + y * cellHeight, width * cellWidth, cellHeight);

    private Rect CursorRect => CellRect(snapshot?.CursorX ?? 0, snapshot?.CursorY ?? 0);

    private static SolidColorBrush Brush(int rgb, byte alpha = 255) =>
        new(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    public void FlashBell()
    {
        bellReset?.Dispose();
        bellFlash = true;
        InvalidateVisual();
        bellReset = Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            bellFlash = false;
            bellReset = null;
            InvalidateVisual();
        }, TimeSpan.FromMilliseconds(180));
    }

    public override void Render(DrawingContext context)
    {
        var frame = snapshot;
        context.FillRectangle(Brush(frame?.Background ?? BackgroundColor), new Rect(Bounds.Size));
        if (frame == null || cellWidth == 0) return;

        for (int row = 0; row < frame.Rows; ++row)
        {
            foreach (var run in frame.Lines[row].Runs)
            {
                var rect = CellRect(run.Column, row, run.Width);
                if (run.Background != frame.Background) context.FillRectangle(Brush(run.Background), rect);
                var foreground = Brush(run.Foreground, run.Style.HasFlag(TerminalStyle.Dim) ? (byte)155 : (byte)255);
                var text = Format(run.Text, run.Style, foreground);
                context.DrawText(text, new Point(rect.Left, rect.Top + (rect.Height - text.Height) / 2));
                if (run.Style.HasFlag(TerminalStyle.Underline))
                    context.FillRectangle(foreground, new Rect(rect.Left, rect.Bottom - 2, rect.Width, 1));
                if (run.Style.HasFlag(TerminalStyle.Strike))
                    context.FillRectangle(foreground, new Rect(rect.Left, rect.Center.Y, rect.Width, 1));
            }
        }

        if (selection is { } range)
        {
            var (a, b) = range;
            if ((a.Row, a.Column).CompareTo((b.Row, b.Column)) > 0) (a, b) = (b, a);
            var highlight = Brush(0x78adff, 100);
            for (int row = a.Row; row <= b.Row; row++)
            {
                int left = row == a.Row ? a.Column : 0;
                int right = row == b.Row ? b.Column : frame.Columns - 1;
                context.FillRectangle(highlight, CellRect(left, row, right - left + 1));
            }
        }
        if (!IsReadOnly && frame.CursorVisible)
        {
            var cursor = CursorRect;
            if (IsFocused) context.FillRectangle(Brush(CursorColor, 140), cursor);
            else context.DrawRectangle(new Pen(Brush(CursorColor, 150)), cursor);
        }
        if (bellFlash) context.FillRectangle(Brush(CursorColor, 60), new Rect(Bounds.Size));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TerminalPeer(this);

    private sealed class TerminalPeer(TerminalControl control) : ControlAutomationPeer(control), IValueProvider
    {
        protected override string GetClassNameCore() => nameof(TerminalControl);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;
        public bool IsReadOnly => true;
        public string Value => control.snapshot?.VisibleText() ?? "";
        public void SetValue(string? value) => throw new InvalidOperationException("The terminal display is read-only.");
        internal void Notify(string previous) => RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, previous, Value);
    }

    private sealed class TerminalIme(TerminalControl control) : TextInputMethodClient
    {
        public override Visual TextViewVisual => control;
        public override bool SupportsPreedit => false;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override Rect CursorRectangle => control.CursorRect;
        public override TextSelection Selection { get => default; set { } }
        internal void UpdateCursor() => RaiseCursorRectangleChanged();
    }
}
