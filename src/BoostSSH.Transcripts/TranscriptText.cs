using System.Text;

namespace BoostSSH.Transcripts;

internal sealed record TranscriptEvent(long Time, string Kind, string Text);

/// <summary>Projects terminal output to text without executing terminal effects or retaining alternate-screen content.</summary>
internal sealed class TranscriptText(Action<TranscriptEvent> emit)
{
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder line = new(), parameters = new();
    private readonly HashSet<string> alternate = [];
    private enum Escape { Normal, Start, Csi, Intermediate, String, StringEscape }
    private Escape state;
    private int cursor;
    private long timestamp;

    internal void Accept(ReadOnlySpan<byte> input, long time, bool finish = false)
    {
        Span<char> buffer = stackalloc char[2048];
        bool complete;
        do
        {
            decoder.Convert(input, buffer, finish, out int used, out int count, out complete);
            input = input[used..];
            foreach (char c in buffer[..count]) Consume(c, time);
        } while (!complete);
        buffer.Clear();
        if (finish)
        {
            Line(false);
            if (alternate.Count != 0) emit(new(time, "TUI_END", ""));
        }
    }

    internal void Flush()
    {
        if (state == Escape.Normal && alternate.Count == 0) Line(false);
    }

    private void Consume(char c, long time)
    {
        switch (state)
        {
            case Escape.String:
            case Escape.StringEscape:
                if (c == '\a' || state == Escape.StringEscape && c == '\\') state = Escape.Normal;
                else state = c == '\e' ? Escape.StringEscape : Escape.String;
                return;
            case Escape.Intermediate:
                state = Escape.Normal;
                return;
            case Escape.Start:
                if (c == 'c' && alternate.Count != 0)
                {
                    alternate.Clear();
                    emit(new(time, "TUI_END", ""));
                }
                state = c switch
                {
                    '[' => Escape.Csi,
                    ']' or 'P' or '_' or '^' => Escape.String,
                    >= ' ' and <= '/' => Escape.Intermediate,
                    _ => Escape.Normal
                };
                parameters.Clear();
                return;
            case Escape.Csi:
                if (c is >= '@' and <= '~')
                {
                    Command(c, parameters.ToString(), time);
                    state = Escape.Normal;
                }
                else if (parameters.Length < 128) parameters.Append(c);
                else state = Escape.Normal;
                return;
        }

        if (c == '\e') { state = Escape.Start; return; }
        if (alternate.Count != 0) return;
        if (line.Length == 0) timestamp = time;
        switch (c)
        {
            case '\n': Line(true); break;
            case '\r': cursor = 0; break;
            case '\b': cursor = Math.Max(0, cursor - 1); break;
            case '\t':
                int spaces = 8 - cursor % 8;
                while (spaces-- > 0) Put(' ', time);
                break;
            default:
                if (!char.IsControl(c)) Put(c, time);
                break;
        }
    }

    private void Put(char c, long time)
    {
        if (cursor >= 8192) { Line(false); timestamp = time; }
        if (cursor < line.Length) line[cursor] = c;
        else line.Append(c);
        ++cursor;
    }

    private void Command(char command, string args, long time)
    {
        if (args.StartsWith('?') && command is 'h' or 'l')
        {
            bool wasAlternate = alternate.Count != 0;
            foreach (var mode in args[1..].Split(';'))
            {
                if (mode is not ("47" or "1047" or "1049")) continue;
                if (command == 'h') alternate.Add(mode);
                else alternate.Remove(mode);
            }
            if (!wasAlternate && alternate.Count != 0)
            {
                Line(false);
                emit(new(time, "TUI_START", ""));
            }
            else if (wasAlternate && alternate.Count == 0) emit(new(time, "TUI_END", ""));
        }
        else if (alternate.Count == 0 && command == 'K')
        {
            if (args == "2") { line.Clear(); cursor = 0; }
            else if (args is "" or "0") line.Length = Math.Min(cursor, line.Length);
        }
    }

    private void Line(bool includeEmpty)
    {
        if (line.Length != 0 || includeEmpty) emit(new(timestamp, "OUTPUT", line.ToString()));
        line.Clear();
        cursor = 0;
    }
}
