using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BoostSSH.Sync;

namespace BoostSSH.Kubernetes;

internal static partial class PortableProfile
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Secrets(string? Token = null, string? Certificate = null, string? Key = null,
        string? KeyPassphrase = null, KubernetesConfiguration.Context[]? Contexts = null)
    {
        public override string ToString() => "Protected";
    }

    private static byte[] Binding(Guid id) => Encoding.UTF8.GetBytes($"{ProtectedCluster.Domain}:{id:D}:credentials.v2");

    // Existing Android PassphraseSecretCipher envelope. The password only wraps
    // a fresh random key. Each ciphertext is authenticated for this profile ID.
    internal static KubernetesConfiguration.Context Seal(LocalProfile profile, byte[] key, JsonElement wrapped)
    {
        var selected = Encode(profile.Selected);
        var clear = Wire.Encode(new Secrets(selected.Token, selected.Certificate, selected.Key, selected.KeyPassphrase,
            profile.Config.Contexts.Length > 1 ? Others(profile) : null));
        try
        {
            var packed = new byte[12 + clear.Length + 16];
            var nonce = packed.AsSpan(0, 12);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, clear, packed.AsSpan(12, clear.Length), packed.AsSpan(12 + clear.Length), Binding(profile.Id));
            return new(profile.Context, profile.Namespace, selected with
            {
                Token = null, Certificate = null, Key = null, KeyPassphrase = null,
                PassphraseProtection = new(2, wrapped, "pp1:" + Convert.ToBase64String(packed))
            });
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    internal static KubeConfig Open(Guid id, KubernetesConfiguration.Context selected, byte[] key)
    {
        var config = selected.Configuration;
        var packed = config.PassphraseProtection!.Packet();
        var clear = new byte[packed.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(packed.AsSpan(0, 12), packed.AsSpan(12, clear.Length), packed.AsSpan(12 + clear.Length),
                clear, Binding(id));
            var secrets = Wire.Decode<Secrets>(clear);
            var plain = config with
            {
                Token = secrets.Token, Certificate = secrets.Certificate, Key = secrets.Key,
                KeyPassphrase = secrets.KeyPassphrase, PassphraseProtection = null
            };
            plain.Validate();
            var entries = new List<ClusterContext> { Decode(selected with { Configuration = plain }) };
            HashSet<string> names = [selected.Name];
            foreach (var other in secrets.Contexts ?? [])
            {
                if (!names.Add(other.Name) || other.Configuration.PassphraseProtection != null) throw Wire.Invalid();
                other.Configuration.Validate();
                entries.Add(Decode(other));
            }
            return new(entries.ToArray(), selected.Name);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
