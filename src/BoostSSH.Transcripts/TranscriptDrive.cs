using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BoostSSH.Transcripts;

/// <summary>Explicit transfers through the caller's linked personal Drive account. The caller owns HttpClient.</summary>
internal sealed class TranscriptDrive(HttpClient http)
{
    private const string Files = "https://www.googleapis.com/drive/v3/files";
    private const string Upload = "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&fields=id";
    private const string Query = "trashed = false and 'appDataFolder' in parents and appProperties has { key='boostssh-kind' and value='transcript' }";
    private sealed record Remote(string? Id = null, Dictionary<string, string>? AppProperties = null);
    private sealed record Page(Remote?[] Files, string? NextPageToken = null, bool IncompleteSearch = false);
    internal sealed record Outcome(int Processed, int Problems);

    private static bool FileId(string? id) => id is { Length: > 0 and <= 256 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private async Task<byte[]> Send(HttpRequestMessage request, CancellationToken token)
    {
        using (request)
        using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(TranscriptCodec.MaxFile, token).ConfigureAwait(false);
            return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        }
    }

    private async Task<(Dictionary<PartId, string> Parts, int Problems)> List(CancellationToken token)
    {
        var parts = new Dictionary<PartId, string>();
        HashSet<string> pages = [];
        int problems = 0;
        string url = Files + "?spaces=appDataFolder&pageSize=100&fields=nextPageToken,incompleteSearch,files(id,appProperties)&q="
            + Uri.EscapeDataString(Query);
        string? page = null;
        do
        {
            string next = page == null ? url : url + "&pageToken=" + Uri.EscapeDataString(page);
            byte[] response = await Send(new(HttpMethod.Get, next), token).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<Page>(response, TranscriptCodec.Json) ?? throw TranscriptCodec.Invalid();
            if (result.IncompleteSearch) throw TranscriptCodec.Invalid();
            foreach (var item in result.Files)
            {
                if (item?.AppProperties is not { } metadata || item.Id is null ||
                    metadata.GetValueOrDefault("boostssh-kind") != "transcript" ||
                    !Guid.TryParseExact(metadata.GetValueOrDefault("boostssh-vault"), "D", out var session) ||
                    !Guid.TryParseExact(metadata.GetValueOrDefault("boostssh-snapshot"), "D", out var part) ||
                    !int.TryParse(metadata.GetValueOrDefault("boostssh-epoch"), NumberStyles.None,
                        CultureInfo.InvariantCulture, out int epoch) || epoch is < 1 or > 100001 ||
                    !FileId(item.Id))
                {
                    ++problems;
                    continue;
                }
                parts.TryAdd(new(session, part, epoch - 1), item.Id);
            }
            page = result.NextPageToken;
            if (page != null && (!pages.Add(page) || pages.Count > 1000)) throw TranscriptCodec.Invalid();
        } while (page != null);
        return (parts, problems);
    }

    internal async Task<Outcome> UploadAsync(TranscriptStore store, Guid session, CancellationToken token)
    {
        var (parts, problems) = await List(token).ConfigureAwait(false);
        int uploaded = 0;
        foreach (var (header, bytes) in store.Export(session))
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (parts.ContainsKey(header.Id)) continue;
                var metadata = new
                {
                    name = header.Part + ".boostssh", parents = new[] { "appDataFolder" }, mimeType = "application/octet-stream",
                    appProperties = new Dictionary<string, string>
                    {
                        ["boostssh-kind"] = "transcript", ["boostssh-vault"] = header.Session.ToString(),
                        ["boostssh-snapshot"] = header.Part.ToString(),
                        ["boostssh-epoch"] = (header.Sequence + 1).ToString(CultureInfo.InvariantCulture)
                    }
                };
                var multipart = new MultipartContent("related")
                {
                    new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(metadata))
                        { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } },
                    new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } }
                };
                byte[] response = await Send(new(HttpMethod.Post, Upload) { Content = multipart }, token).ConfigureAwait(false);
                var receipt = JsonSerializer.Deserialize<Remote>(response, TranscriptCodec.Json);
                if (!FileId(receipt?.Id)) throw new InvalidDataException("Drive did not confirm the uploaded transcript segment.");
                ++uploaded;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return new(uploaded, problems);
    }

    internal async Task<Outcome> RestoreAsync(TranscriptStore store, string password, CancellationToken token)
    {
        var (parts, problems) = await List(token).ConfigureAwait(false);
        int restored = 0;
        HashSet<string> rejectedEpochs = [];
        foreach (var group in parts.GroupBy(pair => pair.Key.Session))
        {
            try
            {
                foreach (var (id, remoteId) in group.OrderBy(pair => pair.Key.Sequence))
                {
                    token.ThrowIfCancellationRequested();
                    if (store.Has(id)) continue;
                    byte[] bytes = await Send(new(HttpMethod.Get, Files + "/" + remoteId + "?alt=media"), token).ConfigureAwait(false);
                    try { store.Import(id, bytes, password, rejectedEpochs); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                    ++restored;
                }
            }
            catch (Exception e) when (e is InvalidDataException or CryptographicException or ArgumentException or JsonException or FormatException)
            {
                ++problems;
            }
            catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                ++problems;
            }
        }
        return new(restored, problems);
    }
}
