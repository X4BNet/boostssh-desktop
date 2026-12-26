using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BoostSSH.Protection;
using BoostSSH.Sync;
using Microsoft.Data.Sqlite;

namespace BoostSSH.Transcripts;

internal sealed record Settings(bool Enabled = false, int RetentionDays = 30, bool Encrypted = false,
    string? Epoch = null, string? Wrapped = null);
internal sealed record Recording(Guid Id, string Destination, long Started, string State, bool Encrypted, bool Unreadable = false)
{
    public override string ToString() =>
        $"{Destination}\n{DateTimeOffset.FromUnixTimeMilliseconds(Started).LocalDateTime:g} · {State.ToLowerInvariant()}";
}

/// <summary>One connection per writer or reader. SQLite serializes commits from separate session workers.
/// Every local packet is protected for this user even if the portable packet has no passphrase.</summary>
internal sealed class TranscriptStore : IDisposable
{
    private readonly SqliteConnection database;
    private readonly ProfileProtection protection;
    private readonly string root;
    private SqliteTransaction? transaction;
    private IDisposable? writerLease;
    internal const long StorageLimit = 128L * 1024 * 1024;

    internal TranscriptStore(string rootFolder)
    {
        Directory.CreateDirectory(rootFolder);
        root = rootFolder;
        string path = Path.Combine(rootFolder, "transcripts.db");
        database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 5
        }.ToString());
        protection = ProfileProtection.Open(rootFolder, path);
        try
        {
            database.Open();
            Execute("""
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS secrets (id TEXT PRIMARY KEY, value BLOB NOT NULL);
                CREATE TABLE IF NOT EXISTS recorders (session TEXT PRIMARY KEY, stopped INTEGER);
                CREATE TABLE IF NOT EXISTS parts (
                   session TEXT NOT NULL, number INTEGER NOT NULL, id TEXT UNIQUE NOT NULL, packet BLOB NOT NULL,
                   digest TEXT NOT NULL, epoch TEXT NOT NULL, modified INTEGER NOT NULL, state TEXT NOT NULL,
                   PRIMARY KEY(session, number));
                """);
        }
        catch { Dispose(); throw; }
    }

    private SqliteCommand Command(string sql, params object[] values)
    {
        var command = database.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$p" + i, values[i]);
        return command;
    }

    private void Execute(string sql, params object[] values)
    {
        using var query = Command(sql, values);
        query.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params object[] values)
    {
        using var query = Command(sql, values);
        return query.ExecuteScalar();
    }

    private void Atomic(Action work)
    {
        using var scope = database.BeginTransaction();
        transaction = scope;
        try { work(); scope.Commit(); }
        finally { transaction = null; }
    }

    private byte[] Protect(string name, byte[] bytes, bool read)
    {
        string context = "BoostSSH.Transcripts/" + name;
        return read ? protection.Unprotect(bytes, context) : protection.Protect(bytes, context);
    }

    internal byte[]? Key(string? id)
    {
        if (id == null) return null;
        var value = Scalar("SELECT value FROM secrets WHERE id=$p0", id);
        return value == null ? null : Protect(id, (byte[])value, true);
    }

    private void Remember(string id, byte[] bytes) =>
        Execute("INSERT OR REPLACE INTO secrets(id,value) VALUES($p0,$p1)", id, Protect(id, bytes, false));

    internal Settings Preferences()
    {
        byte[]? bytes = Key("preferences");
        if (bytes is null) return new();
        return JsonSerializer.Deserialize(bytes, TranscriptCodec.RecordingJson.Settings) ?? throw TranscriptCodec.Invalid();
    }

    internal void Configure(bool enabled, int days, bool encrypted, string password)
    {
        if (days is < 1 or > 3650) throw new ArgumentOutOfRangeException(nameof(days));
        string? epoch = null, wrapped = null;
        byte[]? root = null;
        try
        {
            if (encrypted && password.Length > 0)
            {
                epoch = Guid.NewGuid().ToString();
                root = RandomNumberGenerator.GetBytes(32);
                wrapped = Encoding.UTF8.GetString(LocalBackup.WrapKey(root, password, epoch));
            }
            Atomic(() =>
            {
                var previous = Preferences();
                var next = previous with { Enabled = enabled, RetentionDays = days, Encrypted = encrypted };
                if (root != null)
                {
                    next = next with { Epoch = epoch, Wrapped = wrapped };
                    Remember(epoch!, root);
                }
                if (encrypted && next.Epoch == null) throw new ArgumentException("Enter a transcript passphrase.");
                if (previous.Enabled && !enabled)
                    Execute("UPDATE recorders SET stopped=$p0 WHERE stopped IS NULL", Stopwatch.GetTimestamp());
                Remember("preferences", JsonSerializer.SerializeToUtf8Bytes(next, TranscriptCodec.RecordingJson.Settings));
                Prune(days);
            });
        }
        finally { if (root != null) CryptographicOperations.ZeroMemory(root); }
    }

    internal void Prune(int days)
    {
        // A killed worker loses its kernel handle. An old RECORDING row must not stay
        // undeletable forever, or be treated as a complete transcript on recovery.
        List<Guid> orphaned = [];
        using (var query = Command("""
            SELECT session FROM parts WHERE state='RECORDING' AND
              (session,number) IN (SELECT session,MAX(number) FROM parts GROUP BY session)
            UNION SELECT session FROM recorders
            """))
        using (var rows = query.ExecuteReader())
        {
            while (rows.Read())
            {
                Guid session = rows.GetGuid(0);
                if (!HasWriter(session)) orphaned.Add(session);
            }
        }
        foreach (var session in orphaned)
        {
            Execute("DELETE FROM recorders WHERE session=$p0", session.ToString());
            Execute("""
                UPDATE parts SET state='INTERRUPTED' WHERE session=$p0 AND state='RECORDING'
                 AND number=(SELECT MAX(number) FROM parts WHERE session=$p0)
                """, session.ToString());
        }
        long cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
        Execute("""
            DELETE FROM parts WHERE session IN
             (SELECT session FROM parts GROUP BY session HAVING MAX(modified)<$p0 AND
                SUM(CASE WHEN state!='RECORDING' THEN 1 ELSE 0 END)>0);
            """, cutoff);
    }

    // The writer takes the lease before publishing its first packet. A stale
    // lease after a crash can be reacquired and removed on both Windows and Linux.
    private string LeasePath(Guid session) => Path.Combine(root, $"transcript-{session:N}.lock");

    // Register before accepting any bytes, even if the background recorder
    // cannot start immediately. Keep one cutoff per active writer, not a log.
    internal Settings? RegisterWriter(Guid session)
    {
        Settings? settings = null;
        Atomic(() =>
        {
            if (Preferences() is not { Enabled: true } current) return;
            writerLease = File.OpenHandle(LeasePath(session), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
            Execute("INSERT INTO recorders(session) VALUES($p0)", session.ToString());
            settings = current;
        });
        return settings;
    }

    internal long? FirstStop(Guid session) =>
        Scalar("SELECT stopped FROM recorders WHERE session=$p0", session.ToString()) as long?;

    private bool HasWriter(Guid session)
    {
        try
        {
            using var stale = File.OpenHandle(LeasePath(session), FileMode.Open,
                FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
        }
        catch (FileNotFoundException) { }
        catch (IOException) { return true; }
        return false;
    }

    internal void Commit(Segment packet, byte[] bytes, string state, byte[]? importedKey = null)
    {
        var id = packet.Id;
        string session = id.Session.ToString();
        Atomic(() =>
        {
            if (id.Sequence == 0)
            {
                if ((long)Scalar("SELECT COUNT(*) FROM parts WHERE number=0")! >= 2000) throw Full();
            }
            else
            {
                var digest = Scalar("""
                    SELECT digest FROM parts WHERE session=$p0 AND number=$p1 AND epoch=$p2
                    """, session, id.Sequence - 1, packet.Epoch ?? "");
                if ((string?)digest != packet.Previous) throw TranscriptCodec.Invalid();
            }
            byte[] content = Protect(id.Part.ToString(), bytes, false);
            if ((long)Scalar("SELECT COALESCE(SUM(length(packet)),0) FROM parts")! + content.Length > StorageLimit)
                throw Full();
            if (importedKey != null) Remember(packet.Epoch!, importedKey);
            Execute("""
                INSERT INTO parts(session,number,id,packet,digest,epoch,modified,state)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)
                """, session, id.Sequence, id.Part.ToString(), content, TranscriptCodec.Digest(bytes),
                packet.Epoch ?? "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), state);
            if (writerLease != null && state != "RECORDING")
                Execute("DELETE FROM recorders WHERE session=$p0", session);
        });
    }

    private static IOException Full() => new("Transcript storage is full.");

    internal bool Has(PartId id)
    {
        using var query = Command("SELECT id,packet,digest FROM parts WHERE session=$p0 AND number=$p1",
            id.Session.ToString(), id.Sequence);
        using var row = query.ExecuteReader();
        if (!row.Read()) return false;
        if (row.GetString(0) != id.Part.ToString()) throw TranscriptCodec.Invalid();
        byte[] content;
        try { content = Protect(id.Part.ToString(), (byte[])row[1], true); }
        catch (CryptographicException) { return false; }
        try { return row.GetString(2) == TranscriptCodec.Digest(content); }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    internal void Import(PartId id, byte[] bytes, string password, HashSet<string>? rejected = null)
    {
        Segment packet = TranscriptCodec.Parse(bytes);
        if (packet.Id != id) throw TranscriptCodec.Invalid();
        string? existing = Scalar("SELECT digest FROM parts WHERE session=$p0 AND number=$p1",
            id.Session.ToString(), id.Sequence) as string;
        if (existing != null)
        {
            // An identical archived file can repair local damage, but never replace history.
            if (existing != TranscriptCodec.Digest(bytes)) throw TranscriptCodec.Invalid();
            Execute("UPDATE parts SET packet=$p0 WHERE id=$p1 AND digest=$p2",
                Protect(id.Part.ToString(), bytes, false), id.Part.ToString(), existing);
            return;
        }
        if (Scalar("SELECT 1 FROM parts WHERE id=$p0", id.Part.ToString()) != null) throw TranscriptCodec.Invalid();
        byte[]? key = Key(packet.Epoch);
        bool remember = packet.Epoch != null && key == null;
        try
        {
            if (remember)
            {
                if (rejected?.Contains(packet.Epoch!) == true) throw TranscriptCodec.Invalid();
                try { key = LocalBackup.UnwrapKey(Encoding.UTF8.GetBytes(packet.Wrapped!), password, packet.Epoch!); }
                catch (CryptographicException) { rejected?.Add(packet.Epoch!); throw; }
            }
            var payload = TranscriptCodec.Decode(packet, key);
            Commit(packet, bytes, payload.State == "RECORDING" ? "INTERRUPTED" : payload.State, remember ? key : null);
        }
        finally { if (key != null) CryptographicOperations.ZeroMemory(key); }
    }

    internal IEnumerable<(Segment Header, byte[] Bytes)> Export(Guid session)
    {
        using var query = Command("SELECT id,packet,digest FROM parts WHERE session=$p0 ORDER BY number", session.ToString());
        using var reader = query.ExecuteReader();
        int index = 0;
        string previous = "";
        while (reader.Read())
        {
            string part = reader.GetString(0);
            byte[] bytes = Protect(part, (byte[])reader[1], true);
            var header = TranscriptCodec.Parse(bytes);
            if (header.Session != session || header.Part.ToString() != part || header.Sequence != index++ ||
                header.Previous != previous || reader.GetString(2) != TranscriptCodec.Digest(bytes)) throw TranscriptCodec.Invalid();
            previous = reader.GetString(2);
            yield return (header, bytes);
        }
    }

    private TranscriptPayload Decode(Segment packet)
    {
        byte[]? key = Key(packet.Epoch);
        try { return TranscriptCodec.Decode(packet, key); }
        finally { if (key != null) CryptographicOperations.ZeroMemory(key); }
    }

    internal IEnumerable<TranscriptEvent> Read(Guid session, string query = "")
    {
        foreach (var (header, bytes) in Export(session))
        {
            TranscriptPayload payload;
            try { payload = Decode(header); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            foreach (var line in payload.Lines)
                if (line.Text.Contains(query, StringComparison.OrdinalIgnoreCase)) yield return line;
        }
    }

    internal static bool IsUnreadable(Exception error) =>
        error is CryptographicException or InvalidDataException or JsonException;

    internal List<Recording> List(string query = "")
    {
        var result = new List<Recording>();
        using var command = Command("""
            SELECT session,id,packet,state,modified,epoch FROM parts
            WHERE (session,number) IN (SELECT session,MAX(number) FROM parts GROUP BY session)
            ORDER BY modified DESC
            """);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            Guid id = rows.GetGuid(0);
            try
            {
                byte[] bytes = Protect(rows.GetString(1), (byte[])rows[2], true);
                TranscriptPayload payload;
                try { payload = Decode(TranscriptCodec.Parse(bytes)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                if (payload.Destination.Contains(query, StringComparison.OrdinalIgnoreCase) || Read(id, query).Any())
                    result.Add(new(id, payload.Destination, payload.Started, rows.GetString(3), rows.GetString(5) != ""));
            }
            catch (Exception error) when (IsUnreadable(error))
            {
                // Keep the entry available for repair or removal without losing the rest of the list.
                if (query.Length == 0)
                    result.Add(new(id, "Unreadable transcript", rows.GetInt64(4), rows.GetString(3), rows.GetString(5) != "", true));
            }
        }
        return result;
    }

    internal void Delete(Guid session) => Execute("""
        DELETE FROM parts WHERE session=$p0 AND
          (SELECT state FROM parts WHERE session=$p0 ORDER BY number DESC LIMIT 1) != 'RECORDING'
        """, session.ToString());

    public void Dispose() { writerLease?.Dispose(); protection.Dispose(); database.Dispose(); }
}
