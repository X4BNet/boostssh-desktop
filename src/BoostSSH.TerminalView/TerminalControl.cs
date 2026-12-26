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
    private const double Inset = 5;
    private TerminalSnapshot? snapshot;
    private FontFamily fontFamily = new("Cascadia Mono, Consolas, DejaVu Sans Mono");
    private double fontSize = 15;
    private double cellWidth, cellHeight;
    private (int Columns, int Rows) requested;
    private readonly TerminalIme ime;

    public event Action<byte[]>? Input;
    public event Action<int, int>? ResizeRequested;
    public event Action<int>? ScrollRequested;

    public TerminalControl()
    {
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetAutomationId(this, "Terminal");
        AutomationProperties.SetName(this, "Terminal");
        ime = new TerminalIme(this);
        TextInputMethodClientRequested += (_, args) => args.Client = ime;
    }

    public TerminalSnapshot? Snapshot
    {
        get => snapshot;
        set
        {
            var before = snapshot;
            snapshot = value;
            if (before?.ScrollOffset != value?.ScrollOffset || before?.Columns != value?.Columns ||
                before?.AlternateScreen != value?.AlternateScreen || before?.Rows != value?.Rows)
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

    public override void Render(DrawingContext context)
    {
        var frame = snapshot;
        context.FillRectangle(Brush(frame?.Background ?? 0x10141c), new Rect(Bounds.Size));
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
        if (frame.CursorVisible)
        {
            var cursor = CursorRect;
            if (IsFocused) context.FillRectangle(Brush(0xe9efff, 140), cursor);
            else context.DrawRectangle(new Pen(Brush(0xe9efff, 150)), cursor);
        }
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
