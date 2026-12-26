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
