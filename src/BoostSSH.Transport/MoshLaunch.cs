using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

/// <summary>One Mosh client launch. Keep this alive until the child has started.</summary>
public sealed class MoshLaunch : IDisposable
{
    private readonly FileStream image;
    private readonly char[] key;
    private bool disposed;
    public string Executable => image.Name;
    public string Arguments { get; }
    public string RemoteEndpoint { get; }
    public SshConnectionInfo? Bootstrap { get; internal set; }

    private MoshLaunch(FileStream image, IPAddress host, ushort port, ReadOnlySpan<byte> token)
    {
        this.image = image;
        Arguments = FormattableString.Invariant($"{host} {port}");
        RemoteEndpoint = new IPEndPoint(host, port).ToString();
        key = new char[token.Length];
        Encoding.ASCII.GetChars(token, key);
    }

    internal static FileStream OpenHelper()
    {
        // Linux receives updates from the system package manager. Never resolve
        // through the caller's PATH or load a helper from the profile directory.
        if (OperatingSystem.IsLinux())
            return File.OpenRead("/usr/bin/mosh-client");

        string pin = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "6FF9D8DF2916E1B34D2F68411BCE03454A54ECA8F1A011BBB2ECA6653FCE39F8",
            Architecture.Arm64 => "232A478FEF04486CFED17FE87B45A6579CF12675C06A9EC25A645F3C923A9952",
            _ => throw new PlatformNotSupportedException("Unsupported Mosh client architecture.")
        };
        // The extracted NativeAOT worker and the managed test host both run
        // from the directory containing the verified Mosh helper.
        return VerifyImage(Path.Combine(AppContext.BaseDirectory, "mosh-client.exe"), pin);
    }

    internal static FileStream VerifyImage(string path, string pin)
    {
        var image = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(image)) != pin)
                throw new InvalidDataException("Bundled Mosh client failed verification.");
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal static MoshLaunch Parse(FileStream image, IPAddress host, ReadOnlySpan<byte> reply)
    {
        ReadOnlySpan<byte> prefix = "MOSH CONNECT "u8;
        foreach (var range in reply.SplitAny("\r\n"u8))
        {
            var line = reply[range];
            if (!line.StartsWith(prefix)) continue;
            var values = line[prefix.Length..];
            int delimiter = values.IndexOf((byte)' ');
            if (delimiter is < 1 or > 5 ||
                !ushort.TryParse(values[..delimiter], NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) ||
                port == 0)
                throw new InvalidDataException("Invalid Mosh UDP port.");
            var token = values[(delimiter + 1)..];
            if (token.Length != 22 || token.ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/"u8))
                throw new InvalidDataException("Invalid Mosh connection token.");
            return new MoshLaunch(image, host, port, token);
        }
        throw new InvalidDataException("Mosh server did not return a connection token.");
    }

    /// <summary>Child-only, NUL-separated environment. Clear the array immediately after launch.</summary>
    public char[] CreateEnvironmentBlock()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string prefix = "LANG=C.UTF-8\0MOSH_KEY=";
        string suffix = "\0TERM=xterm-256color\0\0";
        if (OperatingSystem.IsWindows())
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            prefix = "LANG=en_US.UTF-8\0MOSH_KEY=";
            suffix = $"\0SystemRoot={windows}\0TERM=xterm-256color\0WINDIR={windows}\0\0";
        }
        char[] environment = new char[prefix.Length + key.Length + suffix.Length];
        prefix.CopyTo(environment);
        key.CopyTo(environment, prefix.Length);
        suffix.CopyTo(environment.AsSpan(prefix.Length + key.Length));
        return environment;
    }

    public void Dispose()
    {
        disposed = true;
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(key.AsSpan()));
        image.Dispose();
    }
}

public sealed partial class SshShell
{
    private const string DefaultMoshServer = "mosh-server new -s -l LANG=en_US.UTF-8";

    public static Task<MoshLaunch> BootstrapMoshAsync(SshOptions options, ISshPrompts prompts,
        CancellationToken cancellationToken = default, string? command = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(prompts);
        options.Validate();
        if (!string.IsNullOrWhiteSpace(command) && command != DefaultMoshServer)
            throw new NotSupportedException("Only the default Mosh server command is supported.");
        if (options.JumpHosts.Count != 0 && !IPAddress.TryParse(options.Host, out _))
            throw new NotSupportedException("Mosh over a jump host requires a directly reachable destination IP for UDP.");

        return Task.Run(async () =>
        {
            var image = MoshLaunch.OpenHelper();
            byte[] output = new byte[65536];
            try
            {
                await using var shell = await ConnectRouteAsync(options, prompts, cancellationToken);
                using var channel = new Channel(shell);
                await shell.RequestAsync(() => ssh_channel_open_session(channel.Handle), "Open Mosh channel", cancellationToken);
                await shell.RequestAsync(() => ssh_channel_request_exec(channel.Handle, DefaultMoshServer),
                    "Start Mosh server", cancellationToken);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(options.Timeout);
                int offset = 0;
                while (offset < output.Length)
                {
                    int count;
                    try { count = await channel.ReadAsync(output.AsMemory(offset), deadline.Token); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException("Mosh server response timed out.");
                    }
                    if (count == 0)
                    {
                        var host = shell.upstream is null ? shell.address : IPAddress.Parse(options.Host);
                        var launch = MoshLaunch.Parse(image, host, output.AsSpan(0, offset));
                        launch.Bootstrap = shell.GetConnectionInfo();
                        return launch;
                    }
                    offset += count;
                }
                throw new InvalidDataException("Mosh server response was too large.");
            }
            catch
            {
                image.Dispose();
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(output);
            }
        }, cancellationToken);
    }
}
