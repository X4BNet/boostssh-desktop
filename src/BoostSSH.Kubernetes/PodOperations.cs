using System.Text;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

/// <summary>Bind a pod activity to both the pod UID and the container instance.</summary>
internal sealed record PodContainer(string Namespace, string Pod, string Uid, string Name, string Instance)
{
    public override string ToString() => $"{Pod} / {Name}";

    internal JsonObject Args() => new() { ["namespace"] = Namespace, ["pod"] = Pod, ["uid"] = Uid, ["container"] = Name };
    internal JsonObject Target() => new() { ["version"] = "v1", ["resource"] = "pods",
        ["namespace"] = Namespace, ["name"] = Pod, ["uid"] = Uid };

    internal static IEnumerable<PodContainer> From(JsonNode pod)
    {
        var meta = pod["metadata"];
        var spec = pod["spec"];
        string uid = meta.Str("uid"), ns = meta.Str("namespace"), name = meta.Str("name");
        if (uid.Length == 0 || name.Length == 0 || ns.Length == 0) yield break;
        foreach (var (containers, statuses) in new[] { ("containers", "containerStatuses"),
                    ("initContainers", "initContainerStatuses"), ("ephemeralContainers", "ephemeralContainerStatuses") })
        foreach (var container in (spec?[containers]).Items())
        {
            string selected = container.Str("name");
            if (selected.Length == 0) continue;
            var state = pod["status"]?[statuses].Items().FirstOrDefault(s => s.Str("name") == selected);
            yield return new(ns, name, uid, selected, state.Str("containerID") + "/" + state.Str("restartCount"));
        }
    }

    internal async Task Check(WorkspaceClient client, CancellationToken token)
    {
        var pod = await client.Call("get", Target(), token);
        if (pod == null || !From(pod).Contains(this))
            throw new InvalidDataException("The pod or container changed. Reopen the pod before continuing.");
    }

    internal JsonObject Logs(int tail, bool follow, bool previous, bool timestamps)
    {
        if (tail is < 1 or > 10_000) throw new InvalidDataException("Enter 1 to 10,000 lines.");
        var args = Args();
        args["follow"] = follow && !previous;
        args["previous"] = previous;
        args["tail"] = tail;
        args["timestamps"] = timestamps;
        return args;
    }

    // Only construct an argv array. No local shell or environment expansion.
    internal JsonObject Execution(string program, string arguments, bool attach, bool tty)
    {
        var args = Args();
        args["attach"] = attach;
        args["tty"] = tty;
        if (attach) return args;
        if (string.IsNullOrWhiteSpace(program)) throw new InvalidDataException("Choose an executable.");
        var argv = new JsonArray(program);
        if (arguments.Length > 0)
            foreach (var argument in arguments.ReplaceLineEndings("\n").Split('\n')) argv.Add(argument);
        args["command"] = argv;
        return args;
    }
}

// Each stream has its own decoder so split multibyte sequences and partial
// lines cannot bleed across pods. The shared history evicts complete lines.
internal readonly record struct LogSpan(int Start, int Length, int Color, bool Bold);

internal sealed class LogHistory(int maxChars = 2 * 1024 * 1024, int maxLines = 10_000)
{
    private readonly Queue<(string Text, LogSpan[] Spans)> lines = new();
    private int length, styleCount;
    internal int Dropped { get; private set; }
    internal int Revision { get; private set; }
    internal IEnumerable<(string Text, LogSpan[] Spans)> Lines => lines;
    internal void Append(string line, LogSpan[]? spans = null)
    {
        if (line.Length > maxChars)
        {
            line = line[^maxChars..];
            spans = null;
        }
        while (lines.Count >= maxLines || length + line.Length > maxChars)
        {
            var old = lines.Dequeue();
            length -= old.Text.Length;
            styleCount -= old.Spans.Length;
            Dropped++;
        }
        // Keep all text even if a source changes colors on every character.
        if (spans == null || spans.Length + styleCount > 4096) spans = [];
        lines.Enqueue((line, spans));
        styleCount += spans.Length;
        length += line.Length;
        Revision++;
    }

    internal string Text(string search, List<LogSpan>? styles = null)
    {
        var text = new StringBuilder(search.Length == 0 ? length : Math.Min(length, 4096));
        bool first = true;
        foreach (var line in lines)
        {
            if (!line.Text.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            if (!first) text.AppendLine();
            first = false;
            if (styles != null)
                foreach (var span in line.Spans) styles.Add(span with { Start = text.Length + span.Start });
            text.Append(line.Text);
        }
        return text.ToString();
    }
}

internal sealed class LogSource(LogHistory history, string label)
{
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder pending = new();
    private readonly List<LogSpan> spans = [];
    private readonly StringBuilder control = new();
    private int start, color;
    private bool bold;
    private enum Mode { Text, Escape, Csi, Discard, Terminator }
    private Mode mode;

    internal void Feed(ReadOnlySpan<byte> chunk, bool eof = false)
    {
        Span<char> chars = stackalloc char[1024];
        bool complete;
        do
        {
            decoder.Convert(chunk, chars, eof, out int bytes, out int written, out complete);
            chunk = chunk[bytes..];
            foreach (char ch in chars[..written])
            {
                if (ch == '\n') { mode = Mode.Text; Flush(); }
                else if (mode != Mode.Text || ch == '\e') Escape(ch);
                else if (ch == '\t' || !char.IsControl(ch))
                {
                    // A newline at the limit terminates this chunk, not a second empty line.
                    if (pending.Length >= 32768 && !char.IsHighSurrogate(pending[^1])) Flush();
                    pending.Append(ch);
                }
            }
        } while (!complete);
        if (eof && pending.Length != 0) Flush();
    }

    // SGR colors and bold are the only terminal actions allowed in logs.
    // Never expose OSC hyperlinks, clipboard operations or screen controls.
    private void Escape(char ch)
    {
        switch (mode)
        {
            case Mode.Text: mode = Mode.Escape; break;
            case Mode.Escape:
                control.Clear();
                mode = ch switch
                {
                    '[' => Mode.Csi, ']' or 'P' or '^' or '_' => Mode.Discard, _ => Mode.Text
                };
                break;
            case Mode.Csi:
                if (ch is >= '@' and <= '~')
                {
                    mode = Mode.Text;
                    if (ch == 'm' && control.Length < 80) Style(control.ToString().AsSpan());
                }
                else if (control.Length < 80) control.Append(ch);
                break;
            case Mode.Discard:
                if (ch == '\a') mode = Mode.Text;
                if (ch == '\e') mode = Mode.Terminator;
                break;
            default: mode = ch == '\\' ? Mode.Text : Mode.Discard; break;
        }
    }

    private void Style(ReadOnlySpan<char> codes)
    {
        EndSpan();
        var parts = codes.Split(';');
        while (parts.MoveNext())
        {
            var code = codes[parts.Current];
            int n = 0;
            if (!code.IsEmpty && !int.TryParse(code, out n)) continue;
            switch (n)
            {
                case 0: color = 0; bold = false; break;
                case 1: bold = true; break;
                case 22: bold = false; break;
                case 39: color = 0; break;
                case >= 30 and <= 37: color = n - 29; break;
                case >= 90 and <= 97: color = n - 89; break;
                case 38 or 48 or 58:
                    // Skip an unsupported indexed/RGB color, then resume at the next SGR.
                    if (!parts.MoveNext()) return;
                    int components = codes[parts.Current] switch { "5" => 1, "2" => 3, _ => 0 };
                    if (components == 0) return;
                    for (int i = 0; i < components; i++)
                        if (!parts.MoveNext()) return;
                    if (n == 38) color = 0;
                    break;
            }
        }
    }

    private void EndSpan()
    {
        if (pending.Length > start && (bold || color != 0) && spans.Count < 128)
            spans.Add(new(label.Length + start, pending.Length - start, color, bold));
        start = pending.Length;
    }

    private void Flush()
    {
        EndSpan();
        history.Append(label + pending, spans.ToArray());
        start = 0;
        pending.Clear();
        spans.Clear();
    }
}

internal static class ContainerTransfer
{
    internal static async Task AwaitOpen(WorkspaceStream stream, CancellationToken token)
    {
        if ((await stream.Next(token)).Event != "open")
            throw new InvalidDataException("The server did not open the requested stream.");
    }

    internal static async Task Send(WorkspaceStream stream, Stream local, Action<long> progress, CancellationToken token)
    {
        await AwaitOpen(stream, token);
        byte[] buffer = new byte[ClusterProtocol.ChunkSize];
        long total = 0;
        int count;
        while ((count = await local.ReadAsync(buffer, token)) != 0)
        {
            await stream.Write(count == buffer.Length ? buffer : buffer[..count], token);
            progress(total += count);
        }
        token.ThrowIfCancellationRequested();
        await stream.Finish(token);
        if (!(await stream.Next(token)).Complete)
            throw new InvalidDataException("The remote write was not acknowledged.");
    }

    internal static async Task Receive(WorkspaceStream stream, string destination, bool overwrite, Action<long> progress,
        CancellationToken token)
    {
        await AwaitOpen(stream, token);
        // Create next to the chosen file to make the final rename atomic.
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".boostssh-{Guid.NewGuid():N}.part");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        bool created = false;
        try
        {
            await using (var file = new FileStream(temporary, options))
            {
                created = true;
                while (true)
                {
                    var frame = await stream.Next(token);
                    if (frame.Complete) break; // The engine has checked the source digest.
                    if (frame.Event != "data" || frame.Data == null) throw new InvalidDataException("Unexpected download event.");
                    await file.WriteAsync(frame.Data, token);
                    progress(file.Position);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }
}
