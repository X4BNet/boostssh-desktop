using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using BoostSSH.Protection;

namespace BoostSSH.Transcripts.Tests;

public sealed class ProfileProtectionTests
{
    private sealed class TestKeyring : IKeyring
    {
        internal readonly ConcurrentDictionary<Guid, byte[]> Entries = new();
        internal bool Locked;

        public void Store(Guid id, ReadOnlySpan<byte> key)
        {
            if (Locked) throw new ProfileKeyException();
            Assert.True(Entries.TryAdd(id, key.ToArray()));
        }

        public void Read(Guid id, Span<byte> key)
        {
            if (Locked || !Entries.TryGetValue(id, out var loaded)) throw new ProfileKeyException();
            loaded.CopyTo(key);
        }
    }

    [Fact]
    public void EnvelopeBindsTheProfileStoreAndRecord()
    {
        using var folder = new Folder();
        using var second = new Folder();
        var service = new TestKeyring();
        using var first = KeyringProtection.Open(folder.Root, "profiles.db", service);
        byte[] input = "synthetic value"u8.ToArray();
        var data = first.Protect(input, "one");
        Assert.NotEqual(data, first.Protect(input, "one"));
        Assert.Equal(-1, data.AsSpan().IndexOf(input));
        Assert.Equal(input, first.Unprotect(data, "one"));
        Assert.Empty(first.Unprotect(first.Protect([], null), null));
        Assert.Throws<CryptographicException>(() => first.Unprotect(data, "two"));
        using var other = KeyringProtection.Open(folder.Root, "transcripts.db", service);
        Assert.Throws<CryptographicException>(() => other.Unprotect(data, "one"));
        using var different = KeyringProtection.Open(second.Root, "profiles.db", service);
        Assert.Throws<CryptographicException>(() => different.Unprotect(data, "one"));
        Assert.Throws<CryptographicException>(() => first.Unprotect([], "one"));
        foreach (int i in new[] { 0, 5, 20, data.Length - 1 })
        {
            var edited = data.ToArray();
            edited[i] ^= 1;
            Assert.Throws<CryptographicException>(() => first.Unprotect(edited, "one"));
        }
    }

    [Fact]
    public void KeyringErrorsNeverReplaceAnExistingKeyOrWriteAPlaintextFallback()
    {
        using var folder = new Folder();
        var service = new TestKeyring { Locked = true };
        string path = Path.Combine(folder.Root, "profiles.db");
        KeyringProtection Open() => KeyringProtection.Open(folder.Root, path, service);
        Assert.Throws<ProfileKeyException>(Open);
        Assert.Equal(0, new FileInfo(Assert.Single(Directory.GetFiles(folder.Root))).Length);
        service.Locked = false;
        using var protector = Open();
        byte[] bytes = protector.Protect("test"u8.ToArray(), null);
        var marker = Assert.Single(Directory.GetFiles(folder.Root, "*.id"));
        var entry = Assert.Single(service.Entries);
        Assert.Equal(entry.Key.ToString("N"), File.ReadAllText(marker));
        service.Locked = true;
        Assert.Throws<ProfileKeyException>(Open);
        service.Locked = false;
        using (var reopened = Open()) Assert.Equal("test"u8.ToArray(), reopened.Unprotect(bytes, null));
        service.Entries.Clear();
        Assert.Throws<ProfileKeyException>(Open);
        File.WriteAllText(marker, new string('x', 32));
        Assert.Throws<ProfileKeyException>(Open);
        File.WriteAllText(marker, "short");
        Assert.Throws<ProfileKeyException>(Open);
        File.Delete(marker);
        File.WriteAllBytes(path, bytes);
        Assert.Throws<ProfileKeyException>(Open);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(service.Entries);
    }

    [Fact]
    public async Task ConcurrentFirstLaunchSharesOneProfileKey()
    {
        using var folder = new Folder();
        var service = new TestKeyring();
        byte[] payload = "worker"u8.ToArray();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            using var worker = KeyringProtection.Open(folder.Root, "transcripts.db", service);
            return worker.Protect(payload, "session");
        }, TestContext.Current.CancellationToken)));
        Assert.Single(service.Entries);
        using var reader = KeyringProtection.Open(folder.Root, "transcripts.db", service);
        Assert.All(results, data => Assert.Equal(payload, reader.Unprotect(data, "session")));
    }

    [Fact]
    public void PlatformAdapterReopensDataWithoutChangingWindowsEntropy()
    {
        using var folder = new Folder();
        string path = Path.Combine(folder.Root, "transcripts.db");
        byte[] data = "value"u8.ToArray();
        const string context = "BoostSSH.Transcripts/test";
        byte[] record;
        using (var writer = ProfileProtection.Open(folder.Root, path)) record = writer.Protect(data, context);
        using var reopened = ProfileProtection.Open(folder.Root, path);
        Assert.Equal(data, reopened.Unprotect(record, context));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(data, ProtectedData.Unprotect(record, Encoding.UTF8.GetBytes(context), DataProtectionScope.CurrentUser));
            var legacy = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            Assert.Equal(data, reopened.Unprotect(legacy));
        }
        else
        {
            var file = Path.Combine(folder.Root, "keyring.id");
            File.WriteAllText(file, Guid.NewGuid().ToString("N"));
            Assert.Throws<ProfileKeyException>(() => ProfileProtection.Open(folder.Root, path));
        }
    }
}
