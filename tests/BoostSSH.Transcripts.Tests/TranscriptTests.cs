using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BoostSSH.Transcripts.Tests;

internal sealed class Folder : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("BoostSSH-Transcripts-").FullName;
    internal TranscriptStore Open() => new(Root);

    internal void Sql(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(Root, "transcripts.db"), Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose() => Directory.Delete(Root, true);
}

public sealed class TranscriptTests
{
    [Fact]
    public void ProjectionKeepsSupplementaryCharactersTogetherAtTheLineLimit()
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add);
        string prefix = new('x', 8191);
        text.Accept(Encoding.UTF8.GetBytes(prefix), 1);
        foreach (byte b in "🙂!"u8) text.Accept([b], 2);
        text.Accept([], 3, true);
        Assert.Equal([new TranscriptEvent(1, "OUTPUT", prefix), new TranscriptEvent(2, "OUTPUT", "🙂!")], events);
    }

    [Theory]
    [InlineData("🙂\rX\e[K", "X")]
    [InlineData("🙂\bX", "X")]
    [InlineData("🙂\rX", "X")]
    [InlineData("A🙂B\r🙂", "🙂B")]
    [InlineData("🙂\b\e[K\n", "")]
    public void ProjectionOverwritesWholeUnicodeCharacters(string input, string expected)
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add);
        text.Accept(Encoding.UTF8.GetBytes(input), 1, true);
        Assert.Equal(expected, Assert.Single(events).Text);
    }

    [Theory]
    [InlineData("abcdef\rXY\e[1K", "   def")]
    [InlineData("ab🙂cd\rXY\e[1K", "    cd")]
    [InlineData("old\e[2Knew", "   new")]
    [InlineData("old\e[2K\bX", "  X")]
    [InlineData("old\e[2K\rnew", "new")]
    [InlineData("1234567890\r\t!", "12345678!0")]
    [InlineData("abc\t\bX", "abc    X")]
    [InlineData("1234567🙂Z\r\t!", "1234567🙂!")]
    public void EraseAndTabPreserveCursorPositionAndUntouchedText(string input, string expected)
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add);
        foreach (byte b in Encoding.UTF8.GetBytes(input)) text.Accept([b], 1);
        text.Accept([], 2, true);
        Assert.Equal(expected, Assert.Single(events).Text);
    }

    [Theory]
    [InlineData("🙂Z\r\e[X", "  Z")]
    [InlineData("🙂Z\r\e[P", "Z")]
    [InlineData("🙂Z\e[2D!", "!Z")]
    [InlineData("abc\e[99D\e[99P!", "!")]
    [InlineData("abc\r\e[99X!", "!")]
    [InlineData("abc\r\e[2C\e[PZ", "abZ")]
    [InlineData("abc\r\e[2C\e[@Z", "abZc")]
    public void InlineEditsKeepScalarsIntactAndPreserveTheCursor(string input, string expected)
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add);
        text.Accept(Encoding.UTF8.GetBytes(input), 1, true);
        Assert.Equal(expected, Assert.Single(events).Text);
    }

    [Fact]
    public void InlineEditsStayWithinTheLineLimit()
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add);
        text.Accept(Encoding.UTF8.GetBytes(new string('a', 8190) + "🙂\r\e[@!\n"), 1);
        text.Accept("\e[999999CX\n\e[999999GY\n"u8, 2, true);
        Assert.Equal(["!" + new string('a', 8190), new string(' ', 8191) + "X", new string(' ', 8191) + "Y"],
            events.Select(e => e.Text));
    }

    [Fact]
    public void ProjectorHandlesSplitUtf8ReturnBackspaceTabsAndControlStrings()
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add);
        var stream = "old\rOK\e[K\n\nab\bc\tù😀\e[32m!\e[0m\e]0;label\a\ePpayload\e\\\e(B\e^a\a\e\\\e_apc\a\e\\\x01\n"u8;
        foreach (var b in stream) text.Accept([b], 1);
        text.Accept("erase\e[2Knew\e[1K\e[0K\n"u8, 2); // EL 1 clears the entire written prefix.
        text.Accept("more"u8, 3);
        text.Flush();
        text.Accept([0xf0], 4);
        text.Accept([], 5, true);
        Assert.Equal(["OK", "", "ac      ù😀!", "", "more", "�"], events.Select(e => e.Text));
        Assert.Equal([1,1,1,2,3,5], events.Select(e => e.Time));
    }

    [Fact]
    public void AlternateScreenIsOmittedAcrossAliasesResetsAndFlushes()
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add);
        text.Accept("one\e[?1049;47;25hhidden\e[?1049lmore\e[2K"u8, 1);
        text.Flush();
        text.Accept("\e[?47l\e[?1047hskip\ectwo\n\e[?999h\e[?999l\e[?47hskip"u8, 2);
        text.Accept([], 3, true);
        Assert.Equal(["OUTPUT", "TUI_START", "TUI_END", "TUI_START", "TUI_END", "OUTPUT", "TUI_START", "TUI_END"],
            events.Select(e => e.Kind));
        Assert.Equal("onetwo", string.Concat(events.Select(e => e.Text)));
    }

    [Fact]
    public void ProjectionBoundsBothLineAndCsiAndPreservesEventTimes()
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add);
        text.Accept(Encoding.UTF8.GetBytes("\e[" + new string('1', 1100) + "m" + new string('x',8192)), 20);
        text.Accept("ok\n\e"u8, 21);
        text.Flush();
        text.Accept("c"u8, 22, true);
        Assert.Equal(8192, events[0].Text.Length);
        Assert.Equal(new TranscriptEvent(21, "OUTPUT", "ok"), events[1]);
    }

    [Fact]
    public void AndroidEncryptedTranscriptImportsAndReopensWithTheOriginalUnicodeEvents()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Interop", "transcripts", "Android.json"));
        var id = new PartId(Guid.Parse("cafebabe-0000-4000-8000-000000000009"),
            Guid.Parse("cafebabe-0000-4000-8000-000000000010"), 0);
        using var folder = new Folder();
        using (var store = folder.Open())
        {
            // A fresh store must unwrap Android's epoch key using the supplied passphrase.
            Assert.ThrowsAny<CryptographicException>(() => store.Import(id, bytes, "incorrect"));
            Assert.Empty(store.List());
            store.Import(id, bytes, "fixture-π");
        }

        using var reopened = folder.Open();
        Assert.Equal(new Recording(id.Session, "ssh://alice@app.test:2222", 1700000000000, "COMPLETE", true),
            Assert.Single(reopened.List()));
        Assert.Equal([new TranscriptEvent(1700000001000, "OUTPUT", "Hello π"),
            new TranscriptEvent(1700000002000, "OUTPUT", "你好 🌍")], reopened.Read(id.Session));
        var (packet, exported) = Assert.Single(reopened.Export(id.Session));
        Assert.Equal(id, packet.Id);
        Assert.Equal(bytes, exported);
        // Recording omits the end time, so check it on the decoded portable payload.
        var key = Assert.IsType<byte[]>(reopened.Key(packet.Epoch));
        try { Assert.Equal(1700000003000, TranscriptCodec.Decode(packet, key).Ended); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    [Fact]
    public void AndroidPortablePacketBindsOriginalWrappedHeaderAndAllIdentifiers()
    {
        var header = new Segment(1, Guid.NewGuid(), Guid.NewGuid(), 4, new string('a', 64), [],
            Guid.NewGuid().ToString(), "{\"x\":1, \"z\":\"\\u003d\"}");
        var payload = new TranscriptPayload("server", "COMPLETE", 1234, 2000, [new(1234, "OUTPUT", "portable audit output")]);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var bytes = TranscriptCodec.Encode(header, payload, key);
        var packet = TranscriptCodec.Parse(bytes);
        Assert.Equal(header.Wrapped, packet.Wrapped);
        Assert.Equal("portable audit output", TranscriptCodec.Decode(packet, key).Lines[0].Text);
        Assert.Throws<CryptographicException>(() => TranscriptCodec.Decode(packet, null));
        foreach (var bad in new[] { packet with { Part = Guid.NewGuid() }, packet with { Wrapped = "{}" },
            packet with { Sequence = 2 }, packet with { Previous = new string('0', 64) } })
            Assert.ThrowsAny<CryptographicException>(() => TranscriptCodec.Decode(bad, key));
    }

    [Fact]
    public void SegmentMetadataAndContentMustMeetAndroidBounds()
    {
        var p = new Segment(1, Guid.NewGuid(), Guid.NewGuid(), 0, "", []);
        var encrypted = p with { Epoch = Guid.NewGuid().ToString(), Wrapped = "{}", Nonce = new byte[12], Data = new byte[16] };
        Assert.Throws<InvalidDataException>(() => TranscriptCodec.Parse(new byte[TranscriptCodec.MaxFile + 1]));
        Assert.Throws<InvalidDataException>(() => TranscriptCodec.Parse("null"u8));
        Segment[] badHeaders = [p with { Version = 2 }, p with { Sequence = -1 }, p with { Sequence = 100001 },
            p with { Previous = "x" }, p with { Sequence = 1 }, p with { Sequence = 1, Previous = new string('A',64) },
            p with { Nonce = [] }, p with { Wrapped = "" }, encrypted with { Epoch = "none" },
            encrypted with { Wrapped = null }, encrypted with { Nonce = [] }, encrypted with { Data = [] }];
        foreach (var item in badHeaders)
            Assert.Throws<InvalidDataException>(() => TranscriptCodec.Parse(JsonSerializer.SerializeToUtf8Bytes(item, TranscriptCodec.Json)));
        var body = new TranscriptPayload("host", "COMPLETE", 123, 0, []);
        TranscriptPayload[] invalid = [body with { Destination = new string('x',2049) }, body with { Started = 0 },
            body with { Started = long.MaxValue }, body with { State = new string('f', 33) },
            body with { Lines = new TranscriptEvent[4097] }, body with { Lines = [null!] },
            body with { Lines = [new(0,"","")] }, body with { Lines = [new(1,new string('x',33),"")] },
            body with { Lines = [new(1,"",new string('x',8193))] }];
        foreach (var item in invalid)
            Assert.Throws<InvalidDataException>(() => TranscriptCodec.Decode(p with {
                Data = JsonSerializer.SerializeToUtf8Bytes(item, TranscriptCodec.Json) }, null));
        Assert.Throws<InvalidDataException>(() => TranscriptCodec.Decode(p with { Data = "null"u8.ToArray() }, null));
        Assert.Throws<InvalidDataException>(() => TranscriptCodec.Encode(p, body with { Destination = new string('x',600000) }, null));
    }

    [Theory]
    [InlineData(2046, true)]
    [InlineData(2047, false)]
    public void BoundedTranscriptDestinationKeepsOnlyCompleteCharacters(int prefixLength, bool emojiFits)
    {
        using var folder = new Folder();
        using var store = folder.Open();
        store.Configure(true, 30, false, "");
        string prefix = new('x', prefixLength);
        using (TranscriptWriter.Open(folder.Root, "host", prefix + "🙂")) { }
        Assert.Equal(emojiFits ? prefix + "🙂" : prefix, Assert.Single(store.List()).Destination);
    }

    [Fact]
    public void RecordingIsOptInOwnedBoundedAndSearchable()
    {
        using var folder = new Folder();
        Assert.Null(TranscriptWriter.Open(folder.Root, "endpoint", ""));
        using var store = folder.Open();
        Assert.Null(TranscriptWriter.Open(folder.Root, "endpoint", "user"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Configure(true, 0, false, ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Configure(true, 3651, false, ""));
        Assert.Throws<ArgumentException>(() => store.Configure(true, 30, true, ""));
        store.Configure(true, 30, false, "");
        using var writer = TranscriptWriter.Open(folder.Root, "endpoint", "user")!;
        writer.Append([]);
        var bytes = Encoding.UTF8.GetBytes("one\n" + new string('\n',2048) + "tail");
        writer.Append(bytes);
        Array.Clear(bytes);
        writer.Dispose();
        writer.Append("not recorded"u8);
        Assert.False(writer.Failed);
        var record = Assert.Single(store.List("ENDPOINT"));
        Assert.Equal("user@endpoint", record.Destination);
        Assert.Equal("COMPLETE", record.State);
        Assert.False(record.Encrypted);
        Assert.Empty(store.List("absent"));
        Assert.Single(store.List("OnE"));
        Assert.Equal("tail", Assert.Single(store.Read(record.Id, "tail")).Text);
        Assert.Equal(2052, store.Read(record.Id).Count());
        Assert.True(store.Export(record.Id).Count() >= 4);
        store.Delete(record.Id);
        Assert.Empty(store.List());
    }

    [Fact]
    public void LegacyTerminalEncodingIsRecordedAsSearchableUnicode()
    {
        using var folder = new Folder();
        using var store = folder.Open();
        store.Configure(true, 30, false, "");
        using (var writer = TranscriptWriter.Open(folder.Root, "legacy", "", utf8: false)!)
        {
            writer.Append([0x63, 0x61, 0x66, 0xe9, 0x1b, 0x5b, 0x33, 0x31, 0x6d, 0xa3, 0x0a]);
        }
        var record = Assert.Single(store.List("café"));
        Assert.Equal("café£", Assert.Single(store.Read(record.Id, "café")).Text);
    }

    [Fact]
    public void FailureAndStoppedSessionsAreDistinguishedAndExpired()
    {
        using var folder = new Folder();
        using var db = folder.Open();
        db.Configure(true, 1, false, "");
        using var overflow = TranscriptWriter.Open(folder.Root, "endpoint", "")!;
        overflow.Append(new byte[TranscriptWriter.QueueLimit + 1]);
        overflow.Append("not accepted"u8);
        overflow.Dispose();
        Assert.True(overflow.Failed);
        using var stopped = TranscriptWriter.Open(folder.Root, "second", "")!;
        stopped.Finish(false);
        Assert.Equal(["FAILED", "STOPPED"], db.List().Select(x => x.State).Order());
        folder.Sql("UPDATE parts SET modified=1");
        db.Prune(1);
        Assert.Empty(db.List());
    }

    [Fact]
    public void DelayedRecorderDrainsOnlyOutputBeforeItsFirstStop()
    {
        using var folder = new Folder();
        using var db = folder.Open();
        db.Configure(true, 30, false, "");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = TranscriptWriter.Open(folder.Root, "slow", "", async record =>
        {
            await start.Task.ConfigureAwait(false);
            record();
        })!;
        try
        {
            writer.Append("before\n"u8);
            writer.Append("first stop"u8);
            for (int i = 0; i < 3; i++)
            {
                db.Configure(false, 30, false, "");
                writer.Append("disabled\n"u8);
                db.Configure(true, 30, false, "");
                writer.Append("restarted\n"u8);
            }
        }
        finally { start.SetResult(); }
        writer.Dispose();
        Assert.False(writer.Failed);
        var stopped = Assert.Single(db.List());
        Assert.Equal("STOPPED", stopped.State);
        Assert.Equal(["before", "first stop"], db.Read(stopped.Id).Where(e => e.Kind == "OUTPUT").Select(e => e.Text));
        Assert.Null(db.FirstStop(stopped.Id));
    }

    [Fact]
    public void PruningReclaimsAnAbandonedRecorderEvenBeforeItsFirstPacket()
    {
        using var folder = new Folder();
        using var db = folder.Open();
        db.Configure(true, 30, false, "");
        var session = Guid.NewGuid();
        using (var pending = folder.Open())
        {
            Assert.NotNull(pending.RegisterWriter(session));
            db.Configure(false, 30, false, "");
            Assert.NotNull(db.FirstStop(session));
        }
        db.Prune(30);
        Assert.Null(db.FirstStop(session));
        Assert.Empty(db.List());
    }

    [Fact]
    public async Task StoppingRecordingOnlyAffectsExistingWritersEvenIfQuicklyReenabled()
    {
        using var folder = new Folder();
        using var db = folder.Open();
        db.Configure(true, 30, false, "");
        using var writer = TranscriptWriter.Open(folder.Root, "first", "")!;
        writer.Append("before stop\n"u8);
        for (int i = 0; db.List().Count == 0 && i < 100; ++i) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal("RECORDING", Assert.Single(db.List()).State);
        db.Configure(false, 30, false, "");
        writer.Append("while disabled\n"u8);
        db.Configure(true, 30, false, "");
        writer.Append("after restart\n"u8);
        writer.Dispose();
        var stopped = Assert.Single(db.List());
        Assert.Equal("STOPPED", stopped.State);
        Assert.Equal(["before stop"], db.Read(stopped.Id).Where(e => e.Kind == "OUTPUT").Select(e => e.Text));
        using (var next = TranscriptWriter.Open(folder.Root, "second", "")!) next.Append("new recording"u8);
        Assert.Equal("COMPLETE", Assert.Single(db.List("new recording")).State);
    }

    [Fact]
    public async Task PeriodicFlushIsDurableAndDisablingSettingsStopsAnActiveWriter()
    {
        using var folder = new Folder();
        using var db = folder.Open();
        db.Configure(true, 30, false, "");
        using var writer = TranscriptWriter.Open(folder.Root, "active", "")!;
        writer.Append("checkpoint"u8);
        for (int i = 0; db.List("checkpoint").Count == 0 && i < 100; ++i) await Task.Delay(100, TestContext.Current.CancellationToken);
        var record = Assert.Single(db.List("checkpoint"));
        db.Prune(30);
        Assert.Equal("RECORDING", db.List()[0].State);
        db.Delete(record.Id);
        Assert.NotEmpty(db.List());
        db.Configure(false, 30, false, "");
        for (int i = 0; db.List()[0].State == "RECORDING" && i < 100; ++i) await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal("STOPPED", db.List()[0].State);
    }

    [Fact]
    public void AbandonedWorkerIsMarkedInterruptedAndCanBeDeleted()
    {
        using var folder = new Folder();
        using var db = folder.Open();
        db.Configure(true, 30, false, "");
        using (TranscriptWriter.Open(folder.Root, "host", "user")) { }
        string stale = Path.Combine(folder.Root, $"transcript-{Assert.Single(db.List()).Id:N}.lock");
        File.WriteAllBytes(stale, []);
        folder.Sql("DELETE FROM parts WHERE number=1");
        db.Prune(30);
        Assert.False(File.Exists(stale));
        var item = Assert.Single(db.List());
        Assert.Equal("INTERRUPTED", item.State);
        db.Delete(item.Id);
        Assert.Empty(db.List());
    }

    [Fact]
    public void ChainValidationPreventsMissingOrMismatchedParts()
    {
        using var src = new Folder();
        using var dst = new Folder();
        using var db = src.Open();
        using var other = dst.Open();
        db.Configure(true, 30, false, "");
        using (var writer = TranscriptWriter.Open(src.Root, "host", "")!) writer.Append("output"u8);
        var record = Assert.Single(db.List());
        var parts = db.Export(record.Id).ToArray();
        Assert.Throws<InvalidDataException>(() => other.Import(parts[0].Header.Id, parts[1].Bytes, ""));
        Assert.Throws<InvalidDataException>(() => other.Import(parts[1].Header.Id, parts[1].Bytes, ""));
        other.Import(parts[0].Header.Id, parts[0].Bytes, "");
        Assert.Equal("INTERRUPTED", other.List()[0].State);
        other.Import(parts[1].Header.Id, parts[1].Bytes, "");
        Assert.Equal("COMPLETE", other.List()[0].State);
        Assert.Throws<InvalidDataException>(() => other.Has(parts[0].Header.Id with { Part = Guid.NewGuid() }));
        dst.Sql("UPDATE parts SET packet=x'1234' WHERE number=0");
        Assert.False(other.Has(parts[0].Header.Id));
        Assert.Throws<InvalidDataException>(() => other.Import(parts[0].Header.Id, [.. parts[0].Bytes, 32], ""));
        other.Import(parts[0].Header.Id, parts[0].Bytes, "");
        Assert.True(other.Has(parts[0].Header.Id));
        dst.Sql("UPDATE parts SET digest='wrong' WHERE number=0");
        Assert.Throws<InvalidDataException>(() => other.Export(record.Id).ToArray());
    }
}
