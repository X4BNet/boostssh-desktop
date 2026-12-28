using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH.Kubernetes;

// The wire data is Android's allowlisted normalized kubeconfig. Paths, auth
// plugins, executable snippets and local provider state never enter a row.
internal static partial class PortableProfile
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static string? Pem(string? data) => data == null ? null : Utf8.GetString(Convert.FromBase64String(data));
    private static string? Base64(string? data) => string.IsNullOrEmpty(data) ? null : Convert.ToBase64String(Utf8.GetBytes(data));

    internal static ClusterContext WithoutGrant(ClusterContext c) =>
        c.Oidc == null ? c : c with { Token = null, Oidc = c.Oidc with { Refresh = null } };

    private static KubernetesConfiguration Encode(ClusterContext context)
    {
        var c = WithoutGrant(context);
        return new(c.Server, c.Oidc != null ? "oidc" : c.Certificate != null && c.Token == null ? "certificate" : "token",
            c.TlsName, Pem(c.Authority), c.Insecure, c.Token, Pem(c.Certificate), Pem(c.Key), c.KeyPassphrase,
            OidcIssuer: c.Oidc?.Issuer, OidcClient: c.Oidc?.ClientId, OidcScopes: c.Oidc?.Scopes);
    }

    private static KubernetesConfiguration.Context[] Others(LocalProfile profile) =>
        profile.Config.Contexts.Where(x => x.Name != profile.Context)
            .Select(x => new KubernetesConfiguration.Context(x.Name, x.Namespace, Encode(x))).ToArray();

    internal static Dictionary<string, string?> Write(LocalProfile profile)
    {
        var c = profile.Selected;
        var config = profile.Protection == null ? Encode(c) :
            profile.Protection.Portable?.Configuration ?? throw Wire.Invalid();
        var others = profile.Protection == null ? Others(profile) : [];
        var fields = new Dictionary<string, string?>
        {
            ["name"] = profile.Name, ["context"] = profile.Context, ["namespace"] = profile.Namespace,
            ["server"] = c.Server, ["sshConnectionId"] = profile.SshConnectionId ?? "", ["pin"] = profile.Pin,
            ["groupIds"] = JsonSerializer.Serialize(profile.GroupIds.Distinct().Order(StringComparer.Ordinal)),
            ["configuration"] = JsonSerializer.Serialize(config, Wire.Options)
        };
        if (others.Length != 0) fields["contexts"] = JsonSerializer.Serialize(others, Wire.Options);
        return fields;
    }

    private static ClusterContext Decode(KubernetesConfiguration.Context context)
    {
        var c = context.Configuration;
        string ns = Query.Identifier(context.Namespace == "" ? "default" : context.Namespace);
        string name = context.Name;
        var value = new ClusterContext(name, ns, c.Server, Base64(c.Ca), c.Token, Base64(c.Certificate),
            Base64(c.Key)) { TlsName = c.ServerName };
        // Reuse import validation even for a previously trusted vault. Do not
        // turn the wire format into an alternate path around the allowlist.
        var json = value.ForClient(ns);
        try { value = KubeConfig.Parse(Utf8.GetString(json)).Contexts.Single() with { Name = name }; }
        finally { CryptographicOperations.ZeroMemory(json); }

        if (c.Authentication == "oidc")
        {
            var scopes = (c.OidcScopes ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var oidc = new ClusterOidc(c.OidcIssuer!, c.OidcClient!, string.Join(' ', scopes.Prepend("openid").Distinct()));
            oidc.Validate();
            value = value with { Oidc = oidc };
        }
        return value with { Insecure = c.Insecure, Protected = c.PassphraseProtection != null,
            KeyPassphrase = c.KeyPassphrase };
    }

    internal static LocalProfile Read(VaultRow row, string revision)
    {
        try
        {
            var (selected, others, groups) = KubernetesConfiguration.Read(row);
            var context = Decode(selected);
            var config = new KubeConfig([context, .. others.Select(Decode)], context.Name);
            return new(Guid.Parse(row.Id), row.Get("name")!, config, context.Name, context.Namespace, row.Get("pin")!)
            {
                GroupIds = groups, SshConnectionId = row.Get("sshConnectionId") is { Length: > 0 } route ? route : null,
                Generation = Guid.NewGuid(), VaultRevision = revision,
                Protection = selected.Configuration.PassphraseProtection is { } envelope
                    ? new ProtectedCluster(Wire.Encode(envelope.WrappedKey), [], [], []) { Portable = selected } : null
            };
        }
        catch (Exception) { throw new InvalidDataException("The synced Kubernetes profile is invalid. Check its configuration."); }
    }
}
