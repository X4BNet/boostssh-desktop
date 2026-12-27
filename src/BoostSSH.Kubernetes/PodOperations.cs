using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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
internal sealed class LogHistory(int maxChars = 2 * 1024 * 1024, int maxLines = 10_000)
{
    private readonly Queue<string> lines = new();
    private int length;
    internal int Dropped { get; private set; }
    internal int Revision { get; private set; }
    internal void Append(string line)
    {
        if (line.Length > maxChars) line = line[^maxChars..];
        while (lines.Count >= maxLines || length + line.Length > maxChars)
        {
            length -= lines.Dequeue().Length;
            Dropped++;
        }
        lines.Enqueue(line);
        length += line.Length;
        Revision++;
    }

    internal string Text(string search) => string.Join(Environment.NewLine,
        lines.Where(line => line.Contains(search, StringComparison.OrdinalIgnoreCase)));
}

internal sealed partial class LogSource(LogHistory history, string label)
{
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder pending = new();
    [GeneratedRegex(@"\x1b\[[0-9;?]*[ -/]*[@-~]", RegexOptions.NonBacktracking)]
    private static partial Regex Escapes();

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
                if (ch == '\n') Flush();
                else
                {
                    if (ch != '\r') pending.Append(ch);
                    if (pending.Length >= 32768 && !char.IsHighSurrogate(ch)) Flush();
                }
            }
        } while (!complete);
        if (eof && pending.Length != 0) Flush();
    }

    private void Flush()
    {
        history.Append(label + Escapes().Replace(pending.ToString(), ""));
        pending.Clear();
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
                    if (frame.Data == null) throw new InvalidDataException("Unexpected download event.");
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
