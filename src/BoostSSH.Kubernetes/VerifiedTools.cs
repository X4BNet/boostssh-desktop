using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace BoostSSH.Kubernetes;

/// <summary>Read-only handles keep verified bytes locked until the child has exited.</summary>
internal sealed class VerifiedTools(string folder, HttpClient client)
{
    internal static readonly HttpClient Official = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromMinutes(3) };

    private const long MaximumBytes = 256L * 1024 * 1024;
    private static readonly SemaphoreSlim CacheGate = new(1);

    internal async Task<FileStream> OpenAsync(ToolPackage package, CancellationToken token)
    {
        await CacheGate.WaitAsync(token);
        try
        {
            string path = Path.Combine(folder, package.Digest);
            Directory.CreateDirectory(path);
            string target = Path.Combine(path, package.Entry == null ? "kubectl.exe" : "helm.zip");
            byte[] digest = Convert.FromHexString(package.Digest);
            var file = await Verified(target, digest, token);
            if (file == null)
            {
                using var response = await Download(package.Address, token);
                await using var content = await response.Content.ReadAsStreamAsync(token);
                file = await Install(content, target, digest, token);
            }
            if (package.Entry == null) return file;

            // Never trust an unpacked EXE on its own. Re-derive the expected hash from
            // the verified archive, restricting extraction to the one expected member.
            using (file)
            using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
            {
                var entry = zip.GetEntry(package.Entry);
                if (entry == null || entry.Length > MaximumBytes) throw new InvalidDataException("Invalid Helm archive.");
                await using var member = entry.Open();
                byte[] expected = await SHA256.HashDataAsync(member, token);
                string exe = Path.Combine(path, "helm.exe");
                var cached = await Verified(exe, expected, token);
                if (cached != null) return cached;
                await using var source = entry.Open();
                return await Install(source, exe, expected, token);
            }
        }
        finally { CacheGate.Release(); }
    }

    private async Task<HttpResponseMessage> Download(Uri address, CancellationToken token)
    {
        for (int redirects = 0; redirects < 4; ++redirects)
        {
            if (address.Scheme != "https" || !address.IsDefaultPort || address.UserInfo.Length != 0 ||
                address.Host is not ("dl.k8s.io" or "cdn.dl.k8s.io" or "get.helm.sh"))
                throw new InvalidDataException("Tool download redirected outside the official distribution site.");

            var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if (response.Headers.Location is not { } location)
                    throw new HttpRequestException($"The official download returned HTTP {(int)response.StatusCode}.");
                address = new Uri(address, location);
            }
        }
        throw new HttpRequestException("Too many redirects while downloading a Kubernetes tool.");
    }

    private static async Task<FileStream?> Verified(string path, byte[] digest, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        try
        {
            if (stream.Length <= MaximumBytes && (await SHA256.HashDataAsync(stream, token)).AsSpan().SequenceEqual(digest))
            {
                stream.Position = 0;
                return stream;
            }
        }
        catch { stream.Dispose(); throw; }
        stream.Dispose();
        return null;
    }

    private static async Task<FileStream> Install(Stream source, string target, byte[] digest, CancellationToken token)
    {
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using (var sink = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536];
                int count;
                while ((count = await source.ReadAsync(buffer, token)) != 0)
                {
                    if (sink.Position + count > MaximumBytes) throw new InvalidDataException("Tool is too large.");
                    await sink.WriteAsync(buffer.AsMemory(0, count), token);
                }
            }
            using (var check = await Verified(temp, digest, token))
                if (check == null) throw new InvalidDataException("The downloaded tool failed SHA-256 verification.");
            File.Move(temp, target, true);
            return await Verified(target, digest, token) ?? throw new InvalidDataException("Unable to verify installed tool.");
        }
        finally { File.Delete(temp); }
    }
}
