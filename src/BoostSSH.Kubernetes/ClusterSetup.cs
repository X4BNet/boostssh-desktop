using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace BoostSSH.Kubernetes;

internal sealed partial record ClusterContext
{
    public bool Protected { get; init; }
    internal string AuthStatus
    {
        get
        {
            string status = (Protected ? "Passphrase protected" : Oidc != null ? "OpenID Connect" : Token != null ? "Bearer token" : Certificate != null ?
                "Client certificate" : "No credentials. Add a token, certificate or OpenID Connect in Set up…");
            if (ExpiresAt is { } expiry)
                status += (expiry <= DateTimeOffset.UtcNow ? " expired " : " expires ") + expiry.ToLocalTime().ToString("g");
            if (Insecure) status += " · Warning — TLS certificate verification is off";
            return status;
        }
    }

    // Only a display and refresh hint. Never rely on a decoded token for access decisions.
    internal DateTimeOffset? ExpiresAt
    {
        get
        {
            try
            {
                if (Certificate != null)
                {
                    using var certificate = X509Certificate2.CreateFromPem(Encoding.UTF8.GetString(Convert.FromBase64String(Certificate)));
                    return certificate.NotAfter;
                }
                if (Token is not { Length: <= 65536 }) return null;
                var parts = Token.Split('.', 4);
                if (parts.Length != 3) return null;
                string data = parts[1].Replace('-', '+').Replace('_', '/');
                using var claims = JsonDocument.Parse(Convert.FromBase64String(data.PadRight((data.Length + 3) / 4 * 4, '=')));
                if (claims.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out long seconds))
                    return DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
            catch (Exception e) when (e is CryptographicException or ArgumentException or JsonException or
                FormatException or InvalidOperationException) { }
            return null;
        }
    }
}

// The editor can only submit newly supplied credentials. No saved profile's credentials
// or refresh grant can be requested over the editor channel.
internal sealed record ClusterSetup(ClusterContext Context, Guid? Replace = null, string? KeyPassword = null,
    string? Passphrase = null, bool AllowUnverified = false, Guid Generation = default)
{
    public override string ToString() => Context.Name;

    internal ClusterContext Validate()
    {
        if (string.IsNullOrWhiteSpace(Context.Name) || Context.Name.Any(char.IsControl) || Context.Name.Length > 512)
            throw new InvalidDataException("Enter a context name.");
        if (Context.Insecure && (!AllowUnverified || Context.Authority != null || Context.TlsName != null ||
            Context.Oidc != null || Replace != null))
            throw new InvalidDataException("Use verified TLS for this connection.");
        if (Context.Oidc != null)
        {
            if (Context.Token != null || Context.Certificate != null || Context.Oidc.Refresh != null)
                throw new InvalidDataException("OpenID Connect requires browser sign-in.");
            Context.Oidc.Validate();
        }
        if (Context.Key != null && Context.Certificate == null)
            throw new InvalidDataException("Supply both client certificate and key.");
        string ns = Query.Identifier(Context.Namespace);
        // Apply the same allowlist and canonicalisation as the strict import path. An
        // insecure exception is only possible on explicit new manual setup.
        byte[] bytes = (Context with { Insecure = false }).ForClient(ns);
        ClusterContext selected;
        try
        {
            selected = KubeConfig.Parse(Encoding.UTF8.GetString(bytes)).Contexts.Single() with
                { Name = Context.Name, Insecure = Context.Insecure, Oidc = Context.Oidc };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (selected.Authority != null)
        {
            var roots = new X509Certificate2Collection();
            try
            {
                roots.ImportFromPem(Decode(selected.Authority));
                if (roots.Count == 0) throw new InvalidDataException("Choose a PEM CA certificate.");
            }
            finally { foreach (var item in roots) item.Dispose(); }
        }
        if (selected.Certificate != null)
        {
            try
            {
                var pem = Decode(selected.Key!);
                using var certificate = pem.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal)
                    ? X509Certificate2.CreateFromEncryptedPem(Decode(selected.Certificate), pem, KeyPassword ?? "")
                    : X509Certificate2.CreateFromPem(Decode(selected.Certificate), pem);
                using AsymmetricAlgorithm? key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey()
                    ?? certificate.GetECDsaPrivateKey();
                if (key == null) throw new InvalidDataException("Choose an RSA or ECDSA client key.");
                byte[] unencrypted = Encoding.UTF8.GetBytes(key.ExportPkcs8PrivateKeyPem());
                try { selected = selected with { Key = Convert.ToBase64String(unencrypted), EncryptedKey = false }; }
                finally { CryptographicOperations.ZeroMemory(unencrypted); }
            }
            catch (Exception e) when (e is CryptographicException or ArgumentException)
            {
                throw new InvalidDataException("Check the client certificate, PEM key and private key passphrase.");
            }
        }
        return selected;
    }

    private static string Decode(string pem) => Encoding.UTF8.GetString(Convert.FromBase64String(pem));
}
