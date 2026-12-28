using System.Security.Cryptography;

namespace BoostSSH.Sync.Tests;

public class AndroidInteropTests
{
    private static string EditIcons(SyncState state, string id)
    {
        string icon = SyncState.ConnectionIconKey(id);
        Assert.Equal("database|🇦🇺", state.GetPreference(icon));
        string cluster = SyncState.ConnectionIconKey(id, true);
        string? image = state.GetPreference(cluster);
        Assert.NotNull(image);
        Assert.StartsWith("custom:", image);
        Assert.EndsWith("|⭐", image);
        string encoded = image["custom:".Length..image.IndexOf('|')];
        var png = Convert.FromBase64String(encoded);
        Assert.InRange(png.Length, 33, 24_000);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.Equal(64, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(64, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        state.SetPreference(cluster, "custom:" + encoded + "|🇦🇺");
        state.SetPreference(icon, "cloud|🧪");
        return icon;
    }

    private static void EditClusters(SyncState state)
    {
        var rows = state.KubernetesProfiles().ToList();
        Assert.Equal(2, rows.Count);
        var row = rows.Single(c => c.Row.Get("contexts") != null).Row;
        var (selected, others, _) = KubernetesConfiguration.Read(row);
        Assert.Equal("oidc", selected.Configuration.Authentication);
        Assert.Equal("fixture-only-fallback", Assert.Single(others).Configuration.Token);
        Assert.Equal(Assert.Single(state.Connections).Id, row.Get("sshConnectionId"));
        var locked = rows.Single(c => c.Row.Id != row.Id);
        Assert.NotNull(KubernetesConfiguration.Read(locked.Row).Selected.Configuration.PassphraseProtection);
        state.PutKubernetes(row.Id, new(row.Values) { ["namespace"] = "from-desktop" });
    }

    [Fact]
    public async Task OfflineAndroidRoundTrip()
    {
        string? directory = Environment.GetEnvironmentVariable("BOOSTSSH_INTEROP_DIR");
        var path = Path.Combine(directory == null ? Path.Combine(AppContext.BaseDirectory, "Interop") :
            Path.Combine(directory, "backup"), "AndroidLocal.json");
        await using var input = File.OpenRead(path);
        var state = await LocalBackup.ImportAsync(SyncState.CreateLocal(), input, "fixture-π");
        Assert.Equal("synthetic-π", Assert.Single(state.Identities).Password);
        Assert.Equal("xterm", state.GetPreference("terminal:type"));
        Assert.True(Assert.Single(state.Forwards).AutoStart);
        Assert.Equal("app.test", Assert.Single(state.Connections).Host);
        var icon = EditIcons(state, Assert.Single(state.Connections).Id);
        if (directory != null) EditClusters(state);
        state.Upsert(Assert.Single(state.Connections) with { Name = "Edited" });
        // Keep published vectors small. The normal suite also tests streaming a large payload.
        string content = directory is null ? new string('π', 100_000) : "echo 'π'";
        state.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "Desktop", content));
        using var output = new MemoryStream();
        await LocalBackup.ExportAsync(state, output, "fixture-π");
        Assert.True(output.CanWrite);
        if (directory is not null)
            File.WriteAllBytes(Path.Combine(directory, "backup", "WindowsLocal.json"), output.ToArray());
        output.Position = 0;
        var copy = await LocalBackup.ImportAsync(SyncState.CreateLocal(), output, "fixture-π");
        Assert.Equal("Edited", Assert.Single(copy.Connections).Name);
        Assert.Equal("cloud|🧪", copy.GetPreference(icon));
        Assert.Equal(2, copy.Snippets.Count);
        Assert.Contains(copy.Snippets, snippet => snippet.Content == content);
        Assert.True(output.CanRead);
    }

    [Fact]
    public async Task AndroidRoundTrip()
    {
        using var drive = new TestDrive { PageSize = 1 };
        string? directory = Environment.GetEnvironmentVariable("BOOSTSSH_INTEROP_DIR");
        var fixture = drive.Load(directory is null ? null : Path.Combine(directory, "vault", "Android.json"));
        var client = drive.Client;
        var vault = Assert.Single(await client.DiscoverAsync());
        Assert.Equal(fixture.Header.VaultId, vault.Id);
        Assert.Equal(1, vault.Epoch);
        Assert.Contains(vault.Id[..8], vault.Name);
        var state = await client.RestoreAsync(vault, fixture.Code.ToLowerInvariant().Insert(8, " \n "));
        var android = Assert.Single(state.Connections);
        Assert.Equal(("Android", "app.test", 2222, "alice", 127),
            (android.Name, android.Host, android.Port, android.Username, android.BackspaceMode));
        var identity = Assert.Single(state.Identities);
        Assert.Equal(identity.Id, android.IdentityId);
        Assert.Equal(("synthetic-π", "synthetic", "fixture"),
            (identity.Password, identity.PrivateKey, identity.Passphrase));
        Assert.DoesNotContain(identity.Password, identity.ToString());
        var snippet = Assert.Single(state.Snippets);
        Assert.Equal(snippet.Id, android.SnippetId);
        Assert.Equal(("Greeting", "echo '你好'", 2), (snippet.ToString(), snippet.Content, snippet.Count));
        Assert.Equal("xterm", state.GetPreference("terminal:type"));
        Assert.Equal(8080, Assert.Single(state.Forwards).LocalPort);
        Assert.True(Assert.Single(state.Forwards).AutoStart);
        Assert.Empty(state.Conflicts);
        Assert.Empty(state.BlockedConnections);
        Assert.False(state.HasPendingChanges);
        Assert.Equal(0, drive.Uploads);

        var icon = EditIcons(state, android.Id);
        if (directory != null) EditClusters(state);
        state.Upsert(android with { Name = "Edited" });
        state.Upsert(new SyncedConnection(Guid.NewGuid().ToString(), "Windows", "win.test", Username: "bob"));
        Assert.True(state.HasPendingChanges);
        var synced = await client.SyncAsync(SyncState.Import(state.Export()));
        Assert.Equal(1, drive.Uploads);
        Assert.True(state.HasPendingChanges);
        Assert.False(synced.HasPendingChanges);
        Assert.True(synced.IsLinked);
        var output = drive.Items.Last().Envelope;
        var again = await client.RestoreAsync(vault, fixture.Code);
        Assert.Equal(2, again.Connections.Count);
        Assert.Equal("cloud|🧪", again.GetPreference(icon));
        Assert.Contains(again.Connections, c => c.Username == "bob");
        Assert.Contains(again.Connections, c => c.Name == "Edited");
        Assert.True(drive.ListCount > 6);

        // Verify-Android.ps1 can feed these outputs to a separate Android checkout.
        string windowsCode = DriveSyncClient.NewRecoveryCode();
        var header = VaultCrypto.Encrypt(synced.Data.Root!, VaultCrypto.RecoverySecret(windowsCode),
            "key-wrap", vault.Id, vault.Epoch, synced.Data.Device, 1);
        var windows = new TestDrive.Fixture(windowsCode, header, output);
        if (directory is not null)
            File.WriteAllBytes(Path.Combine(directory, "vault", "Windows.json"), Wire.Encode(windows));
        Assert.Equal(synced.Data.Root, VaultCrypto.Decrypt(header, VaultCrypto.RecoverySecret(windowsCode),
            "key-wrap", vault.Id, vault.Epoch));
    }

    [Fact]
    public async Task PublishedWindowsVectorsStillRestoreTheEditedAndroidProfile()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Interop");
        using var drive = new TestDrive();
        var fixture = drive.Load(Path.Combine(folder, "Windows.json"));
        var client = drive.Client;
        var vault = await client.RestoreAsync(Assert.Single(await client.DiscoverAsync()), fixture.Code);
        Assert.Equal(2, vault.Connections.Count);
        Assert.Contains(vault.Connections, c => c.Host == "win.test" && c.Username == "bob");
        await using var input = File.OpenRead(Path.Combine(folder, "WindowsLocal.json"));
        var backup = await LocalBackup.ImportAsync(SyncState.CreateLocal(), input, "fixture-π");
        Assert.Single(backup.Connections);
        Assert.Contains(backup.Snippets, s => s.Name == "Desktop" && s.Content == "echo 'π'");
        foreach (var state in new[] { vault, backup })
        {
            var edited = Assert.Single(state.Connections, c => c.Name == "Edited");
            Assert.Equal("app.test", edited.Host);
            Assert.Equal("alice", edited.Username);
            Assert.True(Assert.Single(state.Forwards).AutoStart);
            Assert.Equal("cloud|🧪", state.GetPreference(SyncState.ConnectionIconKey(edited.Id)));
            Assert.EndsWith("|🇦🇺", state.GetPreference(SyncState.ConnectionIconKey(edited.Id, true)));
        }
    }
}
