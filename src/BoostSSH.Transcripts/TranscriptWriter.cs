using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace BoostSSH.Transcripts;

/// <summary>One recorder per session worker. Only remote output goes here, never input or login prompts.</summary>
public sealed class TranscriptWriter : IDisposable
{
    private readonly BlockingCollection<(long Time, byte[] Bytes)> queue = new(256);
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
            return new TranscriptWriter(store, settings, destination[..Math.Min(destination.Length, 2048)]);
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
                if (queue.TryAdd((Now, copy))) return;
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
        using var lease = new Semaphore(1, 1, TranscriptStore.LeaseName(session));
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

        try
        {
            var text = new TranscriptText(Add);
            Add(new(started, "SESSION_START", ""));
            Save();
            var timer = Stopwatch.StartNew();
            while (!queue.IsCompleted)
            {
                if (queue.TryTake(out var item, 250))
                {
                    try { text.Accept(item.Bytes, item.Time); }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(item.Bytes);
                        Interlocked.Add(ref queuedBytes, -item.Bytes.Length);
                    }
                }
                if (timer.Elapsed >= TimeSpan.FromSeconds(2))
                {
                    if (!store.Preferences().Enabled) { complete = false; break; }
                    text.Flush();
                    Save();
                    timer.Restart();
                }
            }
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
            complete &= normalExit;
            queue.CompleteAdding();
        }
        draining.GetAwaiter().GetResult();
        queue.Dispose();
    }

    public void Dispose() => Finish(true);
}
