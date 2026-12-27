using System.Diagnostics;
using BoostSSH.Protection;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoostSSH.Kubernetes;

internal enum Operation
{
    Namespaces, Pods, Logs, PreviousLogs, Events, Deployments, Services, Nodes,
    HelmReleases, HelmHistory, ConnectionInfo
}

internal sealed record Query(Operation Operation, string Namespace, string Name = "", string Container = "")
{
    internal bool IsHelm => Operation is Operation.HelmReleases or Operation.HelmHistory;

    internal static string Identifier(string value)
    {
        if (value.Length is < 1 or > 253 || !char.IsAsciiLetterOrDigit(value[0]) ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            throw new InvalidDataException("Enter a valid resource name or namespace.");
        return value;
    }

    internal string[] Arguments()
    {
        string[] command = Operation switch
        {
            Operation.Namespaces => ["get", "namespaces"],
            Operation.Pods => ["get", "pods", "-o", "wide"],
            Operation.Logs or Operation.PreviousLogs => ["logs", Identifier(Name), "--tail=300", "--timestamps",
                .. Container.Length == 0 ? Array.Empty<string>() : new[] { "-c", Identifier(Container) },
                .. Operation == Operation.Logs ? Array.Empty<string>() : new[] { "--previous" }],
            Operation.Events => ["get", "events", "--sort-by=.metadata.creationTimestamp"],
            Operation.Deployments => ["get", "deployments", "-o", "wide"],
            Operation.Services => ["get", "services", "-o", "wide"],
            Operation.Nodes => ["get", "nodes", "-o", "wide"],
            Operation.HelmReleases => ["list"],
            Operation.HelmHistory => ["history", Identifier(Name)],
            Operation.ConnectionInfo => ["version", "--output=json"],
            _ => throw new ArgumentOutOfRangeException()
        };
        return [.. command, "--namespace", Identifier(Namespace)];
    }
}

internal static class VersionProbe
{
    internal static async Task<Release> ResolveAsync(ClusterContext context, CancellationToken token) =>
        (await ProbeAsync(context, token)).Release;

    private static async Task<ServerDetails> ProbeAsync(ClusterContext context, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
        if (context.Authority != null)
        {
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true };
            policy.CustomTrustStore.ImportFromPem(Decode(context.Authority));
            handler.SslOptions.CertificateChainPolicy = policy;
        }
        using var certificate = ClientCertificate(context);
        if (certificate != null) handler.SslOptions.ClientCertificates = new X509CertificateCollection { certificate };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 64 * 1024 };
        return await RequestDetailsAsync(client, context, token);
    }

    private static string Decode(string encoded) => Encoding.UTF8.GetString(Convert.FromBase64String(encoded));

    internal static X509Certificate2? ClientCertificate(ClusterContext context)
    {
        if (context.Certificate == null) return null;
        var certificate = X509Certificate2.CreateFromPem(Decode(context.Certificate), Decode(context.Key!));
        if (!OperatingSystem.IsWindows()) return certificate;
        using var transient = certificate;
        // Schannel requires an associated key container for TLS client authentication.
        byte[] key = transient.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(key, null); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private sealed record ServerVersion(
        [property: JsonPropertyName("major")] string? Major,
        [property: JsonPropertyName("minor")] string? Minor,
        [property: JsonPropertyName("gitVersion")] string? GitVersion);

    internal sealed record ServerDetails(Release Release, string Version);

    internal static async Task<Release> RequestAsync(HttpClient client, ClusterContext context, CancellationToken token) =>
        (await RequestDetailsAsync(client, context, token)).Release;

    internal static async Task<ServerDetails> RequestDetailsAsync(HttpClient client, ClusterContext context, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, context.Server + "/version");
        if (context.Token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.Token);
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        const string invalid = "Unable to detect the Kubernetes version. Choose a client version manually.";
        ServerVersion? version;
        try { version = JsonSerializer.Deserialize<ServerVersion>(await response.Content.ReadAsByteArrayAsync(token)); }
        catch (JsonException) { throw new InvalidDataException(invalid); }
        if (version?.Minor is not { } minor || !int.TryParse(version.Major, out int major))
            throw new InvalidDataException(invalid);
        int digits = 0;
        while (digits < minor.Length && char.IsAsciiDigit(minor[digits])) digits++;
        if (!int.TryParse(minor.AsSpan(0, digits), out int number)) throw new InvalidDataException(invalid);
        string display = version.GitVersion is { Length: > 0 and <= 128 } git &&
            git.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') ? git : $"{major}.{number}";
        return new(Release.Closest(major, number), display);
    }

    internal static Task<string> InformationAsync(ClusterContext context, string pin, CancellationToken token) =>
        InformationCore(context, pin, token, ProbeAsync);

    internal static async Task<string> InformationCore(ClusterContext context, string pin, CancellationToken token,
        Func<ClusterContext, CancellationToken, Task<ServerDetails>> probe)
    {
        Release? selected = pin == Release.Auto ? null : Release.Pin(pin);
        string server = "Unavailable", status = "Unavailable (connection, trust or authorization failed)";
        var elapsed = Stopwatch.StartNew();
        bool connected = false;
        try
        {
            var details = await probe(context, token);
            selected ??= details.Release;
            server = details.Version;
            status = "Connected (version endpoint)";
            connected = true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { /* Do not display server bodies, TLS errors or credentials. */ }
        string latency = connected ? $"{elapsed.Elapsed.TotalMilliseconds:F0} ms" : "Unavailable";
        return $"Connection status: {status}\nServer version: {server}\n" +
            $"kubectl client version: {selected?.Kubectl ?? "Auto (not resolved)"}\n" +
            $"Helm client version: {selected?.Helm ?? "Auto (not resolved)"}\n" +
            $"Version request latency: {latency}\n\nClient versions are the selected pinned tools. " +
            "This check does not download tools or verify access to every resource.";
    }
}

/// <summary>Stage kubeconfig and caches under the private LocalProfiles directory.</summary>
internal sealed class OperationFolder : IDisposable
{
    private readonly FileStream lease;
    internal string DirectoryName { get; }
    internal string Config => Path.Combine(DirectoryName, "config");

    internal OperationFolder(string root)
    {
        DirectoryName = Path.Combine(root, "run-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(DirectoryName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(DirectoryName);
        lease = File.Open(Path.Combine(DirectoryName, "lease"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    internal void Write(ClusterContext context, string ns)
    {
        byte[] data = context.ForClient(ns);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(Config, options)) file.Write(data);
            if (OperatingSystem.IsWindows())
                File.SetAttributes(Config, FileAttributes.Temporary | FileAttributes.NotContentIndexed);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static void CleanInterrupted(string root)
    {
        foreach (var dir in new DirectoryInfo(root).EnumerateDirectories("run-*"))
        {
            if (!Guid.TryParseExact(dir.Name.AsSpan(4), "N", out _) ||
                dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            try
            {
                using (File.Open(Path.Combine(dir.FullName, "lease"), FileMode.Open, FileAccess.Write, FileShare.None)) { }
                dir.Delete(true);
            }
            catch (IOException) { } // The owning operation still holds its lease, or just finished.
        }
    }

    public void Dispose()
    {
        lease.Dispose();
        Directory.Delete(DirectoryName, true);
    }
}

internal sealed class ToolUnavailableException() : Exception(
    "This device could not start the Kubernetes tool. Check app permissions and device restrictions.");

internal static class ClusterActions
{
    internal static Task<string> RunAsync(string root, LocalProfile profile, Query query,
                                         QueryProgress progress, CancellationToken token)
    {
        if (query.Operation == Operation.ConnectionInfo)
        {
            _ = query.Arguments();
            token.ThrowIfCancellationRequested();
            return VersionProbe.InformationAsync(profile.Selected, profile.Pin, token);
        }
        var tools = new VerifiedTools(Path.Combine(root, "clients"), VerifiedTools.Official, progress.ConfirmDownload);
        return RunCore(root, profile, query, progress, token, VersionProbe.ResolveAsync, tools.OpenAsync, Execute);
    }

    internal static async Task<string> RunCore(string root, LocalProfile profile, Query query, IProgress<string> progress,
                                              CancellationToken token,
                                              Func<ClusterContext, CancellationToken, Task<Release>> resolve,
                                              Func<ToolPackage, CancellationToken, Task<FileStream>> open,
                                              Func<ProcessStartInfo, CancellationToken, Task<string>> execute)
    {
        string[] args = query.Arguments();
        progress.Report("Resolving client version…");
        var context = profile.Selected;
        var release = profile.Pin == Release.Auto
            ? await resolve(context, token) : Release.Pin(profile.Pin);

        var package = release.Package(query.IsHelm, RuntimeInformation.ProcessArchitecture);
        progress.Report($"Checking {package.Address.Host} package for Kubernetes {release.Label}…");
        await using var tool = await open(package, token);
        using var run = new OperationFolder(root);
        run.Write(context, query.Namespace);
        progress.Report($"Querying {context.Name} with Kubernetes {release.Label}…");
        try { return await execute(StartInfo(VerifiedExecutable.LaunchPath(tool), run, args), token); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            throw new ToolUnavailableException();
        }
    }

    internal static ProcessStartInfo StartInfo(string executable, OperationFolder run, string[] args)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = run.DirectoryName,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        // Never inherit KUBECONFIG, HELM_* variables, proxy credentials or plugin search paths.
        info.Environment.Clear();
        if (OperatingSystem.IsLinux())
        {
            info.Environment["PATH"] = "/usr/bin:/bin";
            info.Environment["LANG"] = "C.UTF-8";
            info.Environment["TMPDIR"] = run.DirectoryName;
        }
        else
        {
            info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            info.Environment["PATH"] = Environment.SystemDirectory;
        }
        foreach (string variable in new[] { "HOME", "USERPROFILE", "TEMP", "TMP" })
            info.Environment[variable] = run.DirectoryName;
        info.Environment["HELM_PLUGINS"] = Path.Combine(run.DirectoryName, "disabled-plugins");
        info.Environment["HELM_CACHE_HOME"] = Path.Combine(run.DirectoryName, "cache");
        info.Environment["HELM_CONFIG_HOME"] = Path.Combine(run.DirectoryName, "settings");
        info.Environment["HELM_DATA_HOME"] = Path.Combine(run.DirectoryName, "data");
        foreach (string arg in args) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--kubeconfig");
        info.ArgumentList.Add(run.Config);
        return info;
    }

    internal static async Task<string> Execute(ProcessStartInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info)!;
        process.StandardInput.Close();
        var stdout = ReadBounded(process.StandardOutput, token);
        var stderr = ReadBounded(process.StandardError, token);
        try
        {
            await process.WaitForExitAsync(token);
            await Task.WhenAll(stdout, stderr);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("The client failed. Check server trust, access, namespace and resource name.");
        string result = await stdout;
        return string.IsNullOrWhiteSpace(result) ? "No results." : result;
    }

    internal static async Task<string> ReadBounded(TextReader reader, CancellationToken token)
    {
        const int limit = 256 * 1024;
        var result = new StringBuilder();
        char[] chunk = new char[4096];
        bool truncated = false;
        int read;
        while ((read = await reader.ReadAsync(chunk, token)) != 0)
        {
            int keep = Math.Min(limit - result.Length, read);
            result.Append(chunk, 0, keep);
            truncated |= keep < read; // Keep draining both pipes to avoid blocking the child.
        }
        if (truncated)
        {
            if (char.IsHighSurrogate(result[^1])) result.Length--;
            result.AppendLine().Append("[Output truncated]");
        }
        return result.ToString();
    }
}
