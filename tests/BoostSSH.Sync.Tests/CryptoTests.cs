using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Sync.Tests;

public class CryptoTests
{
    private static string Id() => Guid.NewGuid().ToString();

    [Fact]
    public void TranscriptRootIsBoundToItsDeviceAndPassphrase()
    {
        string device = Id();
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] wrapped = LocalBackup.WrapKey(key, "fixture-π", device);
        Assert.Equal(key, LocalBackup.UnwrapKey(wrapped, "fixture-π", device));
        Assert.Throws<InvalidDataException>(() => LocalBackup.UnwrapKey(wrapped, "fixture-π", Id()));
        Assert.ThrowsAny<CryptographicException>(() => LocalBackup.UnwrapKey(wrapped, "incorrect", device));
        Assert.Throws<InvalidDataException>(() => LocalBackup.WrapKey(new byte[16], "fixture-π", device));
        Assert.Throws<InvalidDataException>(() => LocalBackup.UnwrapKey(new byte[65537], "fixture-π", device));
        var malformed = System.Text.Json.Nodes.JsonNode.Parse(wrapped)!;
        malformed["cipher"]!["ciphertext"] = "AA";
        Assert.Throws<InvalidDataException>(() =>
            LocalBackup.UnwrapKey(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(malformed), "fixture-π", device));
    }

    [Fact]
    public void RecoverySecretRequiresValidLengthPrefixEncodingAndChecksum()
    {
        var secret = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var code = VaultCrypto.RecoveryCode(secret);
        Assert.Equal(77, code.Length);
        Assert.Equal(secret, VaultCrypto.RecoverySecret(" \r" + code.ToLowerInvariant() + "\n"));
        Assert.Throws<InvalidDataException>(() => VaultCrypto.RecoveryCode(new byte[31]));
        foreach (var invalid in new[] { code[..^1], code + '0', "BXR1-" + code[5..], code[..^1] + "!", code[..5] + "FF" + code[7..] })
            Assert.Throws<FormatException>(() => VaultCrypto.RecoverySecret(invalid));
    }

    [Fact]
    public void BindsEveryEnvelopeFieldAndEnforcesFormatLimits()
    {
        var root = RandomNumberGenerator.GetBytes(32);
        var vault = Id();
        var device = Id();
        var clear = Encoding.UTF8.GetBytes("fixture 😀");
        var e = VaultCrypto.Encrypt(clear, root, "snapshot", vault, 1, device, 2);
        Assert.Equal(clear, VaultCrypto.Decrypt(e, root, "snapshot", vault, 1));
        Assert.NotEqual(e.SnapshotId, VaultCrypto.Encrypt(clear, root, "snapshot", vault, 1, device, 2).SnapshotId);
        foreach (var tampered in new[]
        {
            e with { Sequence = 3 }, e with { InstallationId = Id() }, e with { SnapshotId = Id() },
            e with { Nonce = Convert.ToBase64String(new byte[12]) }, e with { Salt = Convert.ToBase64String(new byte[16]) }
        })
            Assert.ThrowsAny<CryptographicException>(() => VaultCrypto.Decrypt(tampered, root, "snapshot", vault, 1));
        foreach (var invalid in new[]
        {
            e with { FormatVersion = 4 }, e with { Purpose = "future" }, e with { Epoch = 0 },
            e with { Sequence = -1 }, e with { InstallationId = "invalid" }, e with { VaultId = "not-guid" },
            e with { SnapshotId = "invalid" }, e with { Purpose = "key-wrap" }, e with { Epoch = 2 },
            e with { VaultId = Id() }, e with { Nonce = "" }, e with { Salt = "" },
            e with { Salt = Convert.ToBase64String(new byte[17]) },
            e with { Nonce = Convert.ToBase64String(new byte[11]) }, e with { Ciphertext = "" },
            e with { Ciphertext = new string('A', VaultCrypto.MaxEnvelope + 1) },
            e with { Ciphertext = new string('A', VaultCrypto.MaxEnvelope) }
        })
            Assert.Throws<InvalidDataException>(() => VaultCrypto.Decrypt(invalid, root, "snapshot", vault, 1));
        Assert.Throws<InvalidDataException>(() => VaultCrypto.Decrypt(e, new byte[16], "snapshot", vault, 1));
        Assert.Throws<InvalidDataException>(() => VaultCrypto.Encrypt(new byte[VaultCrypto.MaxClear + 1],
            root, "snapshot", vault, 1, device, 1));
    }

    [Fact]
    public void RejectsMalformedOrPartialStateBeforeUse()
    {
        foreach (var payload in new[] { "{}", "null", "{", "{\"version\":1}" })
            Assert.Throws<InvalidDataException>(() => SyncState.Import(Encoding.UTF8.GetBytes(payload)));
        var data = SyncState.CreateLocal().Data;
        data.Root = new byte[8];
        Assert.Throws<InvalidDataException>(() => SyncState.Import(Wire.Encode(data)));
        data.Root = new byte[32];
        Assert.Throws<InvalidDataException>(() => SyncState.Import(Wire.Encode(data)));
        data.Epoch = 1;
        Assert.Throws<InvalidDataException>(() => SyncState.Import(Wire.Encode(data)));
    }
}
