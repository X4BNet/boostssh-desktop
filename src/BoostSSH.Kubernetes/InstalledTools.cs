using System.Diagnostics;
using System.Text.Json;
using BoostSSH.Protection;

namespace BoostSSH.Kubernetes;

internal enum InstalledTool { Kubectl, Helm }
internal enum ToolFailureReason { NotFound, CannotStart, InvalidClient, TimedOut }
internal sealed record ToolFailure(InstalledTool Tool, ToolFailureReason Reason);

// Only fixed, public diagnostics from this type cross the control pipe.
internal sealed class ToolUnavailableException(string message =
    "This device could not start the Kubernetes tool. Check app permissions and device restrictions.",
    ToolFailure? failure = null) : Exception(message)
{
    internal ToolFailure? Failure { get; } = failure;
}

internal static class InstalledTools
{
    internal static void RequireKubectl()
    {
        using var kubectl = Open();
    }

    internal static async Task VerifyKubectlAsync(string root, CancellationToken token)
    {
        using var kubectl = Open();
        using var folder = new OperationFolder(root);
        try { await VersionAsync(kubectl, false, folder, ClusterActions.Execute, token); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            throw new ToolUnavailableException(failure: new(InstalledTool.Kubectl, ToolFailureReason.CannotStart));
        }
    }

    // Resolve only a fixed tool name in the broker's PATH. Never rely on
    // Windows' implicit current-directory search, PATHEXT, or a shell.
    internal static FileStream Open(bool helm = false) =>
        Open(helm, Environment.GetEnvironmentVariable("PATH"));

    internal static FileStream Open(bool helm, string? path)
    {
        string name = helm ? "helm" : "kubectl";
        string binary = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string workingDirectory = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
        bool unusable = false;
        foreach (string entry in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string dir = OperatingSystem.IsWindows() ? entry.Trim().Trim('"') : entry;
            if (!Path.IsPathFullyQualified(dir) || dir.StartsWith(@"\\", StringComparison.Ordinal) ||
                dir.StartsWith("//", StringComparison.Ordinal)) continue;
            try
            {
                dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                if (string.Equals(dir, workingDirectory, comparison)) continue;
                var candidate = new FileInfo(Path.Combine(dir, binary));
                if (!candidate.Exists) continue;
                if (candidate.Length == 0) { unusable = true; continue; }
                if (OperatingSystem.IsLinux() &&
                    (candidate.UnixFileMode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                { unusable = true; continue; }
                // Keep the same image open through launch. On Linux the
                // executable path is the held file descriptor (see LaunchPath).
                return candidate.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A stale PATH directory should not conceal an installed client.
            }
        }
        throw new ToolUnavailableException(unusable
            ? $"The {name} executable on PATH is empty or cannot be executed. Check its installation and permissions."
            : $"Install {name}, add its folder to PATH, then restart BoostSSH.",
            new(helm ? InstalledTool.Helm : InstalledTool.Kubectl,
                unusable ? ToolFailureReason.CannotStart : ToolFailureReason.NotFound));
    }

    // Check client identity before creating a kubeconfig. Neither command
    // requires server access and the child cannot see the user's HOME.
    internal static async Task<string> VersionAsync(FileStream image, bool helm, OperationFolder folder,
        Func<ProcessStartInfo, CancellationToken, Task<string>> execute, CancellationToken token)
    {
        var info = ClusterActions.StartInfo(VerifiedExecutable.LaunchPath(image), folder,
            helm ? ["version", "--template", "{{.Version}}"] : ["version", "--client", "--output=json"],
            includeConfig: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var output = await execute(info, timeout.Token);
            return ParseVersion(output, helm);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ToolUnavailableException("The Kubernetes client version check timed out. Check the installation on PATH.",
                new(helm ? InstalledTool.Helm : InstalledTool.Kubectl, ToolFailureReason.TimedOut));
        }
        catch (InvalidOperationException)
        {
            throw InvalidClient(helm);
        }
    }

    internal static string ParseVersion(string output, bool helm)
    {
        string? version = output.Trim();
        if (!helm)
        {
            try
            {
                using var document = JsonDocument.Parse(output);
                if (!document.RootElement.TryGetProperty("clientVersion", out var client) ||
                    !client.TryGetProperty("gitVersion", out var git)) throw InvalidClient(false);
                version = git.GetString();
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                throw InvalidClient(false);
            }
        }
        if (version is not { Length: >= 6 and <= 128 } || version[0] != 'v' ||
            !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') ||
            !Version.TryParse(version[1..].Split('-', '+')[0], out var parsed) ||
            parsed.Build < 0 || parsed.Revision >= 0 || (helm ? parsed.Major < 3 : parsed.Major != 1))
            throw InvalidClient(helm);
        return version;
    }

    private static ToolUnavailableException InvalidClient(bool helm) => new(helm
        ? "Cannot identify Helm on PATH. Install Helm 3 or later and restart BoostSSH."
        : "Cannot identify kubectl on PATH. Install the Kubernetes kubectl client and restart BoostSSH.",
        new(helm ? InstalledTool.Helm : InstalledTool.Kubectl, ToolFailureReason.InvalidClient));
}
