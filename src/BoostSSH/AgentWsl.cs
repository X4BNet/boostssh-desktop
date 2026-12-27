using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

internal static class AgentWsl
{
    // Windows keeps each MSIX update under a new package full name. Publish
    // only its version to previously exported helpers. Never accept a path
    // from the marker or search the user's PATH for a relay.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint length, [Out] char[] name);

    internal static Version? PackageVersion()
    {
        if (Paths.PackageFamilyName is not string family) return null;
        var name = new char[256];
        uint length = (uint)name.Length;
        if (GetCurrentPackageFullName(ref length, name) != 0)
            throw new IOException("Cannot identify the BoostSSH package.");
        return PackageVersion(Environment.ProcessPath!, family, new string(name, 0, (int)length - 1));
    }

    internal static Version PackageVersion(string executable, string family, string fullName)
    {
        // Only the version component of the verified installation directory
        // may change. Moving the app to a different drive requires a new export.
        var fields = fullName.Split('_');
        if (fields.Length != 5 || !string.Equals($"{fields[0]}_{fields[4]}", family, StringComparison.OrdinalIgnoreCase)
            || !Version.TryParse(fields[1], out var version) || version.Revision < 0 || version.ToString() != fields[1]
            || !string.Equals(Path.GetFileName(Path.GetDirectoryName(executable)), fullName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(executable), "BoostSSH.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The installed BoostSSH package does not match the relay.");
        return version;
    }

    internal static void PublishVersion(string directory, Version? version)
    {
        if (version == null) return;
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, "wsl-version");
        var temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, version.ToString(), Encoding.ASCII);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static string Install(string directory)
    {
        // Only write the embedded helper on explicit request. Do not edit the user's
        // Linux startup files or shell configuration. A fresh directory avoids collisions.
        string root = Path.Combine(Path.GetFullPath(directory), "wsl-" + Guid.NewGuid().ToString("N"));
        if (root.Any(char.IsControl)) throw new IOException("Invalid helper directory.");
        Directory.CreateDirectory(root);
        using var resource = typeof(AgentWsl).Assembly.GetManifestResourceStream("BoostSSH.Agent.Wsl")
            ?? throw new IOException("Missing WSL helper.");
        using var source = new StreamReader(resource);
        string path = Path.Combine(root, "boostssh-agent.py");
        string script = source.ReadToEnd().Replace("\r\n", "\n")
            .Replace("__BOOSTSSH_PROFILE__", Paths.ProfileId)
            .Replace("__BOOSTSSH_MSIX__", Paths.IsPackaged ? "1" : "0")
            .Replace("__BOOSTSSH_EXECUTABLE__", Convert.ToBase64String(Encoding.UTF8.GetBytes(Environment.ProcessPath!)));
        File.WriteAllText(path, script);
        string quoted = "'" + path.Replace("'", "'\"'\"'") + "'";
        return "export SSH_AUTH_SOCK=\"$(/usr/bin/python3 -I -B \"$(/usr/bin/wslpath -u " + quoted + ")\" \"$$\")\"";
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int id);

    private static void RequireBrokerImage(int pid)
    {
        using var process = Process.GetProcessById(pid);
        if (!string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
    }

    internal static async Task<string> ReadInfo(Stream stream, int pid, CancellationToken token)
    {
        RequireBrokerImage(pid);
        var frame = await AgentEndpoint.Read(stream, 2048, token);
        // Advisory display only. No terminal escapes, line breaks or bidi overrides.
        return string.Concat(Encoding.UTF8.GetString(frame).Take(320)
            .Select(c => c is >= ' ' and <= '~' ? c : '?'));
    }

    internal static async Task<int> RelayAsync()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        return await RelayAsync(input, output);
    }

    internal static async Task<int> RelayAsync(Stream input, Stream output)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        try
        {
            // WSL interop may not inherit BOOSTSSH_DATA_DIR. Route only to a
            // well-formed profile's WSL endpoint in this same logon session.
            string id = Encoding.ASCII.GetString(await AgentEndpoint.Read(input, 16, CancellationToken.None));
            if (id.Length != 16 || !id.All(char.IsAsciiHexDigit)) return 1;
            using var server = new NamedPipeClientStream(".", AgentEndpoint.PipeName(true, id),
                PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                TokenImpersonationLevel.Identification);
            await server.ConnectAsync(3000);
            if (!GetNamedPipeServerProcessId(server.SafePipeHandle, out var pid)) return 1;
            RequireBrokerImage(pid);
            await Relay(input, output, server, CancellationToken.None);
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception) { return 1; }
        return 0;
    }

    internal static async Task Relay(Stream input, Stream output, Stream server, CancellationToken token)
    {
        var display = await AgentEndpoint.Read(input, 2048, token);
        await AgentEndpoint.Write(server, display, token);
        while (!token.IsCancellationRequested)
        {
            var request = await AgentEndpoint.Read(input, AgentCodec.Limit, token);
            byte[]? response = null;
            try
            {
                await AgentEndpoint.Write(server, request, token);
                response = await AgentEndpoint.Read(server, AgentCodec.Limit, token);
                await AgentEndpoint.Write(output, response, token);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(request);
                if (response != null) CryptographicOperations.ZeroMemory(response);
            }
        }
    }
}
