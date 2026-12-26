using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BoostSSH.Sync;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Renci.SshNet;

namespace BoostSSH.Tests;

public sealed class AgentCodecTests
{
    private static readonly Lazy<string> Sample = new(() =>
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportRSAPrivateKeyPem();
    });

    internal static SyncedIdentity Identity => new("01", "Agent ♦", "test", "private-password", Sample.Value);
    private static readonly byte[] Payload = "Disposable signature verification"u8.ToArray();

    internal static byte[] Request(byte[] key, int flags, byte[]? data = null) =>
        [13, ..Field(key), ..Field(data ?? Payload), ..Int(flags)];

    private static byte[] Int(int n)
    {
        var buffer = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, n);
        return buffer;
    }

    private static byte[] Field(byte[] value) => [..Int(value.Length), ..value];

    [Fact]
    public void EmptySelectionOversizeAndUnusableKeysFailClosed()
    {
        var id = Identity;
        Assert.Throws<InvalidOperationException>(() => AgentCodec.Create([], _ => null));
        Assert.Throws<InvalidOperationException>(() => AgentCodec.Create(Enumerable.Repeat(id, 129), _ => id));
        foreach (string material in new[] { "", "bad", "-----BEGIN DSA PRIVATE KEY-----", new string('x', 1024 * 1024 + 1) })
        {
            var invalid = id with { PrivateKey = material };
            var error = Assert.Throws<InvalidOperationException>(() => AgentCodec.Create([invalid], _ => invalid));
            Assert.DoesNotContain(id.Password, error.Message);
        }
        var all = AgentCodec.Create([id with { PrivateKey = "" }, id with { PrivateKey = "unsupported" }, id], _ => id, true);
        Assert.Single(all.Keys);
        Assert.Equal(new byte[] { 12, 0, 0, 0, 0 }, AgentCodec.Create([], _ => null, true).Reply([11]));
        using var rsa = RSA.Create(2048);
        var protectedKey = id with
        {
            Passphrase = "wrong",
            PrivateKey = rsa.ExportEncryptedPkcs8PrivateKeyPem("correct",
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 4096))
        };
        Assert.Throws<InvalidOperationException>(() => AgentCodec.Create([protectedKey], _ => protectedKey, true));
        Assert.Equal(id.Id, Assert.Single(AgentCodec.Create([protectedKey with { Id = "bad" }, id], _ => id, true).Keys).Id);
        VerifyKey(protectedKey with { Passphrase = "correct" }, 4, "rsa-sha2-512");
    }

    [Fact]
    public void RepeatedPublicKeyAliasesRecheckEachIdentity()
    {
        var first = Identity with { Name = "Lab\n🧪", SnippetId = "startup" };
        var second = first with { Id = "02", Name = "Alias" };
        var vault = new Dictionary<string, SyncedIdentity> { [first.Id] = first, [second.Id] = second };
        var codec = AgentCodec.Create(vault.Values, id => vault.GetValueOrDefault(id));
        var key = codec.Keys[0].Blob;
        byte[] sign = Request(key, 2);
        Assert.Equal(("List keys", ""), AgentCodec.Operation([11]));
        Assert.Equal(("Sign", codec.Keys[0].Fingerprint), AgentCodec.Operation(sign));
        Assert.StartsWith("SHA256:", codec.Keys[0].Fingerprint);
        Assert.Equal((byte[])[12, 0, 0, 0, 1, ..Field(key), ..Field("Lab🧪"u8.ToArray())], codec.Reply([11]));
        vault.Remove(first.Id);
        Assert.Equal((byte[])[12, 0, 0, 0, 1, ..Field(key), ..Field("Alias"u8.ToArray())], codec.Reply([11]));
        Assert.Equal(14, codec.Reply(sign)[0]);
        vault[second.Id] = second with { Name = "new revision" };
        Assert.Equal(new byte[] { 12, 0, 0, 0, 0 }, codec.Reply([11]));
        Assert.Equal(new byte[] { 5 }, codec.Reply(sign));
    }

    [Fact]
    public void RevocationDuringSignatureSuppressesResult()
    {
        int calls = 0;
        var identity = Identity;
        var codec = AgentCodec.Create([identity], _ => ++calls == 1 ? identity : null);
        var request = Request(codec.Keys[0].Blob, 4);
        Assert.Equal(new byte[] { 5 }, codec.Reply(request));
        Assert.Equal(2, calls);
        var locked = AgentCodec.Create([identity], _ => throw new InvalidOperationException("locked"));
        Assert.Equal(new byte[] { 5 }, locked.Reply(request));
        Assert.Equal(new byte[] { 5 }, locked.Reply([11]));
        Assert.Equal(new byte[] { 5 }, AgentCodec.Create([identity], _ => identity with { Id = "other" }).Reply(request));
    }

    [Fact]
    public void OnlyExactBoundedListAndSignMessagesAreAccepted()
    {
        var codec = AgentCodec.Create([Identity], _ => Identity);
        var key = codec.Keys[0].Blob;
        Assert.Equal(new byte[] { 28 }, codec.Reply([27, 1]));
        foreach (var malformed in new byte[][]
        {
            [], [17], [18], [19], [20], [22], [23], [24], [11,0], [13], new byte[AgentCodec.Limit + 1],
            [13, ..Int(-1), ..new byte[12]], [13, ..Int(1200), ..new byte[12]], [13, ..Field(key), ..Int(7), ..Int(4)],
            [..Request(key, 4), 1], Request(key, -1), Request(key, 1), Request(key, 8),
            Request([1, 2, 3], 4), Request(key, 0)
        })
            Assert.Equal(new byte[] { 5 }, codec.Reply(malformed));
        Assert.Equal(("", ""), AgentCodec.Operation([17]));
        Assert.Equal(14, codec.Reply(Request(key, 2, []))[0]);
    }

    [Fact]
    public void VerifyAllSigningAlgorithmsAndProviderWireFormats()
    {
        VerifyKey(Identity, 2, "rsa-sha2-256");
        VerifyKey(Identity, 4, "rsa-sha2-512");
        VerifyKey(Identity, 6, "rsa-sha2-512");
        var ed = PrivateKeyInfoFactory.CreatePrivateKeyInfo(new Ed25519PrivateKeyParameters(new SecureRandom()));
        VerifyKey(Identity with { PrivateKey = PemEncoding.WriteString("PRIVATE KEY", ed.GetEncoded()) }, 0, "ssh-ed25519");
        foreach (var (curve, name) in new[]
        {
            (ECCurve.NamedCurves.nistP256, "ecdsa-sha2-nistp256"),
            (ECCurve.NamedCurves.nistP384, "ecdsa-sha2-nistp384"),
            (ECCurve.NamedCurves.nistP521, "ecdsa-sha2-nistp521")
        })
        {
            using var ec = ECDsa.Create(curve);
            VerifyKey(Identity with { PrivateKey = ec.ExportECPrivateKeyPem() }, 0, name);
        }
    }

    [Fact]
    public async Task EncryptedOpenSshKeyMatchesPublicFile()
    {
        // The Windows OpenSSH optional feature may be absent.
        var tool = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, @"OpenSSH\ssh-keygen.exe") : "/usr/bin/ssh-keygen";
        if (!File.Exists(tool)) return;
        var temp = Directory.CreateTempSubdirectory("BoostSSH-generated-key-");
        try
        {
            string key = Path.Combine(temp.FullName, "fixture");
            var info = new ProcessStartInfo(tool)
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "-q", "-t", "ed25519", "-a", "4", "-C", "synthetic", "-N", "temporary", "-f", key }
            };
            using var generate = Process.Start(info)!;
            await generate.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, generate.ExitCode);
            var identity = Identity with { PrivateKey = File.ReadAllText(key), Passphrase = "temporary" };
            var blob = VerifyKey(identity, 0, "ssh-ed25519");
            Assert.Equal(Convert.ToBase64String(blob), File.ReadAllText(key + ".pub").Split(' ')[1]);
        }
        finally { temp.Delete(true); }
    }

    private static byte[] VerifyKey(SyncedIdentity identity, int flag, string algorithm)
    {
        var codec = AgentCodec.Create([identity], _ => identity);
        byte[] key = codec.Keys[0].Blob;
        if (flag == 0) Assert.Equal(new byte[] { 5 }, codec.Reply(Request(key, 2)));
        var reply = codec.Reply(Request(key, flag));
        Assert.Equal(14, reply[0]);
        Assert.Equal(reply.Length - 5, BinaryPrimitives.ReadInt32BigEndian(reply.AsSpan(1)));
        int length = BinaryPrimitives.ReadInt32BigEndian(reply.AsSpan(5));
        Assert.Equal(algorithm, Encoding.ASCII.GetString(reply, 9, length));
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(identity.PrivateKey));
        using var input = new PrivateKeyFile(source, identity.Passphrase);
        var verifier = input.HostKeyAlgorithms.Single(x => x.Name == algorithm);
        Assert.Equal(verifier.Data, key);
        Assert.True(verifier.VerifySignature(Payload, reply[5..]));
        return key;
    }
}
