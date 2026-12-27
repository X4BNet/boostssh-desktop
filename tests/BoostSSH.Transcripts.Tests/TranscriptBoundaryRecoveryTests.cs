using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using BoostSSH.Protection;
using Microsoft.Data.Sqlite;

namespace BoostSSH.Transcripts.Tests;

public sealed class TranscriptBoundaryRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidProtectedPacketStaysRepairableWithoutHidingHealthyHistory(bool invalidSchema)
    {
        using var folder = new Folder();
        using var store = folder.Open();
        var header = new Segment(1, Guid.NewGuid(), Guid.NewGuid(), 0, "", []);
        var payload = new TranscriptPayload("damaged", "COMPLETE", 1, 2, [new(1, "OUTPUT", "restored")]);
        byte[] original = TranscriptCodec.Encode(header, payload, null);
        store.Import(header.Id, original, "");
        var healthy = new Segment(1, Guid.NewGuid(), Guid.NewGuid(), 0, "", []);
        store.Import(healthy.Id, TranscriptCodec.Encode(healthy, payload with { Destination = "healthy" }, null), "");
        byte[] damaged = invalidSchema ? JsonSerializer.SerializeToUtf8Bytes(
            TranscriptCodec.Parse(original) with { Version = 2 }, TranscriptCodec.Json) : "{broken"u8.ToArray();
        using (var protection = ProfileProtection.Open(folder.Root, Path.Combine(folder.Root, "transcripts.db")))
        {
            byte[] wrapped = protection.Protect(damaged, "BoostSSH.Transcripts/" + header.Part);
            using var database = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(folder.Root, "transcripts.db"), Pooling = false }.ToString());
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "UPDATE parts SET packet=$packet WHERE id=$id";
            command.Parameters.AddWithValue("$packet", wrapped);
            command.Parameters.AddWithValue("$id", header.Part.ToString());
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.True(Assert.Single(store.List(), r => r.Id == header.Session).Unreadable);
        Assert.Equal(healthy.Session, Assert.Single(store.List("healthy")).Id);
        if (invalidSchema) Assert.Throws<InvalidDataException>(() => store.Read(header.Session).ToArray());
        else Assert.Throws<JsonException>(() => store.Read(header.Session).ToArray());
        store.Import(header.Id, original, "");
        Assert.False(Assert.Single(store.List(), r => r.Id == header.Session).Unreadable);
        Assert.Equal("restored", Assert.Single(store.Read(header.Session)).Text);
    }

    [Fact]
    public void RejectedEpochIsRememberedOnlyForOneRestoreAttemptAndCanBeRetried()
    {
        using var folder = new Folder();
        using var store = folder.Open();
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Interop", "transcripts", "Android.json"));
        var header = TranscriptCodec.Parse(bytes);
        HashSet<string> rejected = [];
        Assert.ThrowsAny<CryptographicException>(() => store.Import(header.Id, bytes, "incorrect", rejected));
        Assert.Contains(header.Epoch!, rejected);
        Assert.Throws<InvalidDataException>(() => store.Import(header.Id, bytes, "fixture-π", rejected));
        Assert.Empty(store.List());
        store.Import(header.Id, bytes, "fixture-π", []);
        Assert.Equal(header.Session, Assert.Single(store.List()).Id);
        Assert.Contains(store.Read(header.Session), e => e.Text.Contains("Hello"));
    }

    [Fact]
    public void ImportRejectsReusedPartIdentityWithoutReplacingTheOriginalRecording()
    {
        using var folder = new Folder();
        using var store = folder.Open();
        var header = new Segment(1, Guid.NewGuid(), Guid.NewGuid(), 0, "", []);
        var payload = new TranscriptPayload("original", "COMPLETE", 1, 2, [new(1, "OUTPUT", "preserved")]);
        byte[] original = TranscriptCodec.Encode(header, payload, null);
        store.Import(header.Id, original, "");
        var reused = header with { Session = Guid.NewGuid() };
        byte[] other = TranscriptCodec.Encode(reused, payload with { Destination = "replacement" }, null);
        Assert.Throws<InvalidDataException>(() => store.Import(reused.Id, other, ""));
        Assert.Equal(header.Session, Assert.Single(store.List()).Id);
        Assert.Equal("preserved", Assert.Single(store.Read(header.Session)).Text);
        Assert.Equal(original, Assert.Single(store.Export(header.Session)).Bytes);
    }

    [Fact]
    public void SaturatedItemQueueFailsWithoutBlockingAndRetainsOnlyAcceptedOutput()
    {
        using var folder = new Folder();
        using var store = folder.Open();
        store.Configure(true, 30, false, "");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = TranscriptWriter.Open(folder.Root, "delayed", "", async record =>
        {
            await start.Task.ConfigureAwait(false);
            record();
        })!;
        try
        {
            for (int i = 0; i < 256; i++) writer.Append("accepted\n"u8);
            Assert.False(writer.Failed);
            writer.Append("item-overflow\n"u8);
            writer.Append("after-failure\n"u8);
            Assert.True(writer.Failed);
        }
        finally { start.SetResult(); }
        writer.Finish(true);
        var recording = Assert.Single(store.List());
        Assert.Equal("FAILED", recording.State);
        Assert.Equal(Enumerable.Repeat("accepted", 256), store.Read(recording.Id).Where(e => e.Kind == "OUTPUT").Select(e => e.Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmptyBackspaceAndIgnoredLineControlsDoNotChangeTextAndAlternateFlushStaysPrivate(bool utf8)
    {
        List<TranscriptEvent> events = [];
        var text = new TranscriptText(events.Add, utf8);
        var encoding = utf8 ? Encoding.UTF8 : Encoding.Latin1;
        text.Accept(encoding.GetBytes("\b\v\f\rnormal\b!\n\e[?1049hhidden\b\v\f"), 1);
        text.Flush();
        Assert.DoesNotContain(events, e => e.Text.Contains("hidden"));
        Assert.Equal("norma!", Assert.Single(events, e => e.Kind == "OUTPUT").Text);
        text.Accept(encoding.GetBytes("\e[?47lafter\n"), 2, true);
        Assert.Equal(["norma!", "after"], events.Where(e => e.Kind == "OUTPUT").Select(e => e.Text));
    }
}
