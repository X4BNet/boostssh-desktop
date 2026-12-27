using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

/// <summary>Public negotiated parameters only. Never contains authentication material.</summary>
public sealed record SshConnectionInfo(string KeyExchange, string CipherIn, string CipherOut,
    string MacIn, string MacOut, string ServerVersion)
{
    public bool? PostQuantum => string.IsNullOrEmpty(KeyExchange) ? null : IsPostQuantum(KeyExchange);

    public static bool IsPostQuantum(string algorithm) => algorithm is
        "mlkem768x25519-sha256" or "mlkem768nistp256-sha256" or "mlkem1024nistp384-sha384" or
        "sntrup761x25519-sha512" or "sntrup761x25519-sha512@openssh.com";
}

public sealed partial class SshShell
{
    private SshConnectionInfo? connectionInfo;

    public SshConnectionInfo? GetConnectionInfo()
    {
        lock (gate)
        {
            if (session == 0) return connectionInfo;
            return connectionInfo = new(Text(ssh_get_kex_algo(session)), Text(ssh_get_cipher_in(session)),
                Text(ssh_get_cipher_out(session)), Text(ssh_get_hmac_in(session)),
                Text(ssh_get_hmac_out(session)), Text(ssh_get_serverbanner(session)));
        }
    }
}
