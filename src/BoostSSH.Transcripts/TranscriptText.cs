using System.Text;
using BoostSSH.Terminal;
using XTerm.Parser;

namespace BoostSSH.Transcripts;

internal sealed record TranscriptEvent(long Time, string Kind, string Text);

/// <summary>Projects terminal output to text without executing terminal effects or retaining alternate-screen content.</summary>
internal sealed class TranscriptText
{
    private readonly Action<TranscriptEvent> emit;
    private readonly bool utf8;
    private const int MaxLineLength = 8192;
    private readonly StringBuilder line = new();
    private readonly TerminalSequenceGuard input = new();
    private readonly ProjectionParser parser;
    private readonly TerminalSequenceGuard.WriteBytes write;
    // These aliases select ONE buffer, rather than nested independent modes.
    // Only their three XTSAVE values need to be retained, so remote input cannot
    // grow a saved-mode dictionary. Like the pinned renderer, RIS preserves them.
    private readonly bool?[] savedAlternate = new bool?[3];
    private bool alternate;
    private int cursor;
    private long timestamp, time;

    internal TranscriptText(Action<TranscriptEvent> emit, bool utf8 = true)
    {
        this.emit = emit;
        this.utf8 = utf8;
        parser = new(this);
        write = parser.Parse;
    }

    internal void Accept(ReadOnlySpan<byte> bytes, long time, bool finish = false)
    {
        this.time = time;
        if (utf8) input.Write(write, bytes);
        else
        {
            // The worker uses this same Latin-1 to UTF-8 mapping before parsing.
            Span<byte> encoded = stackalloc byte[2048];
            while (!bytes.IsEmpty)
            {
                int count = Math.Min(bytes.Length, encoded.Length / 2), length = 0;
                foreach (byte value in bytes[..count])
                {
                    if (value >= 128) encoded[length++] = (byte)(0xc0 | value >> 6);
                    encoded[length++] = value < 128 ? value : (byte)(0x80 | value & 63);
                }
                input.Write(write, encoded[..length]);
                bytes = bytes[count..];
            }
            encoded.Clear();
        }
        if (finish)
        {
            // The pinned byte parser has no end-of-stream overload. Its string
            // entry flushes an incomplete UTF-8 prefix as U+FFFD, just as the old
            // projection decoder did. No further input is accepted by a writer.
            parser.Parse(string.Empty);
            Line(false);
            if (alternate) emit(new(time, "TUI_END", ""));
        }
    }

    internal void Flush()
    {
        if (input.InGround && !alternate) Line(false);
    }

    // Use the renderer's pinned parser and shared prologue guard, rather than
    // interpreting a second, shorter CSI grammar. No terminal effect handlers
    // are installed: strings are consumed, and only text/control events below
    // can affect the transcript.
    private sealed class ProjectionParser(TranscriptText owner) : EscapeSequenceParser
    {
        protected override void OnPrint(int code)
        {
            Span<char> scalar = stackalloc char[2];
            int length = new Rune(code).EncodeToUtf16(scalar);
            owner.Print(scalar[..length]);
        }

        protected override void OnPrintByteRun(ReadOnlySpan<byte> run)
        {
            Span<char> scalar = stackalloc char[1];
            foreach (byte value in run)
            {
                scalar[0] = (char)value;
                owner.Print(scalar);
            }
        }

        protected override void OnExecute(int code) => owner.Control(code);
        protected override void OnCsi(string identifier, Params parameters) => owner.Command(identifier, parameters);
        protected override void OnEsc(string finalChar, string collected)
        {
            if (finalChar != "c" || collected.Length != 0) return;
            owner.Alternate(false);
            Reset();
        }
    }

    private void Print(ReadOnlySpan<char> scalar)
    {
        if (alternate) return;
        if (line.Length == 0) timestamp = time;
        Put(scalar);
    }

    private void Control(int code)
    {
        if (alternate) return;
        if (line.Length == 0) timestamp = time;
        switch (code)
        {
            case '\n': Line(true); break;
            case '\r': cursor = 0; break;
            case '\b':
                if (cursor > 0)
                {
                    --cursor;
                    if (cursor < line.Length && char.IsLowSurrogate(line[cursor])) --cursor;
                }
                break;
            case '\t':
                // HT moves the cursor without erasing text already under the tab.
                if (cursor == MaxLineLength) { Line(false); timestamp = time; }
                cursor += 8 - cursor % 8;
                if (cursor < line.Length && char.IsLowSurrogate(line[cursor])) ++cursor;
                break;
        }
    }

    private void Put(ReadOnlySpan<char> scalar)
    {
        if (cursor + scalar.Length > MaxLineLength) { Line(false); timestamp = time; }
        // Tabs and erasures can leave a gap. Materialize it only on write.
        if (cursor > line.Length) line.Append(' ', cursor - line.Length);
        foreach (char c in scalar)
        {
            if (cursor < line.Length) line[cursor] = c;
            else line.Append(c);
            ++cursor;
        }
        // An overwrite ending halfway through the previous scalar also replaces its low half.
        if (cursor < line.Length && char.IsLowSurrogate(line[cursor])) line.Remove(cursor, 1);
    }

    private void Command(string identifier, Params parameters)
    {
        if (identifier is "?h" or "?l" or "?s" or "?r")
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                int index = parameters.GetParam(i) switch { 47 => 0, 1047 => 1, 1049 => 2, _ => -1 };
                if (index < 0) continue;
                switch (identifier)
                {
                    case "?h": Alternate(true); break;
                    case "?l": Alternate(false); break;
                    case "?s": savedAlternate[index] = alternate; break;
                    case "?r":
                        if (savedAlternate[index] is { } saved) Alternate(saved);
                        break;
                }
            }
        }
        else if (!alternate && identifier is "C" or "a" or "D" or "G" or "`")
        {
            // CUF/HPR, CUB and CHA/HPA. Missing and zero parameters mean one.
            int amount = Math.Clamp(parameters.GetParam(0), 1, MaxLineLength);
            int column = identifier switch
            {
                "C" or "a" => cursor + amount,
                "D" => cursor - amount,
                _ => amount - 1
            };
            cursor = Math.Clamp(column, 0, MaxLineLength - 1);
            if (cursor < line.Length && char.IsLowSurrogate(line[cursor])) --cursor;
        }
        else if (!alternate && cursor < line.Length && identifier is "X" or "P" or "@")
        {
            // ECH, DCH and ICH leave the cursor in place. Treat a surrogate pair
            // as a unit at both the edit boundary and the retained line limit.
            int count = Math.Clamp(parameters.GetParam(0), 1, MaxLineLength - cursor);
            if (identifier == "@")
            {
                int keep = MaxLineLength - count;
                if (keep < line.Length && char.IsLowSurrogate(line[keep])) --keep;
                if (keep < line.Length) line.Length = keep;
                if (cursor < line.Length) line.Insert(cursor, " ", count);
                return;
            }
            int end = Math.Min(cursor + count, line.Length);
            if (end < line.Length && char.IsLowSurrogate(line[end])) ++end;
            if (identifier == "P") line.Remove(cursor, end - cursor);
            else if (end == line.Length) line.Length = cursor;
            else for (int i = cursor; i < end; ++i) line[i] = ' ';
        }
        else if (!alternate && identifier == "K")
        {
            int mode = parameters.GetParam(0);
            if (mode == 0) line.Length = Math.Min(cursor, line.Length);
            else if (mode == 2) line.Clear();
            else if (mode == 1)
            {
                // EL 1 includes the cell under the cursor, including both halves of a scalar.
                int end = cursor + 1;
                if (end < line.Length && char.IsLowSurrogate(line[end])) ++end;
                if (end >= line.Length) line.Clear();
                else for (int i = 0; i < end; i++) line[i] = ' ';
            }
        }
    }

    private void Alternate(bool enabled)
    {
        if (alternate == enabled) return;
        if (enabled) Line(false);
        alternate = enabled;
        emit(new(time, enabled ? "TUI_START" : "TUI_END", ""));
    }

    private void Line(bool includeEmpty)
    {
        if (line.Length != 0 || includeEmpty) emit(new(timestamp, "OUTPUT", line.ToString()));
        line.Clear();
        cursor = 0;
    }
}
