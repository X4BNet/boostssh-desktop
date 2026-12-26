using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace BoostSSH.Sync;

/// <summary>Drive v3 appDataFolder transport. Only encrypted envelopes can be uploaded.</summary>
internal sealed class DriveStore(HttpClient http, string parent = "appDataFolder", string? sharedDrive = null)
{
    private const string Files = "https://www.googleapis.com/drive/v3/files";
    private const string Upload = "https://www.googleapis.com/upload/drive/v3/files";
    private const string Fields = "id,appProperties,md5Checksum";
    private sealed record Page(List<RemoteFile> Files, string? NextPageToken = null, bool IncompleteSearch = false);
    private sealed record RemoteFile(string Id, Dictionary<string, string> AppProperties, string? Md5Checksum = null);
    internal sealed record Object(Envelope Envelope, string Digest, string FileId);
    internal sealed record Folder(string Id, string Name, string MimeType, Permissions Capabilities,
        string? DriveId = null, bool Trashed = false);
    internal sealed record Permissions(bool CanAddChildren = false, bool CanShare = false);
    private const string FolderFields = "id,name,mimeType,driveId,trashed,capabilities(canAddChildren,canShare)";
    internal bool Shared => parent != "appDataFolder";

    internal async Task<Folder> FolderAsync(string id, CancellationToken cancellation)
    {
        RequireFileId(id);
        if (id == "appDataFolder") throw Wire.Invalid();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Files}/{id}?supportsAllDrives=true&fields={FolderFields}");
        var folder = Wire.Decode<Folder>(await SendAsync(request, cancellation).ConfigureAwait(false));
        if (folder.Trashed || folder.MimeType != "application/vnd.google-apps.folder"
            || id != "root" && folder.Id != id) throw new InvalidDataException("The Drive folder is unavailable.");
        return folder;
    }

    internal async Task<Folder> CreateFolderAsync(string parentId, string name, CancellationToken cancellation)
    {
        var parentFolder = await FolderAsync(parentId, cancellation).ConfigureAwait(false);
        if (!parentFolder.Capabilities.CanAddChildren) throw new InvalidOperationException("The Drive folder is read-only.");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Files}?supportsAllDrives=true&fields={FolderFields}");
        request.Content = Part(Wire.Encode(new
        {
            name, parents = new[] { parentId }, mimeType = "application/vnd.google-apps.folder",
            appProperties = new Dictionary<string, string> { ["boostssh-kind"] = "collection" }
        }), "application/json");
        return Wire.Decode<Folder>(await SendAsync(request, cancellation).ConfigureAwait(false));
    }

    internal async IAsyncEnumerable<Object> ListAsync(string kind, string? vault,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation)
    {
        RequireFileId(parent);
        string query = $"trashed = false and '{parent}' in parents and appProperties has {{ key='boostssh-kind' and value='{kind}' }}";
        if (vault is not null)
        {
            Wire.RequireId(vault);
            query += $" and appProperties has {{ key='boostssh-vault' and value='{vault}' }}";
        }
        string spaces = Shared ? "drive&supportsAllDrives=true&includeItemsFromAllDrives=true" : "appDataFolder";
        if (sharedDrive is not null) spaces += "&corpora=drive&driveId=" + Uri.EscapeDataString(sharedDrive);
        string url = Files + "?spaces=" + spaces + "&pageSize=100&fields=nextPageToken,incompleteSearch,files("
            + Fields + ")&q=" + Uri.EscapeDataString(query);
        HashSet<string> tokens = [];
        string? token = null;
        do
        {
            string address = token is null ? url : url + "&pageToken=" + Uri.EscapeDataString(token);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            var page = Wire.Decode<Page>(await SendAsync(request, cancellation).ConfigureAwait(false));
            if (page.IncompleteSearch) throw new InvalidDataException("Drive returned an incomplete vault listing.");
            foreach (var file in page.Files)
            {
                byte[] bytes = await DownloadAsync(file.Id, cancellation).ConfigureAwait(false);
                var envelope = Wire.Decode<Envelope>(bytes);
                envelope.Validate();
                var props = file.AppProperties;
                if (props.GetValueOrDefault("boostssh-kind") != kind
                    || props.GetValueOrDefault("boostssh-vault") != envelope.VaultId
                    || props.GetValueOrDefault("boostssh-snapshot") != envelope.SnapshotId
                    || envelope.Purpose != (kind == "header" ? "key-wrap" : "snapshot")
                    || vault is not null && envelope.VaultId != vault) throw Wire.Invalid();
                yield return new Object(envelope, Convert.ToHexString(SHA256.HashData(bytes)), file.Id);
            }
            token = page.NextPageToken;
            if (token is not null && (!tokens.Add(token) || tokens.Count > 1000)) throw Wire.Invalid();
        } while (token is not null);
    }

    internal async Task<Object> CreateAsync(Envelope envelope, CancellationToken cancellation)
    {
        var properties = new Dictionary<string, string>
        {
            ["boostssh-kind"] = envelope.Purpose == "key-wrap" ? "header" : "snapshot",
            ["boostssh-vault"] = envelope.VaultId,
            ["boostssh-snapshot"] = envelope.SnapshotId
        };
        if (envelope.Purpose == "snapshot")
            properties["boostssh-epoch"] = envelope.Epoch.ToString(CultureInfo.InvariantCulture);
        byte[] metadata = Wire.Encode(new
        {
            name = envelope.SnapshotId + ".boostssh",
            mimeType = "application/octet-stream",
            parents = new[] { parent },
            appProperties = properties
        });
        byte[] bytes = Wire.Encode(envelope);
        if (bytes.Length > VaultCrypto.MaxEnvelope) throw Wire.Invalid();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            Upload + "?uploadType=multipart&supportsAllDrives=true&fields=" + Fields);
        var content = new MultipartContent("related");
        request.Content = content;
        content.Add(Part(metadata, "application/json"));
        content.Add(Part(bytes, "application/octet-stream"));
        var receipt = Wire.Decode<RemoteFile>(await SendAsync(request, cancellation).ConfigureAwait(false));
        // Drive's upload receipt uses MD5. Verify the full authenticated object separately on read-back.
        if (!string.Equals(receipt.Md5Checksum, Convert.ToHexString(MD5.HashData(bytes)), StringComparison.OrdinalIgnoreCase)
            || !properties.All(p => receipt.AppProperties.GetValueOrDefault(p.Key) == p.Value))
            throw new InvalidDataException("Drive could not verify the upload receipt.");
        byte[] stored = await DownloadAsync(receipt.Id, cancellation).ConfigureAwait(false);
        if (!stored.AsSpan().SequenceEqual(bytes)) throw new InvalidDataException("Drive read-back did not match the upload.");
        return new(envelope, Convert.ToHexString(SHA256.HashData(bytes)), receipt.Id);
    }

    private static ByteArrayContent Part(byte[] bytes, string contentType)
    {
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return part;
    }

    private static void RequireFileId(string id)
    {
        if (id.Length == 0 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw Wire.Invalid();
    }

    private async Task<byte[]> DownloadAsync(string id, CancellationToken cancellation)
    {
        RequireFileId(id);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Files}/{id}?alt=media&supportsAllDrives=true");
        return await SendAsync(request, cancellation).ConfigureAwait(false);
    }

    private async Task<byte[]> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(VaultCrypto.MaxEnvelope, cancellation).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
    }
}
