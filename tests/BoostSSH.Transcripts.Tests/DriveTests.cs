using System.Net;
using System.Text;
using System.Text.Json;

namespace BoostSSH.Transcripts.Tests;

internal sealed class FakeDrive : HttpMessageHandler
{
    internal Dictionary<string, byte[]> Content { get; } = [];
    internal List<object> Items { get; } = [];
    internal bool Incomplete, Repeat;
    internal bool Null, LostReceipt;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Uri uri = request.RequestUri!;
        Assert.Equal("https", uri.Scheme);
        Assert.Equal("www.googleapis.com", uri.Host);
        if (request.Method == HttpMethod.Post)
        {
            Assert.Equal("/upload/drive/v3/files", uri.AbsolutePath);
            Assert.Contains("uploadType=multipart", uri.Query);
            var parts = Assert.IsType<MultipartContent>(request.Content).ToArray();
            Assert.Equal(2, parts.Length);
            byte[] bytes = await parts[1].ReadAsByteArrayAsync(token);
            var packet = TranscriptCodec.Parse(bytes);
            using var document = JsonDocument.Parse(await parts[0].ReadAsByteArrayAsync(token));
            var data = document.RootElement;
            Assert.Equal("appDataFolder", data.GetProperty("parents")[0].GetString());
            Assert.Equal(packet.Part + ".boostssh", data.GetProperty("name").GetString());
            var props = data.GetProperty("appProperties").Deserialize<Dictionary<string, string>>()!;
            Assert.Equal("transcript", props["boostssh-kind"]);
            Assert.Equal(packet.Session.ToString(), props["boostssh-vault"]);
            Assert.Equal(packet.Part.ToString(), props["boostssh-snapshot"]);
            Assert.Equal((packet.Sequence + 1).ToString(), props["boostssh-epoch"]);
            string id = "mock-id_" + Items.Count;
            Content[id] = bytes.ToArray();
            Items.Insert(0, new { id, appProperties = props });
            if (LostReceipt) return Response("{}"u8.ToArray());
            return Response(JsonSerializer.SerializeToUtf8Bytes(new { id }));
        }
        if (uri.AbsolutePath == "/drive/v3/files")
        {
            Assert.Contains("spaces=appDataFolder", uri.Query);
            Assert.Contains("transcript", Uri.UnescapeDataString(uri.Query));
            if (Null) return Response("null"u8.ToArray());
            bool more = !uri.Query.Contains("pageToken=");
            return Response(JsonSerializer.SerializeToUtf8Bytes(new
            {
                incompleteSearch = Incomplete,
                files = more ? Items : [],
                nextPageToken = more || Repeat ? "second page" : null
            }));
        }
        Assert.Equal("?alt=media", uri.Query);
        return Response(Content[uri.Segments.Last()].ToArray());
    }

    private static HttpResponseMessage Response(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
}

public sealed class DriveTests
{
    [Fact]
    public async Task UploadRequiresAReceiptAndReconcilesUnconfirmedPartsOnRetry()
    {
        using var folder = new Folder();
        using var db = folder.Open();
        using var fake = new FakeDrive { LostReceipt = true };
        using var http = new HttpClient(fake);
        var drive = new TranscriptDrive(http);
        var token = TestContext.Current.CancellationToken;
        db.Configure(true, 30, false, "");
        using (var writer = TranscriptWriter.Open(folder.Root, "host", "")!) writer.Append("recorded"u8);
        var session = Assert.Single(db.List());
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.UploadAsync(db, session.Id, token));
        Assert.Single(fake.Items);
        fake.LostReceipt = false;
        Assert.Equal(new TranscriptDrive.Outcome(1, 0), await drive.UploadAsync(db, session.Id, token));
        Assert.Equal(2, fake.Items.Count);
    }

    [Fact]
    public async Task MissingMetadataDoesNotPreventRestoringOtherRecordings()
    {
        using var src = new Folder();
        using var dst = new Folder();
        using var db = src.Open();
        using var other = dst.Open();
        using var fake = new FakeDrive();
        using var http = new HttpClient(fake);
        var drive = new TranscriptDrive(http);
        var token = TestContext.Current.CancellationToken;
        db.Configure(true, 30, false, "");
        using (var writer = TranscriptWriter.Open(src.Root, "healthy", "")!) writer.Append("preserved"u8);
        var session = Assert.Single(db.List());
        await drive.UploadAsync(db, session.Id, token);
        fake.Items.Insert(0, new { id = "missing-properties" });
        fake.Items.Insert(0, new { appProperties = new { } });
        fake.Items.Insert(0, null!);

        Assert.Equal(new TranscriptDrive.Outcome(2, 3), await drive.RestoreAsync(other, "", token));
        Assert.Equal("preserved", Assert.Single(other.Read(session.Id, "preserved")).Text);
        Assert.Equal(new TranscriptDrive.Outcome(0, 3), await drive.UploadAsync(db, session.Id, token));
    }

    [Fact]
    public async Task EncryptedPacketRestoresOnSecondDeviceAfterExplicitUploadAndPassphrase()
    {
        using var src = new Folder();
        using var dst = new Folder();
        using var db = src.Open();
        using var other = dst.Open();
        using var fake = new FakeDrive();
        using var http = new HttpClient(fake);
        var drive = new TranscriptDrive(http);
        var token = TestContext.Current.CancellationToken;
        db.Configure(true, 30, true, "example passphrase");
        db.Configure(true, 30, true, "");
        using (var writer = TranscriptWriter.Open(src.Root, "test-endpoint", "user")!) writer.Append("visible text"u8);
        var session = Assert.Single(db.List());
        Assert.True(session.Encrypted);
        Assert.Equal(2, (await drive.UploadAsync(db, session.Id, token)).Processed);
        Assert.Equal(0, (await drive.UploadAsync(db, session.Id, token)).Processed);
        foreach (var bytes in fake.Content.Values)
        {
            Assert.DoesNotContain("visible text", Encoding.UTF8.GetString(bytes));
            Assert.NotNull(TranscriptCodec.Parse(bytes).Epoch);
        }
        Assert.Equal(1, (await drive.RestoreAsync(other, "incorrect", token)).Problems);
        Assert.Empty(other.List());
        Assert.Equal(new TranscriptDrive.Outcome(2, 0), await drive.RestoreAsync(other, "example passphrase", token));
        Assert.Equal(new TranscriptDrive.Outcome(0, 0), await drive.RestoreAsync(other, "", token));
        dst.Sql("UPDATE parts SET packet=x'00' WHERE number=1");
        Assert.Equal(new TranscriptDrive.Outcome(1, 0), await drive.RestoreAsync(other, "", token));
        Assert.Equal("visible text", Assert.Single(other.Read(session.Id, "visible")).Text);
        Assert.Equal(db.Export(session.Id).Select(p => p.Bytes), other.Export(session.Id).Select(p => p.Bytes));
    }

    [Fact]
    public async Task DriveChecksMetadataPageCompletionAndRemoteIdentifiersBeforeDownload()
    {
        using var folder = new Folder();
        using var db = folder.Open();
        using var fake = new FakeDrive();
        using var http = new HttpClient(fake);
        var drive = new TranscriptDrive(http);
        var token = TestContext.Current.CancellationToken;
        string guid = Guid.NewGuid().ToString();
        void Bad(string field, string value, string id = "file")
        {
            var props = new Dictionary<string,string>
            {
                ["boostssh-kind"] = "transcript", ["boostssh-vault"] = guid, ["boostssh-snapshot"] = guid, ["boostssh-epoch"] = "1"
            };
            props["boostssh-" + field] = value;
            fake.Items.Add(new { id, appProperties = props });
        }
        Bad("kind", "snapshot");
        Bad("vault", "invalid");
        Bad("snapshot", "invalid");
        Bad("epoch", "zero");
        Bad("epoch", "0");
        Bad("epoch", "100002");
        Bad("epoch", "1", "");
        Bad("epoch", "1", new string('a',257));
        Bad("epoch", "1", "../file");
        Assert.Equal(9, (await drive.RestoreAsync(db, "", token)).Problems);
        fake.Repeat = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.RestoreAsync(db, "", token));
        fake.Incomplete = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.RestoreAsync(db, "", token));
        fake.Null = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.RestoreAsync(db, "", token));
    }
}
