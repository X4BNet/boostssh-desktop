namespace BoostSSH.Transport;

/// <summary>Settings for one connection. PrivateKey contains a PEM or OpenSSH private key, not a file name.</summary>
public sealed class SshOptions(string host, int port, string username)
{
    public string Host { get; } = host;
    public int Port { get; } = port;
    public string Username { get; } = username;
    public int Columns { get; init; } = 80;
    public int Rows { get; init; } = 24;
    public string TerminalType { get; init; } = "xterm-256color";
    public string? PrivateKeyPath { get; init; }
    public string? PrivateKey { get; init; }
    /// <summary>One private, broker-authorized login. Never used as a forwarded agent.</summary>
    public IForwardedAgent? LoginAgent { get; init; }
    /// <summary>Explicit destination terminal only. Jumps and Mosh bootstrap never request this service.</summary>
    public IForwardedAgent? ForwardedAgent { get; init; }
    public bool Compression { get; init; }
    public bool RequirePostQuantum { get; init; }
    /// <summary>Ordered from the local PC to the destination. Each hop has independent host trust and credentials.</summary>
    public IReadOnlyList<SshJump> JumpHosts { get; init; } = [];
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        ValidateText(Host, nameof(Host));
        if (Host.Contains('@')) throw new ArgumentException("Enter the username separately.", nameof(Host));
        ValidateText(Username, nameof(Username));
        ValidateText(TerminalType, nameof(TerminalType));
        ArgumentOutOfRangeException.ThrowIfLessThan(Port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Port, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Timeout, TimeSpan.FromHours(1));
        if ((PrivateKeyPath is not null && PrivateKey is not null) ||
            (LoginAgent is not null && (PrivateKeyPath is not null || PrivateKey is not null)))
            throw new ArgumentException("Specify one of key data, a key file or a login agent.");
        if (!OperatingSystem.IsWindows() && ForwardedAgent != null)
            throw new PlatformNotSupportedException("Forwarding requires the bundled Windows libssh build.");
        ValidateSize(Columns, Rows);
    }

    internal static void ValidateSize(int columns, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, 65535);
    }

    internal static void ValidateText(string text, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text, name);
        if (text.Contains('\0')) throw new ArgumentException("NUL is not allowed.", name);
    }
}

public sealed record SshJump(SshOptions Options, ISshPrompts Prompts);

/// <summary>Bound to an individual authorization. Packets exclude the four-byte size prefix.
/// Ownership of the reply transfers to the transport. Both arrays are cleared after use.</summary>
public interface IForwardedAgent
{
    Task<byte[]> ReplyAsync(byte[] packet, CancellationToken token);
}

public sealed record SshHostKey(string Host, int Port, string Algorithm, string Fingerprint, string Base64);
public enum HostKeyDecision { Cancel, Once, Save }

// Stable numeric values cross the worker pipe. Never send a server banner,
// hostname, authentication prompt or native error as a progress message.
public enum SshConnectionPhase
{
    Connecting = 1, VerifyingHost = 2, Authenticating = 3, Authenticated = 4,
    PasswordRejected = 5, AuthenticationUnavailable = 6
}

/// <summary>The caller checks existing trust, rejects changed keys and persists a Save decision before returning.
/// All prompts are invoked without a UI synchronization context. A null answer cancels authentication.</summary>
public interface ISshPrompts
{
    ValueTask ReportPhaseAsync(SshConnectionPhase phase, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    Task<HostKeyDecision> VerifyHostKeyAsync(SshHostKey key, CancellationToken cancellationToken);
    Task<string?> GetPasswordAsync(CancellationToken cancellationToken);
    Task<string?> GetKeyPassphraseAsync(string path, CancellationToken cancellationToken);

    Task<string?> GetChallengeAsync(string name, string instruction, string prompt, bool echo,
        CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}
