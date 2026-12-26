using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace BoostSSH.Sync.Tests;

// Real Drive URLs, query parameters and multipart content, intercepted before any network access.
internal sealed class TestDrive : HttpMessageHandler
{
    internal sealed record Item(string Id, Dictionary<string, string> AppProperties, byte[] Body, string Parent)
    {
        internal Envelope Envelope => Wire.Decode<Envelope>(Body);
        internal string Kind => AppProperties["boostssh-kind"];
        internal object Metadata(bool badChecksum = false) => new
        {
            Id, AppProperties, md5Checksum = badChecksum ? "invalid" : Convert.ToHexStringLower(MD5.HashData(Body))
        };
    }

    internal sealed record Fixture(string Code, Envelope Header, Envelope Snapshot);
    internal readonly List<Item> Items = [];
    internal readonly Dictionary<string, DriveStore.Folder> Folders = new()
    {
        ["root"] = new("root", "My Drive", "application/vnd.google-apps.folder", new(true, true))
    };
    internal string? DeniedFolder { get; set; }
    internal bool BadChecksum { get; set; }
    internal bool BadReadBack { get; set; }
    internal bool Incomplete { get; set; }
    internal bool RepeatToken { get; set; }
    internal bool LoseReceipt { get; set; }
    internal int Uploads;
    internal int PageSize = 100;
    internal int ListCount;
    internal HttpStatusCode? Fail { get; set; }
    internal DriveSyncClient Client => new(new HttpClient(this, disposeHandler: false));

    internal Fixture Load(string? path = null)
    {
        var fixture = Wire.Decode<Fixture>(File.ReadAllBytes(path ?? Path.Combine(AppContext.BaseDirectory, "Interop", "Android.json")));
        Add(fixture.Header);
        Add(fixture.Snapshot);
        return fixture;
    }

    internal Item Add(Envelope e, string parent = "appDataFolder")
    {
        var metadata = new Dictionary<string, string>
        {
            ["boostssh-kind"] = e.Purpose == "snapshot" ? "snapshot" : "header",
            ["boostssh-vault"] = e.VaultId,
            ["boostssh-snapshot"] = e.SnapshotId
        };
        return Add(metadata, Wire.Encode(e), parent);
    }

    private Item Add(Dictionary<string, string> props, byte[] body, string parent)
    {
        var item = new Item(Guid.NewGuid().ToString("N"), props, body, parent);
        Items.Add(item);
        return item;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        Assert.Equal("https", uri.Scheme);
        Assert.Equal("www.googleapis.com", uri.Host);
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (Fail is { } error) return new(error);
        if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/drive/v3/files")
        {
            var data = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken)).RootElement;
            string parent = data.GetProperty("parents")[0].GetString()!;
            Assert.True(Folders[parent].Capabilities.CanAddChildren);
            Assert.Equal("collection", data.GetProperty("appProperties").GetProperty("boostssh-kind").GetString());
            string id = "folder_" + Guid.NewGuid().ToString();
            var created = new DriveStore.Folder(id, data.GetProperty("name").GetString()!,
                data.GetProperty("mimeType").GetString()!, new(true, true), Folders[parent].DriveId);
            Folders[id] = created;
            return Json(created);
        }
        if (request.Method == HttpMethod.Post)
        {
            Assert.Equal("/upload/drive/v3/files", uri.AbsolutePath);
            Assert.Equal("multipart", query["uploadType"]);
            var multipart = Assert.IsType<MultipartContent>(request.Content);
            Assert.Equal("multipart/related", multipart.Headers.ContentType?.MediaType);
            Assert.Equal(2, multipart.Count());
            var metadata = JsonDocument.Parse(await multipart.First().ReadAsByteArrayAsync(cancellationToken)).RootElement;
            string parent = metadata.GetProperty("parents")[0].GetString()!;
            if (parent != "appDataFolder") Assert.True(Folders[parent].Capabilities.CanAddChildren);
            var props = metadata.GetProperty("appProperties").Deserialize<Dictionary<string, string>>()!;
            var bytes = await multipart.Last().ReadAsByteArrayAsync(cancellationToken);
            var item = Add(props, bytes, parent);
            Assert.Equal(item.Envelope.SnapshotId + ".boostssh", metadata.GetProperty("name").GetString());
            if (item.Kind == "snapshot") Assert.Equal(item.Envelope.Epoch.ToString(), props["boostssh-epoch"]);
            Uploads++;
            if (LoseReceipt) throw new HttpRequestException("Simulated lost acknowledgement");
            return Json(item.Metadata(BadChecksum));
        }
        Assert.Equal(HttpMethod.Get, request.Method);
        if (query["alt"] == "media")
        {
            var item = Items.Single(i => i.Id == uri.Segments[^1]);
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(BadReadBack && Uploads > 0 ? [0] : item.Body) };
        }
        if (uri.AbsolutePath != "/drive/v3/files")
        {
            string id = uri.Segments[^1];
            if (id == DeniedFolder) return new(HttpStatusCode.Forbidden);
            return Json(Folders[id]);
        }
        ListCount++;
        Assert.Equal("/drive/v3/files", uri.AbsolutePath);
        string filter = query["q"]!;
        string folder = filter.Split('\'')[1];
        Assert.Contains($"trashed = false and '{folder}' in parents", filter);
        if (folder == "appDataFolder") Assert.Equal("appDataFolder", query["spaces"]);
        else
        {
            Assert.Equal("drive", query["spaces"]);
            Assert.Equal("true", query["supportsAllDrives"]);
            Assert.Equal("true", query["includeItemsFromAllDrives"]);
            if (Folders[folder].DriveId is { } sharedDrive)
            {
                Assert.Equal("drive", query["corpora"]);
                Assert.Equal(sharedDrive, query["driveId"]);
            }
        }
        var matching = Items.Where(i => i.Parent == folder && filter.Contains($"key='boostssh-kind' and value='{i.Kind}'")
            && (!filter.Contains("key='boostssh-vault'") ||
                filter.Contains($"key='boostssh-vault' and value='{i.AppProperties["boostssh-vault"]}'"))).ToArray();
        int offset = int.Parse(query["pageToken"] ?? "0");
        int next = offset + PageSize;
        return Json(new
        {
            files = matching.Skip(offset).Take(PageSize).Select(i => i.Metadata()),
            incompleteSearch = Incomplete,
            nextPageToken = RepeatToken ? "0" : next < matching.Length ? next.ToString() : null
        });
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent(Wire.Encode(value)) };
}
