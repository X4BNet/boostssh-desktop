using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media.TextFormatting.Unicode;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;

namespace BoostSSH.Kubernetes;

/// <summary>
/// Project sanitized log lines directly into the terminal viewport. Log bytes
/// never enter the PTY parser. Only visible lines need terminal runs.
/// </summary>
internal sealed class LogTerminal
{
    private static readonly int[] Light = [0x696969, 0xb22222, 0x006400, 0xb8860b, 0x4169e1, 0x8b008b, 0x008b8b, 0x2f4f4f];
    private static readonly int[] Dark = [0x778899, 0xfa8072, 0x90ee90, 0xffd700, 0x87cefa, 0xdda0dd, 0x40e0d0, 0xf5f5f5];
    private static readonly TerminalLine Empty = new(false, []);
    private sealed record Line(int Number, string Text, LogSpan[] Spans, int Width, int Height);
    private readonly List<Line> lines = [];
    private TerminalColorScheme scheme = TerminalCatalog.Scheme(2);
    private LogHistory? history;
    private string filter = "";
    private int revision, columns = 80, rows = 24, offset;
    private long sequence;
    private bool wrap, colors = true;

    internal TerminalControl View { get; } = new() { IsReadOnly = true, FlowDirection = Avalonia.Media.FlowDirection.LeftToRight };
    internal ScrollBar Horizontal { get; } = new() { Orientation = Orientation.Horizontal, IsVisible = false, SmallChange = 1 };

    internal LogTerminal()
    {
        AutomationProperties.SetName(View, "Container logs");
        AutomationProperties.SetName(Horizontal, "Scroll log lines horizontally");
        View.ResizeRequested += Resize;
        View.ScrollRequested += Scroll;
        Horizontal.ValueChanged += (_, _) => Render();
        Render();
    }

    internal void Update(LogHistory source, string search)
    {
        if (history != source || filter != search)
        {
            history = source;
            filter = search;
            lines.Clear();
            revision = offset = 0;
            Horizontal.Value = 0;
        }
        else if (revision == source.Revision) return;

        int number = source.Dropped;
        lines.RemoveAll(line => line.Number <= source.Dropped);
        foreach (var (text, spans) in source.Lines)
        {
            if (++number <= revision || !text.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            var line = Measure(number, text, spans);
            lines.Add(line);
            // Keep the page stable if the reader has scrolled back.
            if (offset > 0) offset += line.Height;
        }
        revision = source.Revision;
        Render();
    }

    internal string Export() => string.Join(Environment.NewLine, lines.Select(line => line.Text));

    internal void Scroll(int value) { offset = value; Render(); }
    internal void SetTheme(int id) { scheme = TerminalCatalog.Scheme(id); Render(); }
    internal void SetColors(bool value) { colors = value; Render(); }
    internal void SetWrap(bool value)
    {
        wrap = value;
        Remeasure();
        Render();
    }

    internal void Resize(int width, int height)
    {
        bool reflow = wrap && width != columns;
        columns = width;
        rows = height;
        if (reflow) Remeasure();
        Render();
    }

    private void Remeasure()
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            lines[i] = Measure(line.Number, line.Text, line.Spans);
        }
    }

    private Line Measure(int number, string text, LogSpan[] spans)
    {
        var (width, height) = Layout(text, spans);
        return new(number, text, spans, width, height);
    }

    private void Render()
    {
        int height = 0, width = 0;
        foreach (var line in lines)
        {
            height += line.Height;
            width = Math.Max(width, line.Width);
        }
        Horizontal.Maximum = Math.Max(0, width - columns);
        Horizontal.IsVisible = Horizontal.Maximum > 0;
        if (Horizontal.Value > Horizontal.Maximum) Horizontal.Value = Horizontal.Maximum;
        Horizontal.ViewportSize = Horizontal.LargeChange = columns;
        int historyCount = Math.Max(0, height - rows);
        offset = Math.Clamp(offset, 0, historyCount);
        int top = offset - historyCount;
        var page = new TerminalLine[rows];
        Array.Fill(page, Empty);
        foreach (var line in lines)
        {
            if (top >= rows) break;
            if (top + line.Height > 0) Layout(line.Text, line.Spans, page, top);
            top += line.Height;
        }
        View.Snapshot = new(++sequence, columns, rows, 0, 0, false, historyCount, offset, "", null, 0,
            false, false, false, false, false, 0, 0, scheme.Background, page);
    }

    // Measure and draw with the same grapheme boundaries, tab stops and soft wraps.
    private (int Width, int Height) Layout(string text, LogSpan[] spans, TerminalLine[]? page = null, int top = 0)
    {
        int x = 0, y = top, left = (int)Horizontal.Value, style = 0;
        int[] palette = scheme.Id is 0 or 4 ? Light : Dark;
        List<TerminalRun>? runs = page == null ? null : [];
        for (int i = 0; i < text.Length;)
        {
            int start = i;
            int width = NextCell(text, ref i, x);
            if (wrap)
            {
                if (text[start] == '\t') width = Math.Min(width, columns - x);
                if (x == columns || x > 0 && x + width > columns)
                {
                    if (page != null && y >= 0) page[y] = new(y > top, runs!.ToArray());
                    runs?.Clear();
                    y++;
                    if (page != null && y >= page.Length) break;
                    x = 0;
                    if (text[start] == '\t') width = 8;
                }
                width = Math.Min(width, columns);
            }
            int column = x - left;
            x += width;
            if (page == null || y < 0 || x <= left) continue;
            if (column >= columns) break;
            while (style < spans.Length && start >= spans[style].Start + spans[style].Length) style++;
            var span = colors && style < spans.Length && spans[style].Start <= start ? spans[style] : default;
            int foreground = span.Color == 0 ? scheme.Foreground : palette[span.Color - 1];
            var flags = span.Bold ? TerminalStyle.Bold : TerminalStyle.None;
            string value;
            if (text[start] == '\t' || column < 0 || column + width > columns)
            {
                width = Math.Min(column + width, columns) - Math.Max(column, 0);
                column = Math.Max(column, 0);
                value = new string(' ', width);
            }
            else if (width > 1 || i - start > 1)
            {
                flags |= TerminalStyle.Cluster;
                value = text[start..i];
            }
            else
            {
                // Batch consecutive plain characters of the same style into one draw call.
                int end = style >= spans.Length ? text.Length :
                    start < spans[style].Start ? spans[style].Start : spans[style].Start + spans[style].Length;
                while (i < end && x < left + columns && IsPlain(text, i)) { i++; width++; x++; }
                value = text[start..i];
            }
            runs!.Add(new(column, width, value, foreground, scheme.Background, flags));
        }
        if (page != null && (uint)y < (uint)page.Length) page[y] = new(y > top, runs!.ToArray());
        return (wrap ? columns : x, y - top + 1);
    }

    private static bool IsPlain(string text, int i) =>
        text[i] is >= ' ' and < '\x7f' && (i + 1 == text.Length || text[i + 1] < 128);

    private static int NextCell(string text, ref int i, int column)
    {
        if (IsPlain(text, i)) { i++; return 1; }
        if (text[i] == '\t') { i++; return 8 - column % 8; }
        var glyph = text.AsSpan(i);
        int length = StringInfo.GetNextTextElementLength(glyph);
        i += length;
        var first = Codepoint.ReadAt(glyph, 0, out _);
        return first.EastAsianWidthClass is EastAsianWidthClass.Fullwidth or EastAsianWidthClass.Wide ||
            first.HasEmojiPresentation || (first.IsEmoji && glyph[..length].Contains('\ufe0f')) ? 2 : 1;
    }
}
