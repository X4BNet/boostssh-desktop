using System.Diagnostics;
using BoostSSH.Protection;
using System.Net.Http.Headers;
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

    internal static async Task<ServerDetails> ProbeAsync(ClusterContext context, CancellationToken token,
        int? tunnelPort = null)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
        if (tunnelPort is { } port)
        {
            handler.ConnectCallback = async (_, stop) =>
            {
                var tcp = new System.Net.Sockets.TcpClient();
                try
                {
                    await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port, stop);
                    return tcp.GetStream();
                }
                catch { tcp.Dispose(); throw; }
            };
        }
        if (context.Insecure)
        {
            // Manual, per-profile exception only. Imported configs cannot select this.
            if (context.Authority != null || context.TlsName != null)
                throw new InvalidDataException("Review the conflicting TLS settings.");
            handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        }
        if (context.TlsName is { } name) handler.SslOptions.TargetHost = name;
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
        // SocketsHttpHandler derives the TLS host from the HTTP host when opening a connection.
        if (context.TlsName is { } name) request.Headers.Host = name.Contains(':') ? $"[{name}]" : name;
        if (context.Token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.Token);
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        const string invalid = "Unable to detect the Kubernetes server version.";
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

    internal static Task<string> InformationAsync(ClusterContext context, string pin, CancellationToken token,
        string kubectl, string helm) => InformationCore(context, pin, token,
            (selected, stop) => ProbeAsync(selected, stop), kubectl, helm);

    internal static async Task<string> InformationCore(ClusterContext context, string pin, CancellationToken token,
        Func<ClusterContext, CancellationToken, Task<ServerDetails>> probe, string kubectl, string helm)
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
            $"API compatibility: {selected?.Label ?? "Auto (not resolved)"}\n" +
            $"kubectl on PATH: {kubectl}\nHelm on PATH: {helm}\n" +
            $"Version request latency: {latency}\n\nThis check does not verify access to every resource.";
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

    internal void Write(ClusterContext context, string ns, string? brokerProxy = null)
    {
        byte[] data = context.ForClient(ns, brokerProxy);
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

internal static class ClusterActions
{
    internal static Task<string> RunAsync(string root, LocalProfile profile, Query query,
                                         QueryProgress progress, CancellationToken token) =>
        RunCore(root, profile, query, progress, token, InstalledTools.Open, Execute);

    internal static async Task<string> RunCore(string root, LocalProfile profile, Query query, IProgress<string> progress,
                                              CancellationToken token,
                                              Func<bool, FileStream> open,
                                              Func<ProcessStartInfo, CancellationToken, Task<string>> execute,
                                              int? tunnelPort = null)
    {
        string[] args = query.Arguments();
        token.ThrowIfCancellationRequested();
        if ((profile.SshConnectionId != null) != tunnelPort.HasValue)
            throw new InvalidDataException("The selected SSH route is unavailable.");
        var context = profile.Selected;
        progress.Report("Checking kubectl on PATH…");
        using var kubectl = open(false);
        using var run = new OperationFolder(root);
        try
        {
            string version = await InstalledTools.VersionAsync(kubectl, false, run, execute, token);
            if (query.Operation == Operation.ConnectionInfo)
            {
                string optional;
                try
                {
                    using var helmClient = open(true);
                    optional = await InstalledTools.VersionAsync(helmClient, true, run, execute, token);
                }
                catch (Exception error) when (error is ToolUnavailableException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                {
                    optional = "Unavailable (optional)";
                }
                var transport = tunnelPort.HasValue ? "HTTPS over SSH" : "HTTPS";
                return $"Transport: {transport}\n" + await VersionProbe.InformationCore(context, profile.Pin, token,
                    (selected, stop) => VersionProbe.ProbeAsync(selected, stop, tunnelPort), version, optional);
            }
            if (context.Token == null && context.Certificate == null)
                throw new ToolUnavailableException("This context has no credentials. Choose a context with a token or client certificate.");
            using var helm = query.IsHelm ? open(true) : null;
            if (helm != null) version = await InstalledTools.VersionAsync(helm, true, run, execute, token);
            token.ThrowIfCancellationRequested();
            await using var proxy = tunnelPort.HasValue
                ? new KubectlRoute(new Uri(context.Server), $"127.0.0.1:{tunnelPort.Value}", token) : null;
            run.Write(context, query.Namespace, proxy?.Url);
            progress.Report($"Querying {context.Name} with {(query.IsHelm ? "Helm" : "kubectl")} {version}…");
            return await execute(StartInfo(VerifiedExecutable.LaunchPath(helm ?? kubectl), run, args), token);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            throw new ToolUnavailableException();
        }
    }

    internal static ProcessStartInfo StartInfo(string executable, OperationFolder run, string[] args, bool includeConfig = true)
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
        if (includeConfig)
        {
            info.ArgumentList.Add("--kubeconfig");
            info.ArgumentList.Add(run.Config);
        }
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
