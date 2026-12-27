using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace BoostSSH;

internal static class CodexInstaller
{
    private const string Name = "boostssh";
    private const string Conflict = "A different server named boostssh is already configured. Review it in Codex before installing.";
    private const string CheckFailed = "Could not verify the Codex configuration. Check the Codex CLI and try again.";

    // Use the native CLI, including the platform binary distributed inside the
    // Windows npm package. Never interpolate a path into cmd.exe or a shell.
    internal static string? FindCli(string? searchPath, bool windows)
    {
        string? fallback = null;
        foreach (string segment in (searchPath ?? "").Split(Path.PathSeparator))
        {
            string directory = segment.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, windows ? "codex.exe" : "codex");
            if (File.Exists(candidate)) return candidate;
            if (!windows || fallback != null || !File.Exists(Path.Combine(directory, "codex.cmd"))) continue;
            var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
            var vendor = Path.Combine(directory, "node_modules", "@openai", "codex", "node_modules", "@openai",
                arm ? "codex-win32-arm64" : "codex-win32-x64", "vendor");
            var target = Path.Combine(vendor, (arm ? "aarch64" : "x86_64") + "-pc-windows-msvc");
            // npm moved the executable from codex/ to bin/. Prefer the current layout.
            fallback = new[] { "bin", "codex" }.Select(folder => Path.Combine(target, folder, "codex.exe"))
                .FirstOrDefault(File.Exists);
        }
        return fallback;
    }

    internal static async Task<string> Install(string cli, string launcher, string profile, CancellationToken token,
        Func<ProcessStartInfo, CancellationToken, Task<string>>? run = null)
    {
        if (!Path.IsPathFullyQualified(launcher) || !Path.IsPathFullyQualified(cli))
            throw new ArgumentException("Choose an absolute executable path.");
        if (!Path.IsPathFullyQualified(profile)) throw new ArgumentException("Choose an absolute BoostSSH profile path.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        Task<string> Invoke(params string[] args)
        {
            var info = new ProcessStartInfo(cli)
            {
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            return (run ?? Run)(info, timeout.Token);
        }

        async Task<bool> Registered()
        {
            using var listing = JsonDocument.Parse(await Invoke("mcp", "list", "--json"));
            foreach (var entry in listing.RootElement.EnumerateArray())
            {
                if (entry.GetProperty("name").GetString() != Name) continue;
                var transport = entry.GetProperty("transport");
                var environment = transport.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object &&
                    env.TryGetProperty("BOOSTSSH_DATA_DIR", out var folder) ? folder.GetString() : null;
                if (transport.GetProperty("type").GetString() != "stdio" ||
                    transport.GetProperty("command").GetString() != launcher ||
                    transport.GetProperty("args").EnumerateArray().Select(x => x.GetString()).ToArray() is not ["--mcp"] ||
                    profile != environment)
                    throw new InvalidOperationException(Conflict);
                if (!entry.GetProperty("enabled").GetBoolean())
                    throw new InvalidOperationException("BoostSSH is already registered. Enable it in Codex.");
                return true;
            }
            return false;
        }

        try
        {
            if (await Registered()) return "BoostSSH is already installed in Codex.";
            // A client launched from a packaged IDE can inherit that IDE's package identity.
            // Point this registration at the portable app's own absolute profile directory.
            await Invoke("mcp", "add", Name, "--env", "BOOSTSSH_DATA_DIR=" + profile, "--", launcher, "--mcp");
            if (!await Registered()) throw new InvalidOperationException(CheckFailed);
            return "Installed in Codex. Save your settings and restart Codex to connect.";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Codex did not respond. Check the CLI and try again.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException)
        {
            throw new InvalidOperationException(CheckFailed);
        }
    }

    internal static async Task<string> Run(ProcessStartInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(info) ?? throw new IOException(CheckFailed);
        child.StandardInput.Close();
        void Stop()
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // Process exited between the check and kill.
        }
        using var stop = token.Register(Stop);
        try
        {
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var output = new StringBuilder();
            var buffer = new char[4096];
            int count;
            while ((count = await child.StandardOutput.ReadAsync(buffer.AsMemory(), token)) > 0)
            {
                if (output.Length + count > 1024 * 1024) throw new IOException(CheckFailed);
                output.Append(buffer, 0, count);
            }
            await child.WaitForExitAsync(token);
            await errors;
            token.ThrowIfCancellationRequested();
            if (child.ExitCode != 0) throw new IOException(CheckFailed);
            return output.ToString();
        }
        finally { Stop(); }
    }
}
