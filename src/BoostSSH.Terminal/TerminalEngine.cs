using System.Text;
using System.Buffers;
using XTerm.Buffer;
using XTerm.Common;
using XTerm.Options;

namespace BoostSSH.Terminal;

/// <summary>
/// Single-owner worker-side VT state. Feed, resize and snapshot on the same serial queue.
/// XTerm.NET owns the circular history and recycles lines as they scroll off its end.
/// </summary>
public sealed class TerminalEngine : IDisposable
{
    public const int MaxColumns = 400;
    public const int MaxRows = 200;
    private readonly XTerm.Terminal terminal;
    private readonly TerminalSequenceGuard input = new();
    private readonly List<TerminalRun> runs = [];
    private readonly record struct CachedLine(long Version, TerminalLine View);
    // Keep at most two viewports of row references. Never pin a second copy of scrollback.
    private Dictionary<BufferLine, CachedLine> displayed = [], next = [];
    private ColorSnapshot? lastPalette;
    private bool lastReverse;
    private long sequence, bells;
    private string? directory;
    private string title = "";

    public event Action<byte[]>? ResponseRequested;

    public TerminalEngine(int columns = 80, int rows = 24, int scrollback = 10_000,
                          string terminalType = "linux", ThemeOptions? theme = null)
    {
        terminal = new(new TerminalOptions
        {
            Cols = Math.Clamp(columns, 1, MaxColumns),
            Rows = Math.Clamp(rows, 1, MaxRows),
            Scrollback = Math.Clamp(scrollback, 0, 100_000),
            TermName = terminalType,
            Theme = theme ?? new ThemeOptions
            {
                Foreground = "#d7dce5", Background = "#10141c",
                Blue = "#78a9ff", BrightBlue = "#a0c6ff"
            },
            // A text-only SSH session has no reason to accept images, clipboard access,
            // remote keyboard locks, desktop notifications or screen-content queries.
            KittyGraphicsEnabled = false, ITerm2ImagesEnabled = false, SixelEnabled = false,
            KittyKeyboardEnabled = false, KittyNotificationsEnabled = false,
            ClipboardWriteEnabled = false, ClipboardReadEnabled = false,
            ChecksumReportsEnabled = false, KeyboardActionModeAllowed = false
        });

        terminal.DataReceived += (_, e) => ResponseRequested?.Invoke(Encoding.UTF8.GetBytes(e.Data));
        terminal.RegisterCsiHandler("$|", _ => true); // Only the local viewport controls page width.
        terminal.RegisterCsiHandler("c", _ => ReportDevice());
        terminal.RegisterEscHandler("Z", ReportDevice);
        terminal.BellRang += (_, _) => bells++;
        terminal.OscReceived += (_, e) =>
        {
            if (e.Code == 7)
                directory = ParseRemoteDirectory(e.Data) ?? directory;
            if (e.Code is 0 or 2 && e.Data.Length <= 512 && !e.Data.Any(char.IsControl))
                title = e.Data;
        };
        terminal.RegisterEscHandler("c", () =>
        {
            directory = null;
            title = "";
            return false; // Continue normal RIS processing.
        });
    }

    private bool ReportDevice()
    {
        ResponseRequested?.Invoke("\e[?1;2c"u8.ToArray());
        return true;
    }

    public void Feed(ReadOnlySpan<byte> data)
    {
        input.Write(terminal, data);
        sequence++;
    }

    public void SetTheme(int id)
    {
        var theme = TerminalCatalog.Scheme(id).Theme();
        terminal.Options.Theme = theme;
        terminal.Colors.ApplyTheme(theme);
        sequence++;
    }

    public void FeedLatin1(ReadOnlySpan<byte> data)
    {
        byte[]? rented = null;
        Span<byte> utf8 = data.Length <= 1024 ? stackalloc byte[data.Length * 2]
            : (rented = ArrayPool<byte>.Shared.Rent(checked(data.Length * 2)));
        try
        {
            int length = 0;
            foreach (byte value in data)
            {
                if (value >= 128) utf8[length++] = (byte)(0xc0 | value >> 6);
                utf8[length++] = value < 128 ? value : (byte)(0x80 | value & 63);
            }
            Feed(utf8[..length]);
        }
        finally { if (rented != null) ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
    }

    public void Resize(int columns, int rows)
    {
        terminal.Resize(Math.Clamp(columns, 1, MaxColumns), Math.Clamp(rows, 1, MaxRows));
        sequence++;
    }

    public TerminalSnapshot Snapshot(int scrollOffset = 0)
    {
        var buffer = terminal.Buffer;
        int offset = Math.Clamp(scrollOffset, 0, buffer.YBase);
        var palette = terminal.Colors.Take();
        if (!ReferenceEquals(lastPalette, palette) || lastReverse != terminal.ReverseVideo)
        {
            displayed.Clear();
            lastPalette = palette;
            lastReverse = terminal.ReverseVideo;
        }
        var lines = new TerminalLine[terminal.Rows];
        for (int y = 0; y < lines.Length; ++y)
        {
            var row = buffer.Lines[buffer.YBase - offset + y]!;
            if (!displayed.TryGetValue(row, out var cached) || cached.Version != row.Version ||
                cached.View.IsWrapped != row.IsWrapped)
                cached = new(row.Version, CaptureLine(row, palette));
            next.Add(row, cached);
            lines[y] = cached.View;
        }
        (displayed, next) = (next, displayed);
        next.Clear();

        return new(sequence, terminal.Cols, terminal.Rows, buffer.X, buffer.Y,
            terminal.CursorVisible && offset == 0, buffer.YBase, offset, title, directory,
            bells, terminal.IsAlternateBufferActive, terminal.ApplicationCursorKeys,
            terminal.ApplicationKeypad, terminal.BracketedPasteMode, terminal.SendFocusEvents,
            (int)terminal.MouseTrackingMode, (int)terminal.MouseEncoding,
            terminal.ReverseVideo ? palette.Foreground : palette.Background, lines);
    }

    private TerminalLine CaptureLine(BufferLine line, ColorSnapshot palette)
    {
        // Avoid one allocated string and one IPC object per cell in normal ASCII output.
        Span<char> text = stackalloc char[MaxColumns];
        int count = 0, column = 0;
        var previous = AttributeData.Default;
        runs.Clear();
        int length = Math.Min(line.Length, MaxColumns);
        while (length > 0)
        {
            var last = line[length - 1];
            // Explicit spaces may separate words across a soft wrap, even on a cached row.
            if (last.Attributes != AttributeData.Default || !last.IsEmpty()) break;
            length--;
        }
        for (int x = 0; x < length; ++x)
        {
            var cell = line[x];

            var attr = cell.Attributes;
            var content = cell.Content;
            bool cluster = cell.Width > 1 || content.Length > 1;
            if (count > 0 && (previous != attr || cluster))
            {
                AddRun(column, count, new string(text[..count]), previous, palette, false);
                count = 0;
            }
            if (cluster)
            {
                AddRun(x, cell.Width, content, attr, palette, true);
                x += Math.Max(1, cell.Width) - 1;
                continue;
            }
            if (count == 0) column = x;
            text[count++] = cell.CodePoint == 0 ? ' ' : content[0];
            previous = attr;
        }
        if (count > 0) AddRun(column, count, new string(text[..count]), previous, palette, false);
        return new(line.IsWrapped, runs.ToArray());
    }

    private void AddRun(int x, int width, string text, AttributeData attr, ColorSnapshot palette, bool cluster)
    {
        int fg = palette.ResolveForeground(attr, true);
        int bg = palette.ResolveBackground(attr) ?? palette.Background;
        if (attr.IsInverse() ^ terminal.ReverseVideo) (fg, bg) = (bg, fg);
        var style = cluster ? TerminalStyle.Cluster : TerminalStyle.None;
        if (attr.IsBold()) style |= TerminalStyle.Bold;
        if (attr.IsItalic()) style |= TerminalStyle.Italic;
        if (attr.IsUnderline()) style |= TerminalStyle.Underline;
        if (attr.IsStrikethrough()) style |= TerminalStyle.Strike;
        if (attr.IsDim()) style |= TerminalStyle.Dim;
        if (attr.IsInvisible()) text = new string(' ', width);
        runs.Add(new(x, width, text, fg, bg, style));
    }

    // Preserve '+' and literal /../ on a remote Unix path. System.Uri canonicalizes
    // those path segments, which would change the meaning when a symlink is involved.
    private static string? ParseRemoteDirectory(string value)
    {
        if (value.Length > 512 || !value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return null;
        int slash = value.IndexOf('/', 7);
        if (slash < 0 || value.AsSpan(7, slash - 7).ContainsAny("@:?#\\")) return null;
        var path = value.AsSpan(slash);
        if (path.ContainsAny("?#\\\uFFFD")) return null;

        Span<byte> bytes = stackalloc byte[512 * 3];
        int used = Encoding.UTF8.GetBytes(path, bytes);
        int write = 0;
        for (int read = 0; read < used; ++read)
        {
            byte b = bytes[read];
            if (b == '%')
            {
                if (read + 2 >= used || Convert.FromHexString(bytes.Slice(read + 1, 2),
                    bytes.Slice(write, 1), out _, out _) != System.Buffers.OperationStatus.Done)
                    return null;
                read += 2;
            }
            else bytes[write] = b;
            ++write;
        }
        string result = Encoding.UTF8.GetString(bytes[..write]);
        return result.Contains('\uFFFD') || result.Any(char.IsControl) ? null : result;
    }

    public void Dispose() => terminal.Dispose();
}
