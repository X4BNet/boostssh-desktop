using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;
using BoostSSH.Sync.Tests;
using CatalogFile = BoostSSH.Kubernetes.LocalProfiles;

namespace BoostSSH.Tests;

public class KubernetesSyncTests
{
    private static VaultRow[] Samples()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "KubernetesProfiles.json")));
        var root = json.RootElement;
        Assert.Equal(SyncState.KubernetesKind, root.GetProperty("recordType").GetString());
        return root.GetProperty(root.GetProperty("backupField").GetString()!).Deserialize<VaultRow[]>(Wire.Options)!;
    }

    private static KubeEdit Edit(KubeProfileView p) => new(p.Id, p.Name, p.Context, p.Namespace, p.Pin)
        { GroupIds = p.GroupIds, Generation = p.Generation, SshConnectionId = p.SshConnectionId };

    private static SyncState Seed()
    {
        var state = SyncState.CreateLocal();
        foreach (var row in Samples()) state.PutKubernetes(row.Id, row.Values);
        foreach (var id in KubernetesConfiguration.Read(Samples()[0]).Groups) state.Upsert(new SyncedGroup(id, "Team"));
        state.Upsert(new SyncedConnection(Samples()[0].Get("sshConnectionId")!, "Bastion", "jump.example.invalid"));
        return state;
    }

    [Theory]
    [InlineData("mosh")]
    [InlineData("local")]
    [InlineData("telnet")]
    public void KubernetesRouteMustStaySshUntilTheClusterIsDetached(string protocol)
    {
        var state = Seed();
        var route = Assert.Single(state.Connections);
        var before = state.Export();
        Assert.Throws<InvalidOperationException>(() => state.Upsert(route with { Protocol = protocol }));
        Assert.Equal(before, state.Export());

        state.DeleteKubernetes(Samples()[0].Id);
        state.Upsert(route with { Protocol = protocol });
        Assert.Equal(protocol, Assert.Single(state.Connections).Protocol);
    }

    [Fact]
    public async Task AndroidFixtureSurvivesEncryptedDriveRoundTripAndBackupWhileWindowIsRedacted()
    {
        using var drive = new TestDrive();
        var token = TestContext.Current.CancellationToken;
        var client = drive.Client;
        var code = DriveSyncClient.NewRecoveryCode();
        var state = await client.CreateAsync(code, Seed(), token);
        var other = await client.RestoreAsync(Assert.Single(await client.DiscoverAsync(token)), code, token);
        Assert.All(drive.Items, f => Assert.DoesNotContain("fixture-only", Encoding.UTF8.GetString(f.Body)));
        var view = other.WindowProjection().Export();
        Assert.DoesNotContain("fixture-only", Encoding.UTF8.GetString(view));
        var visible = SyncState.Import(view).KubernetesProfiles().ToArray();
        Assert.Equal(2, visible.Length);
        Assert.All(visible, p => Assert.Null(p.Row.Get("contexts")));
        Assert.Equal(2, KubernetesConfiguration.Read(visible.Single(p => p.Row.Get("context") == "east").Row).Groups.Length);

        using var stream = new MemoryStream();
        await LocalBackup.ExportAsync(other, stream, "synthetic passphrase", token);
        Assert.DoesNotContain("fixture-only", Encoding.UTF8.GetString(stream.ToArray()));
        stream.Position = 0;
        var restored = await LocalBackup.ImportAsync(SyncState.CreateLocal(), stream, "synthetic passphrase", token);
        foreach (var row in Samples())
            Assert.True(row.SameValues(restored.KubernetesProfiles().Single(r => r.Row.Id == row.Id).Row));
        var first = Samples()[0];
        Assert.Throws<InvalidOperationException>(() => restored.DeleteConnection(first.Get("sshConnectionId")!));
        state.SetPreference(SyncState.ConnectionIconKey(first.Id, true), "cluster-icon");
        state.DeleteKubernetes(first.Id);
        Assert.Null(state.GetPreference(SyncState.ConnectionIconKey(first.Id, true)));
        await client.SyncAsync(state, token);
        other = await client.SyncAsync(other, token);
        Assert.Equal("west", Assert.Single(other.KubernetesProfiles()).Row.Get("context"));
        other.DeleteConnection(first.Get("sshConnectionId")!);
    }

    [Fact]
    public void ClusterLifecycleAcrossBrokersPreservesAllContextsAndRejectsStaleEdits()
    {
        using var f = new ProfileFixture();
        var local = new KubeProfiles(f.Folder);
        var state = Seed();
        var revoked = new List<Guid>();
        void Load() => local.Catalog(() => state, edit => { state = state.Copy(); edit(state); }, revoked.Add, []);
        Load();
        var west = local.List().Single(p => p.Context == "west");
        Assert.Equal("OpenID Connect", west.Selected.AuthStatus);
        Assert.Equal(2, west.Contexts.Length);
        Assert.Null(west.SshConnectionId);
        Assert.Equal("1.37", west.Pin);
        Assert.Equal("east.example.invalid", local.List().Single(p => p.Context == "east").Selected.TlsName);
        Assert.Throws<InvalidDataException>(() => local.Duplicate(west.Id, Guid.NewGuid()));
        var copy = local.Duplicate(west.Id, west.Generation);
        Assert.NotEqual(copy.Id, west.Id);
        Assert.Equal(2, local.List().Length);
        local.Save(Edit(copy) with { Name = "Copy" });
        Load();
        var selected = local.Save(Edit(west) with { Context = "fallback", Namespace = "development" }).Single(p => p.Id == west.Id);
        Assert.NotEqual(west.Generation, selected.Generation);
        Load();
        var changed = state.KubernetesProfiles().Single(p => p.Row.Id == west.Id.ToString());
        var (current, others, _) = KubernetesConfiguration.Read(changed.Row);
        Assert.Equal("fixture-only-fallback", current.Configuration.Token);
        Assert.Equal("west", Assert.Single(others).Name);
        Assert.Throws<InvalidDataException>(() => local.Save(Edit(west)));
        var update = state.Copy();
        update.PutKubernetes(changed.Row.Id, new(changed.Row.Values) { ["name"] = "Remote" });
        state = update;
        Load();
        Assert.Contains(west.Id, revoked);
        Assert.Throws<InvalidDataException>(() => local.Save(Edit(selected)));
        Assert.Equal("Remote", local.List().Single(p => p.Id == west.Id).Name);
        var remote = state.Copy();
        remote.DeleteKubernetes(copy.Id.ToString());
        state = remote;
        Load();
        Assert.Contains(copy.Id, revoked);
        Assert.Empty(new CatalogFile(f.Folder).Load());
    }

    [Fact]
    public void LegacyCatalogMigratesAtFirstUnlockedViewIncludingGroupsAndSurvivesDeletion()
    {
        using var f = new ProfileFixture();
        var file = new CatalogFile(f.Folder);
        var row = Samples()[0];
        var migrated = PortableProfile.Read(row, "legacy") with { VaultRevision = null };
        file.Save([migrated]);
        using var broker = new CredentialBroker(f.Store);
        Assert.Empty(broker.Account.State.KubernetesProfiles());
        broker.View();
        var record = Assert.Single(broker.Account.State.KubernetesProfiles());
        Assert.Equal(row.Id, record.Row.Id);
        Assert.Equal(row.Get("groupIds"), record.Row.Get("groupIds"));
        Assert.Equal(row.Get("sshConnectionId"), record.Row.Get("sshConnectionId"));
        Assert.Equal("fixture-only-atlas", KubernetesConfiguration.Read(record.Row).Selected.Configuration.Token);
        Assert.Empty(file.Load());
        // Simulate interruption between the vault commit and retiring the catalog.
        file.Save([migrated]);
        var profiles = new KubeProfiles(f.Folder);
        profiles.Catalog(() => broker.Account.State, broker.Account.Edit, _ => { }, []);
        Assert.Equal(record.Revision, Assert.Single(broker.Account.State.KubernetesProfiles()).Revision);
        Assert.Empty(broker.Account.State.Conflicts);
        broker.Account.Edit(s => s.DeleteKubernetes(row.Id));
        profiles.Catalog(() => broker.Account.State, broker.Account.Edit, _ => { }, []);
        Assert.Empty(profiles.List());
        Assert.Empty(file.Load());
    }

    [Fact]
    public void LegacyMigrationNeverOverwritesRemoteEditOrResurrectsDeletion()
    {
        using var f = new ProfileFixture();
        var state = Seed();
        var first = Samples()[0];
        var second = Samples()[1];
        var local = new CatalogFile(f.Folder);
        local.Save(Samples().Select(r => PortableProfile.Read(r, "v1") with { VaultRevision = null, Name = "Legacy" }));
        state.DeleteKubernetes(second.Id);
        var profiles = new KubeProfiles(f.Folder);
        profiles.Catalog(() => state, edit => edit(state), _ => { }, []);
        var conflicted = Assert.Single(profiles.List());
        Assert.True(conflicted.Conflict);
        Assert.False(conflicted.CanEdit);
        Assert.Equal(2, state.Conflicts.Count);
        Assert.Throws<InvalidOperationException>(() => state.PutKubernetes(first.Id, first.Values));
        Assert.Throws<InvalidDataException>(() => profiles.Save(Edit(conflicted)));
        Assert.Throws<InvalidDataException>(() => profiles.Remove(conflicted.Id));
        var projected = state.WindowProjection().ReviewConflicts();
        foreach (var conflict in projected)
        {
            Assert.Equal(2, conflict.Choices.Count);
            Assert.DoesNotContain("fixture", JsonSerializer.Serialize(conflict));
            state.Resolve(conflict, conflict.Choices.Single(c => c.Label.StartsWith("Legacy")).Dot);
        }
        Assert.Empty(state.Conflicts);
        Assert.Equal(2, state.KubernetesProfiles().Count());
        Assert.Null(state.Snapshot.Get("KubernetesProfile:" + second.Id));
        Assert.All(state.KubernetesProfiles(), r => Assert.Equal("Legacy", r.Row.Get("name")));
    }

    [Fact]
    public void SharedProfilesAreScopedToTheCollectionAndNeverPersistInThePersonalVault()
    {
        using var f = new ProfileFixture();
        var state = SyncState.CreateLocal();
        var shared = Seed();
        var team = new TeamView(new(shared.VaultId, "Shared", "folder", 1),
            new("folder", "Shared", "application/vnd.google-apps.folder", new()), shared, state);
        var profiles = new KubeProfiles(f.Folder);
        profiles.Catalog(() => state, _ => throw new Exception(), _ => { }, [team]);
        var east = profiles.List().Single(p => p.Context == "east");
        Assert.Equal(team.Collection.Id, east.CollectionId);
        Assert.False(east.CanEdit);
        Assert.NotNull(profiles.ResolveWorkspace(Edit(east)));
        Assert.Throws<InvalidDataException>(() => profiles.ResolveWorkspace(Edit(east) with { SshConnectionId = null }));
        Assert.Throws<InvalidDataException>(() => profiles.Save(Edit(east)));
        Assert.Throws<InvalidDataException>(() => profiles.Remove(east.Id));
        Assert.Throws<InvalidDataException>(() => profiles.Duplicate(east.Id, east.Generation));
        Assert.Empty(state.KubernetesProfiles());
        Assert.Empty(new CatalogFile(f.Folder).Load());
        profiles.Catalog(() => state, _ => throw new Exception(), _ => { }, []);
        Assert.Empty(profiles.List());
    }

    [Fact]
    public async Task OidcGrantsStayOnOriginAndAlternateContextsSurviveRefreshAndDuplication()
    {
        using var f = new ProfileFixture();
        var state = Seed();
        var profiles = new KubeProfiles(f.Folder)
        {
            SignIn = (c, _) => Task.FromResult(c with { Token = "local-token", Oidc = c.Oidc! with { Refresh = "local-grant" } })
        };
        profiles.Catalog(() => state, edit => edit(state), _ => { }, []);
        var view = profiles.List().Single(p => p.Context == "west");
        var open = profiles.ResolveWorkspace(Edit(view));
        var resolved = await profiles.ResolveCredentialsAsync(open, TestContext.Current.CancellationToken);
        Assert.Equal("local-token", resolved.Selected.Token);
        Assert.Equal(2, profiles.ResolveWorkspace(Edit(view)).Config.Contexts.Length);
        var copy = profiles.Duplicate(view.Id, view.Generation);
        var draft = profiles.ResolveWorkspace(Edit(copy));
        Assert.Null(draft.Selected.Token);
        Assert.Null(draft.Selected.Oidc!.Refresh);
        profiles.Save(Edit(copy));
        profiles.Save(Edit(view) with { Name = "Renamed" });
        Assert.DoesNotContain("local-", Encoding.UTF8.GetString(state.Export()));
        var reopened = new KubeProfiles(f.Folder);
        reopened.Catalog(() => state, edit => edit(state), _ => { }, []);
        Assert.Equal("local-grant", reopened.ResolveWorkspace(Edit(view)).Selected.Oidc!.Refresh);
        var copied = reopened.List().Single(v => v.Id == copy.Id);
        Assert.Equal(2, reopened.ResolveWorkspace(Edit(copied)).Config.Contexts.Length);
    }

    [Fact]
    public async Task AndroidEncryptedPemSurvivesMetadataChangesAndManualContextRetainsItsIdentity()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProtectedProfile.json")));
        var secrets = fixture.RootElement.GetProperty("secrets");
        var encrypted = secrets.GetProperty("key").GetString()!;
        var password = secrets.GetProperty("keyPassphrase").GetString()!;
        var certificate = secrets.GetProperty("certificate").GetString()!;
        var row = Samples()[0];
        var config = new KubernetesConfiguration(row.Get("server")!, "certificate",
            Ca: certificate, Certificate: certificate, Key: encrypted);
        string json = JsonSerializer.Serialize(config, Wire.Options);
        var state = SyncState.CreateLocal();
        state.PutKubernetes(row.Id, new(row.Values) { ["configuration"] = json, ["context"] = "", ["namespace"] = "",
            ["groupIds"] = "[]", ["sshConnectionId"] = "" });
        using var f = new ProfileFixture();
        var profiles = new KubeProfiles(f.Folder);
        profiles.Catalog(() => state, edit => edit(state), _ => { }, []);
        var profile = Assert.Single(profiles.List());
        Assert.Equal("", profile.Context);
        Assert.Equal("default", profile.Namespace);
        Assert.StartsWith("Client certificate", profile.Selected.AuthStatus);
        Assert.True(profile.NeedsKeyPassphrase);
        Assert.True(profile.Locked);
        var metadata = profiles.ResolveWorkspace(Edit(profile));
        var cancellation = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidDataException>(() => profiles.ResolveCredentialsAsync(metadata, cancellation));
        Assert.Throws<InvalidDataException>(() => profiles.Unlock(profile.Id, "wrong"u8.ToArray()));
        Assert.Equal(encrypted, Encoding.UTF8.GetString(Convert.FromBase64String(metadata.Selected.Key!)));
        Assert.Equal(certificate, Encoding.UTF8.GetString(Convert.FromBase64String(metadata.Selected.Certificate!)));
        using var direct = X509Certificate2.CreateFromEncryptedPem(certificate, encrypted, password);
        var open = profiles.Unlock(profile.Id, Encoding.UTF8.GetBytes(password));
        Assert.False(open.Locked);
        var resolved = await profiles.ResolveCredentialsAsync(metadata, cancellation);
        Assert.False(resolved.Selected.EncryptedKey);
        using var imported = X509Certificate2.CreateFromPem(certificate,
            Encoding.UTF8.GetString(Convert.FromBase64String(resolved.Selected.Key!)));
        Assert.Equal(direct.Thumbprint, imported.Thumbprint);
        Assert.Equal("certificate", KubernetesConfiguration.Read(new(row.Id, 0, PortableProfile.Write(metadata))).Selected.Configuration.Authentication);
        profiles.Save(Edit(profile) with { Name = "renamed" });
        Assert.Equal(json, Assert.Single(state.KubernetesProfiles()).Row.Get("configuration"));
        var window = Encoding.UTF8.GetString(state.WindowProjection().Export());
        Assert.DoesNotContain(password, window);
        Assert.DoesNotContain("PRIVATE KEY", window);
        profiles.Close();
        Assert.True(Assert.Single(profiles.List()).NeedsKeyPassphrase);
    }

    [Fact]
    public void RestoringProtectedProfileAfterConcurrentDeletionRetainsItsBindingAndClearsLocalDeletion()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProtectedProfile.json")));
        var row = fixture.RootElement.GetProperty("profile").Deserialize<VaultRow>(Wire.Options)!;
        var state = SyncState.CreateLocal();
        state.PutKubernetes(row.Id, row.Values);
        state.DeleteKubernetes(row.Id);
        state.MigrateKubernetes(row.Id, row.Values);
        var conflict = Assert.Single(state.WindowProjection().ReviewConflicts());
        state.Resolve(conflict, conflict.Choices.Single(c => c.Label.StartsWith(row.Get("name")!)).Dot);
        Assert.False(state.Data.DeviceRows.ContainsKey("DeletedItem:" + row.Id));
        Assert.Equal(row.Id, Assert.Single(state.KubernetesProfiles()).Row.Id);
        Assert.Equal(row.Get("configuration"), Assert.Single(state.KubernetesProfiles()).Row.Get("configuration"));
        Assert.Throws<InvalidOperationException>(() => state.PreviewPublication(row.Id, true));
    }

    [Fact]
    public async Task AndroidProtectedFixtureOpensAndCopiesWithoutExposingKeysOrGrantingAnotherProfileAccess()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProtectedProfile.json")));
        var row = fixture.RootElement.GetProperty("profile").Deserialize<VaultRow>(Wire.Options)!;
        var password = fixture.RootElement.GetProperty("passphrase").GetString()!;
        var secrets = fixture.RootElement.GetProperty("secrets");
        var state = SyncState.CreateLocal();
        state.PutKubernetes(row.Id, row.Values);
        using var f = new ProfileFixture();
        var profiles = new KubeProfiles(f.Folder);
        profiles.Catalog(() => state, edit => edit(state), _ => { }, []);
        var locked = Assert.Single(profiles.List());
        Assert.True(locked.Locked);
        Assert.True(locked.Protected);
        Assert.False(locked.PendingMigration);
        Assert.Single(locked.Contexts);
        var envelope = profiles.ResolveWorkspace(Edit(locked)).Protection!;
        var key = envelope.Unwrap(password, locked.Id);
        Assert.ThrowsAny<CryptographicException>(() => envelope.Open(Guid.NewGuid(), key));
        var protection = envelope.Portable!.Configuration.PassphraseProtection!;
        var changed = protection.Packet();
        changed[^1] ^= 1;
        var tampered = envelope.Portable with { Configuration = envelope.Portable.Configuration with
            { PassphraseProtection = protection with { Secrets = "pp1:" + Convert.ToBase64String(changed) } } };
        Assert.ThrowsAny<CryptographicException>(() => PortableProfile.Open(locked.Id, tampered, key));
        var config = envelope.Open(locked.Id, key);
        Assert.Equal(2, config.Contexts.Length);
        Assert.Equal(secrets.GetProperty("key").GetString(), Encoding.UTF8.GetString(Convert.FromBase64String(config.Contexts[0].Key!)));
        var opened = profiles.Unlock(locked.Id, Encoding.UTF8.GetBytes(password));
        Assert.False(opened.Locked);
        Assert.Equal(2, opened.Contexts.Length);
        var selected = profiles.ResolveWorkspace(Edit(opened));
        var auth = await profiles.ResolveCredentialsAsync(selected, TestContext.Current.CancellationToken);
        Assert.Equal(secrets.GetProperty("certificate").GetString(),
            Encoding.UTF8.GetString(Convert.FromBase64String(auth.Selected.Certificate!)));
        Assert.Equal(secrets.GetProperty("contexts")[0].GetProperty("configuration").GetProperty("token").GetString(),
            config.Contexts[1].Token);
        var copy = profiles.Duplicate(opened.Id, opened.Generation);
        profiles.Save(Edit(copy));
        profiles.Save(Edit(opened) with { Name = "renamed" });
        Assert.Equal(row.Get("configuration"), state.KubernetesProfiles().Single(p => p.Row.Id == row.Id).Row.Get("configuration"));
        Assert.Equal(2, state.KubernetesProfiles().Count());
        var encoded = Encoding.UTF8.GetString(state.Export());
        Assert.DoesNotContain("PRIVATE KEY", encoded);
        Assert.DoesNotContain(secrets.GetProperty("keyPassphrase").GetString()!, encoded);
        Assert.DoesNotContain(config.Contexts[1].Token!, encoded);
        Assert.DoesNotContain("pp1:", Encoding.UTF8.GetString(state.WindowProjection().Export()));
        profiles.Close();
        var fresh = new KubeProfiles(f.Folder);
        fresh.Catalog(() => state, edit => edit(state), _ => { }, []);
        Assert.All(fresh.List(), profile => Assert.True(profile.Locked));
        var duplicated = fresh.Unlock(copy.Id, Encoding.UTF8.GetBytes(password));
        Assert.Equal(2, duplicated.Contexts.Length);
        var duplicatedEnvelope = fresh.ResolveWorkspace(Edit(duplicated)).Protection!;
        Assert.Equal(config.Contexts[0].Key, PortableProfile.Open(copy.Id, duplicatedEnvelope.Portable!, key).Contexts[0].Key);
        fresh.Save(Edit(duplicated) with { Context = duplicated.Contexts[1].Name });
        Assert.Equal(duplicated.Contexts[1].Name, state.KubernetesProfiles().Single(p => p.Row.Id == copy.Id.ToString()).Row.Get("context"));
        var original = fresh.Unlock(locked.Id, Encoding.UTF8.GetBytes(password));
        var unlocked = fresh.Protect(locked.Id, original.Generation, []);
        Assert.True(unlocked.NeedsKeyPassphrase);
        var saved = KubernetesConfiguration.Read(state.KubernetesProfiles().Single(p => p.Row.Id == row.Id).Row);
        Assert.Equal(secrets.GetProperty("key").GetString(), saved.Selected.Configuration.Key);
        Assert.Null(saved.Selected.Configuration.KeyPassphrase);
    }

    [Fact]
    public void LegacyPassphraseProtectionMigratesOnUnlockWithoutLosingProtection()
    {
        using var f = new ProfileFixture();
        var local = new KubeProfiles(f.Folder);
        var context = new ClusterContext("protected", "default", "https://private.example.invalid", null, "token", null, null);
        var profile = local.Create(JsonSerializer.SerializeToUtf8Bytes(new ClusterSetup(context, Passphrase: "test phrase")));
        local.Close();
        var state = SyncState.CreateLocal();
        var profiles = new KubeProfiles(f.Folder);
        profiles.Catalog(() => state, edit => edit(state), _ => { }, []);
        Assert.True(Assert.Single(profiles.List()).Locked);
        Assert.Throws<InvalidDataException>(() => profiles.Duplicate(profile.Id, profile.Generation));
        Assert.Empty(state.KubernetesProfiles());
        Assert.NotNull(Assert.Single(new CatalogFile(f.Folder).Load()).Protection);
        var unlocked = profiles.Unlock(profile.Id, "test phrase"u8.ToArray());
        profiles.Save(Edit(unlocked));
        Assert.True(unlocked.Protected);
        var envelope = Assert.Single(state.KubernetesProfiles()).Row;
        Assert.NotNull(KubernetesConfiguration.Read(envelope).Selected.Configuration.PassphraseProtection);
        Assert.DoesNotContain("test phrase", Encoding.UTF8.GetString(state.Export()));
        Assert.Empty(new CatalogFile(f.Folder).Load());
        profiles.Protect(profile.Id, profile.Generation, []);
        Assert.Equal(profile.Id.ToString(), Assert.Single(state.KubernetesProfiles()).Row.Id);
        Assert.Empty(new CatalogFile(f.Folder).Load());
    }

    [Fact]
    public void UnsupportedLegacyProfilesStayLocalAndDoNotBlockOtherMigrations()
    {
        using var f = new ProfileFixture();
        var catalog = new CatalogFile(f.Folder);
        var valid = PortableProfile.Read(Samples()[0], "legacy") with { VaultRevision = null };
        var invalid = valid.Selected with { Key = "not-base64" };
        var pending = valid with { Id = Guid.NewGuid(), Config = new([invalid], invalid.Name) };
        catalog.Save([valid, pending]);
        var state = SyncState.CreateLocal();
        var profiles = new KubeProfiles(f.Folder);
        profiles.Catalog(() => state, edit => edit(state), _ => { }, []);
        Assert.Equal(valid.Id.ToString(), Assert.Single(state.KubernetesProfiles()).Row.Id);
        Assert.Equal(pending.Id, Assert.Single(catalog.Load()).Id);
        Assert.True(profiles.List().Single(p => p.Id == pending.Id).PendingMigration);
        profiles.Remove(pending.Id);
        Assert.Empty(catalog.Load());
        Assert.Equal(valid.Id, Assert.Single(profiles.List()).Id);
    }

    [Fact]
    public void APassphraseMigrationCannotReplaceAnExistingRemoteRevision()
    {
        using var f = new ProfileFixture();
        var legacy = new KubeProfiles(f.Folder);
        var local = legacy.Create(JsonSerializer.SerializeToUtf8Bytes(new ClusterSetup(
            new ClusterContext("private", "default", "https://local.example.invalid", null, "token", null, null),
            Passphrase: "test phrase")));
        legacy.Close();
        var state = SyncState.CreateLocal();
        state.PutKubernetes(local.Id.ToString(), Samples()[1].Values);
        var profiles = new KubeProfiles(f.Folder);
        profiles.Catalog(() => state, edit => edit(state), _ => { }, []);
        Assert.True(Assert.Single(profiles.List()).PendingMigration);
        Assert.ThrowsAny<InvalidOperationException>(() => profiles.Unlock(local.Id, "test phrase"u8.ToArray()));
        Assert.Empty(new CatalogFile(f.Folder).Load());
        Assert.Equal(2, Assert.Single(state.ReviewConflicts()).Choices.Count);
    }

    [Fact]
    public void ProtectedProfilesRejectClearSecretsUnknownVersionsNestedEnvelopesOrInvalidCiphertext()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProtectedProfile.json")));
        var row = fixture.RootElement.GetProperty("profile").Deserialize<VaultRow>(Wire.Options)!;
        var selected = KubernetesConfiguration.Read(row).Selected;
        var config = selected.Configuration;
        var envelope = config.PassphraseProtection!;
        foreach (var mixed in new[] { config with { Token = "token" }, config with { Certificate = "a", Key = "b" },
            config with { KeyPassphrase = "secret" } })
            Assert.Throws<InvalidDataException>(mixed.Validate);
        foreach (var broken in new[] {
            envelope with { Version = 1 }, envelope with { WrappedKey = JsonSerializer.SerializeToElement(1) },
            envelope with { WrappedKey = JsonSerializer.SerializeToElement(new { other = "invalid" }) },
            envelope with { WrappedKey = JsonSerializer.SerializeToElement(new { deviceId = true }) },
            envelope with { WrappedKey = JsonSerializer.SerializeToElement(new { deviceId = "wrong" }) },
            envelope with { Secrets = "wrong" }, envelope with { Secrets = "pp1:bad" }, envelope with { Secrets = "pp1:YWJj" } })
            Assert.Throws<InvalidDataException>(() => broken.Packet());
        Assert.Throws<InvalidDataException>(() => KubernetesConfiguration.Read(row with
            { Values = new(row.Values) { ["contexts"] = Samples()[1].Get("contexts") } }));
        var alternate = JsonSerializer.Serialize(new[] { selected }, Wire.Options);
        var plain = Samples()[0];
        Assert.Throws<InvalidDataException>(() => KubernetesConfiguration.Read(plain with
            { Values = new(plain.Values) { ["contexts"] = alternate } }));
    }

    [Fact]
    public void InvalidWireDataIsRejectedWithoutEchoingCredentials()
    {
        var sample = Samples()[0];
        var fields = sample.Values;
        void Reject(string key, string? value)
        {
            var e = Assert.Throws<InvalidDataException>(() => SyncState.CreateLocal().PutKubernetes(sample.Id,
                new(fields) { [key] = value }));
            Assert.DoesNotContain("fixture-only", e.Message);
        }
        foreach (var key in new[] { "name", "pin", "namespace", "context", "groupIds", "configuration" }) Reject(key, null);
        Reject("unexpected", "fixture-only");
        Reject("server", "http://other");
        Reject("sshConnectionId", "unknown");
        Reject("groupIds", "[\"bad\"]");
        Reject("configuration", new string('x', 2 * 1024 * 1024 + 1));
        Reject("contexts", "[null]");
        var baseConfig = KubernetesConfiguration.Read(sample).Selected.Configuration;
        foreach (var config in new[] {
            baseConfig with { Server = "?" }, baseConfig with { Server = "http://insecure" },
            baseConfig with { Server = "https://name@example.invalid" },
            baseConfig with { Authentication = "plugin" }, baseConfig with { Certificate = "test" },
            baseConfig with { KeyPassphrase = "secret" },
            baseConfig with { Authentication = "oidc", Token = null, Certificate = "a", Key = "b" },
            baseConfig with { Authentication = "certificate" }, baseConfig with { Authentication = "oidc" },
            baseConfig with { Authentication = "oidc", Token = null },
            baseConfig with { Authentication = "oidc", Token = null, OidcIssuer = "issuer" } })
            Reject("configuration", JsonSerializer.Serialize(config, Wire.Options));
        Reject("configuration", fields["configuration"]!.Replace("\"token\":", "\"exec\":"));
        var second = Samples()[1];
        Assert.Throws<InvalidDataException>(() => KubernetesConfiguration.Read(second with
            { Values = new(second.Values) { ["contexts"] = second.Get("contexts")!.Replace("fallback", "west") } }));
        Assert.Throws<InvalidDataException>(() => PortableProfile.Read(sample with
            { Values = new(fields) { ["namespace"] = "bad namespace" } }, "r"));
    }
}
