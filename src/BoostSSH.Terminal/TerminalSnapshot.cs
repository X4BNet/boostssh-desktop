using System.Text;
using System.Text.Json.Serialization;

namespace BoostSSH.Terminal;

[Flags]
public enum TerminalStyle
{
    None = 0, Bold = 1, Italic = 2, Underline = 4, Strike = 8, Dim = 16, Cluster = 32
}

/// <summary>
/// A compact run of equally styled one-column BMP cells, or one indivisible grapheme.
/// RGB values are packed as 0xRRGGBB. Column numbers are zero-based.
/// </summary>
public readonly record struct TerminalRun(
    [property: JsonPropertyName("x")] int Column,
    [property: JsonPropertyName("w")] int Width,
    [property: JsonPropertyName("t")] string Text,
    [property: JsonPropertyName("f")] int Foreground,
    [property: JsonPropertyName("b")] int Background,
    [property: JsonPropertyName("s")] TerminalStyle Style);

public sealed record TerminalLine(bool IsWrapped, TerminalRun[] Runs)
{
    /// <summary>Copy an inclusive cell range. Selecting either half of a wide glyph copies the whole glyph.</summary>
    public string Text(int start = 0, int end = int.MaxValue, bool trimRight = true)
    {
        var text = new StringBuilder();
        foreach (var run in Runs)
        {
            int first = Math.Max(run.Column, start);
            int last = Math.Min(run.Column + run.Width - 1, end);
            if (first > last) continue;
            if ((run.Style & TerminalStyle.Cluster) != 0) text.Append(run.Text);
            else text.Append(run.Text, first - run.Column, last - first + 1);
        }
        return trimRight ? text.ToString().TrimEnd(' ') : text.ToString();
    }
}

public readonly record struct CellPosition(int Column, int Row);

/// <summary>Only the requested viewport crosses the worker boundary. Scroll offset zero is live.</summary>
public sealed record TerminalSnapshot(
    long Sequence, int Columns, int Rows, int CursorX, int CursorY, bool CursorVisible,
    int HistoryCount, int ScrollOffset, string Title, string? WorkingDirectory, long BellCount,
    bool AlternateScreen, bool ApplicationCursorKeys, bool ApplicationKeypad,
    bool BracketedPaste, bool ReportFocus, int MouseMode, int MouseEncoding, int Background,
    TerminalLine[] Lines)
{
    /// <summary>Physical rows as displayed, omitting trailing empty rows.</summary>
    public string VisibleText() =>
        string.Join('\n', Lines.Select(line => line.Text())).TrimEnd('\n');

    /// <summary>Expand over non-whitespace cells, including wrapped lines and wide glyphs.</summary>
    public (CellPosition Start, CellPosition End)? WordAt(CellPosition point)
    {
        bool IsWord(int index)
        {
            int column = index % Columns;
            foreach (var run in Lines[index / Columns].Runs)
            {
                if (column < run.Column || column >= run.Column + run.Width) continue;
                int offset = run.Style.HasFlag(TerminalStyle.Cluster) ? 0 : column - run.Column;
                return !char.IsWhiteSpace(run.Text[offset]);
            }
            return false;
        }

        if ((uint)point.Column >= (uint)Columns || (uint)point.Row >= (uint)Rows) return null;
        int first = point.Row * Columns + point.Column, last = first;
        if (!IsWord(first)) return null;
        while (first > 0 && (first % Columns != 0 || Lines[first / Columns].IsWrapped)
               && IsWord(first - 1)) first--;
        while (last + 1 < Rows * Columns &&
               ((last + 1) % Columns != 0 || Lines[(last + 1) / Columns].IsWrapped)
               && IsWord(last + 1)) last++;
        return (new(first % Columns, first / Columns), new(last % Columns, last / Columns));
    }

    /// <summary>Only visible HTTP(S) text can be followed, never a hidden OSC target.</summary>
    public Uri? WebLinkAt(CellPosition point)
    {
        if (WordAt(point) is not { } word) return null;
        // Keep parentheses belonging to the URL, including a balanced pair at the end.
        const string punctuation = "<>\"',.";
        var target = Select(word.Start, word.End).AsSpan().TrimStart(punctuation + "(").TrimEnd(punctuation);
        int unmatched = target.Count(')') - target.Count('(');
        while (unmatched-- > 0 && target.EndsWith(")"))
            target = target[..^1].TrimEnd(punctuation);
        return Uri.TryCreate(target.ToString(), UriKind.Absolute, out var uri) &&
               uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 ? uri : null;
    }

    /// <summary>Copy in reading order. Soft wraps are not hard line breaks.</summary>
    public string Select(CellPosition start, CellPosition end)
    {
        if ((start.Row, start.Column).CompareTo((end.Row, end.Column)) > 0)
            (start, end) = (end, start);

        var result = new StringBuilder();
        for (int y = Math.Max(0, start.Row); y <= Math.Min(end.Row, Lines.Length - 1); y++)
        {
            if (y > start.Row && !Lines[y].IsWrapped) result.Append("\r\n");
            result.Append(Lines[y].Text(y == start.Row ? start.Column : 0,
                                        y == end.Row ? end.Column : Columns - 1,
                                        y == end.Row || y + 1 >= Lines.Length || !Lines[y + 1].IsWrapped));
        }
        return result.ToString();
    }
}
