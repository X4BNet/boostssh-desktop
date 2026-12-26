using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace BoostSSH.Transcripts;

/// <summary>One recorder per session worker. Only remote output goes here, never input or login prompts.</summary>
public sealed class TranscriptWriter : IDisposable
{
    private readonly BlockingCollection<(long Time, long AcceptedAt, byte[] Bytes)> queue = new(256);
    private readonly Task draining;
    private readonly Lock gate = new();
    private int queuedBytes;
    private bool closed;
    private volatile bool failed;
    private volatile bool complete = true;
    public bool Failed => failed;
    internal const int QueueLimit = 1024 * 1024;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static TranscriptWriter? Open(string rootFolder, string host, string username)
    {
        if (!File.Exists(Path.Combine(rootFolder, "transcripts.db"))) return null;
        var store = new TranscriptStore(rootFolder);
        try
        {
            var settings = store.Preferences();
            if (!settings.Enabled) { store.Dispose(); return null; }
            string destination = string.IsNullOrEmpty(username) ? host : $"{username}@{host}";
            int length = Math.Min(destination.Length, 2048);
            if (length > 0 && char.IsHighSurrogate(destination[length - 1])) length--;
            return new TranscriptWriter(store, settings, destination[..length]);
        }
        catch { store.Dispose(); throw; }
    }

    private TranscriptWriter(TranscriptStore store, Settings settings, string destination)
    {
        draining = Task.Run(() =>
        {
            try { Record(store, settings, destination); }
            catch { failed = true; }
            finally
            {
                lock (gate) queue.CompleteAdding();
                while (queue.TryTake(out var pending)) CryptographicOperations.ZeroMemory(pending.Bytes);
                store.Dispose();
            }
        });
    }

    public void Append(ReadOnlySpan<byte> output)
    {
        lock (gate)
        {
            if (closed || queue.IsAddingCompleted || output.IsEmpty) return;
            if (output.Length <= QueueLimit - Volatile.Read(ref queuedBytes))
            {
                var copy = output.ToArray();
                Interlocked.Add(ref queuedBytes, copy.Length);
                if (queue.TryAdd((Now, Stopwatch.GetTimestamp(), copy))) return;
                Interlocked.Add(ref queuedBytes, -copy.Length);
                CryptographicOperations.ZeroMemory(copy);
            }
            failed = true;
            queue.CompleteAdding();
        }
    }

    private void Record(TranscriptStore store, Settings settings, string destination)
    {
        store.Prune(settings.RetentionDays);
        var epoch = settings.Encrypted ? settings.Epoch : null;
        byte[]? key = store.Key(epoch);
        if (settings.Encrypted && key == null) throw TranscriptCodec.Invalid();
        long started = Now;
        var session = Guid.NewGuid();
        using var lease = store.Lease(session);
        int sequence = 0, size = 0;
        string previous = "";
        List<TranscriptEvent> lines = [];

        void Save(string state = "RECORDING", long ended = 0)
        {
            if (lines.Count == 0) return;
            if (sequence > 100000) throw TranscriptCodec.Invalid();
            var packet = new Segment(1, session, Guid.NewGuid(), sequence, previous, [], epoch,
                settings.Encrypted ? settings.Wrapped : null);
            byte[] bytes = TranscriptCodec.Encode(packet, new(destination, state, started, ended, [.. lines]), key);
            try
            {
                store.Commit(packet, bytes, state);
                previous = TranscriptCodec.Digest(bytes);
                ++sequence;
                lines.Clear();
                size = 0;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        void Add(TranscriptEvent item)
        {
            lines.Add(item);
            size += item.Text.Length * 3 + 80;
            if (size >= 64 * 1024 || lines.Count >= 1024) Save();
        }

        // A quick off/on cycle must stop old workers even if neither timer tick
        // sees Enabled=false. Drain only bytes queued before the user stopped.
        long cutoff = long.MaxValue;
        void CheckStopped()
        {
            if (cutoff != long.MaxValue) return;
            var current = store.Preferences();
            if (current.Enabled && current.StopVersion == settings.StopVersion) return;
            // Monotonic timestamps compare across workers on this boot only.
            // If multiple stops were missed the first cutoff is no longer known.
            cutoff = current.StopVersion == settings.StopVersion + 1 ? current.StoppedAt : 0;
            complete = false;
        }

        try
        {
            var text = new TranscriptText(Add);
            Add(new(started, "SESSION_START", ""));
            Save();
            var timer = Stopwatch.StartNew();
            int remaining = 0;
            while (!queue.IsCompleted)
            {
                if (queue.TryTake(out var item, 250))
                {
                    try
                    {
                        if (remaining == 0)
                        {
                            remaining = queue.Count + 1;
                            CheckStopped();
                        }
                        --remaining;
                        if (item.AcceptedAt >= cutoff) break;
                        text.Accept(item.Bytes, item.Time);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(item.Bytes);
                        Interlocked.Add(ref queuedBytes, -item.Bytes.Length);
                    }
                }
                if (timer.Elapsed >= TimeSpan.FromSeconds(2))
                {
                    CheckStopped();
                    if (cutoff != long.MaxValue && queue.Count == 0) break;
                    text.Flush();
                    Save();
                    timer.Restart();
                }
            }
            CheckStopped();
            long ended = Now;
            text.Accept([], ended, finish: true);
            string state = failed ? "FAILED" : complete ? "COMPLETE" : "STOPPED";
            lines.Add(new(ended, "SESSION_END", state));
            Save(state, ended);
        }
        finally { if (key != null) CryptographicOperations.ZeroMemory(key); }
    }

    public void Finish(bool normalExit)
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            if (!normalExit) complete = false;
            queue.CompleteAdding();
        }
        draining.GetAwaiter().GetResult();
        queue.Dispose();
    }

    public void Dispose() => Finish(true);
}
