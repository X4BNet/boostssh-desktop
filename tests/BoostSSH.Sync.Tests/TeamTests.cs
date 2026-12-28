using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Sync.Tests;

public class TeamTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static string Code() => DriveSyncClient.NewRecoveryCode();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishingClusterRekeysRoutesAndRedactsEveryContextUnlessReviewed(bool include)
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        var state = await client.CreateCollectionAsync(await client.CreateAsync(Code()), "root", "Platform", Code());
        var team = Assert.Single(state.Collections);
        var group = new SyncedGroup(Id(), "Operations");
        var login = new SyncedIdentity(Id(), "Test", "alice", "fixture-only-ssh");
        var jump = new SyncedConnection(Id(), "Bastion", "jump.test", IdentityId: login.Id);
        state.Upsert(group);
        state.Upsert(login);
        state.Upsert(jump);
        string id = Id();
        const string server = "https://example.invalid";
        var primary = new KubernetesConfiguration(server, "certificate", Certificate: "fixture-only-certificate",
            Key: "fixture-only-key");
        var fallback = new KubernetesConfiguration.Context("fallback", "staging",
            new(server, "token", Token: "fixture-only-token"));
        var fields = new Dictionary<string, string?>
        {
            ["server"] = server, ["configuration"] = System.Text.Json.JsonSerializer.Serialize(primary, Wire.Options),
            ["name"] = "East", ["namespace"] = "default", ["context"] = "main", ["pin"] = "Auto",
            ["sshConnectionId"] = jump.Id, ["groupIds"] = System.Text.Json.JsonSerializer.Serialize(new[] { group.Id }),
            ["contexts"] = System.Text.Json.JsonSerializer.Serialize(new[] { fallback }, Wire.Options)
        };
        state.PutKubernetes(id, fields);
        var review = state.PreviewPublication(id, include);
        Assert.Contains(review.Items, text => text.Contains("Kubernetes · East"));
        Assert.DoesNotContain(review.Items, text => text.Contains("fixture-only"));
        var published = await client.PublishConnectionAsync(state, team.Id, review);
        var shared = Assert.Single(published.KubernetesProfiles);
        var (selected, others, groups) = KubernetesConfiguration.Read(shared.Row);
        Assert.NotEqual(id, shared.Row.Id);
        Assert.NotEqual(group.Id, Assert.Single(groups));
        Assert.Equal(Assert.Single(published.Connections).Id, shared.Row.Get("sshConnectionId"));
        Assert.NotEqual(jump.Id, shared.Row.Get("sshConnectionId"));
        Assert.Equal(include, published.Identities.Count > 0);
        Assert.Equal(include ? primary : new(server, "token"), selected.Configuration);
        Assert.Equal(include ? fallback.Configuration : new(server, "token"), Assert.Single(others).Configuration);
        Assert.Equal(include, shared.Row.Get("contexts")!.Contains("fixture-only"));
        Assert.Equal(shared.Row.Id, Assert.Single((await client.OpenCollectionAsync(state, team.Id)).KubernetesProfiles).Row.Id);
        Assert.Equal(id, Assert.Single(state.KubernetesProfiles()).Row.Id);
        fields["sshConnectionId"] = "";
        fields["groupIds"] = "[]";
        fields.Remove("contexts");
        state.PutKubernetes(id, fields);
        var standalone = state.PreviewPublication(id);
        Assert.Single(standalone.Items);
        Assert.Throws<InvalidOperationException>(() => state.PublishTo(state, review, false));
        var direct = await client.PublishConnectionAsync(state, team.Id, standalone);
        Assert.Contains(direct.KubernetesProfiles, p => p.Row.Get("sshConnectionId") == "" && p.Row.Get("contexts") == null);
    }

    [Fact]
    public async Task TeamCreationJoinAndDepartureAreScopedAndRecoverableOnAnotherDevice()
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        string personalCode = Code(), teamCode = Code();
        var state = await client.CreateAsync(personalCode);
        var linked = await client.CreateCollectionAsync(state, "root", " Work ", teamCode);
        Assert.Empty(state.Collections);
        var collection = Assert.Single(linked.Collections);
        Assert.Equal("Work", collection.Name);
        Assert.Equal(1, collection.Epoch);
        Assert.Equal(collection.FolderId, drive.Items.Last().Parent);
        var view = await client.OpenCollectionAsync(linked, collection.Id);
        Assert.Empty(view.Connections);
        Assert.True(view.CanEdit);
        Assert.True(view.CanShare);
        var joined = await client.JoinCollectionAsync(state, collection.FolderId, teamCode);
        Assert.Equal(collection, Assert.Single(joined.Collections));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => client.JoinCollectionAsync(state, collection.FolderId, Code()));
        linked = await client.SyncAsync(linked);
        var restored = await client.RestoreAsync(Assert.Single(await client.DiscoverAsync()), personalCode);
        Assert.Equal(collection, Assert.Single(restored.Collections));
        Assert.Equal(collection, (await client.OpenCollectionAsync(restored, collection.Id)).Collection);
        restored.LeaveCollection(collection.Id);
        await client.SyncAsync(restored);
        linked = await client.SyncAsync(linked);
        Assert.Empty(linked.Collections);
        Assert.Empty(linked.Data.Teams);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.OpenCollectionAsync(linked, collection.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationCopiesOnlyReviewedDependenciesAndRekeysLinks(bool credentials)
    {
        using var drive = new TestDrive();
        drive.Folders["root"] = drive.Folders["root"] with { DriveId = "shared" };
        var client = drive.Client;
        var state = await client.CreateAsync(Code());
        state = await client.CreateCollectionAsync(state, "root", "Hosts", Code());
        string team = Assert.Single(state.Collections).Id;
        var group = new SyncedGroup(Id(), "Work");
        var startup = new SyncedSnippet(Id(), "Start", "echo shared");
        var loginStartup = new SyncedSnippet(Id(), "Profile", "echo private");
        var login = new SyncedIdentity(Id(), "Personal", "alice", "synthetic-secret", "synthetic-key", "private", loginStartup.Id);
        var jump = new SyncedConnection(Id(), "Jump", "jump.test", IdentityId: login.Id);
        var target = new SyncedConnection(Id(), "App", "app.test", IdentityId: login.Id,
            SnippetId: startup.Id, GroupId: group.Id, ViaId: jump.Id);
        state.Upsert(group);
        state.Upsert(startup);
        state.Upsert(loginStartup);
        state.Upsert(login);
        state.Upsert(jump);
        state.Upsert(target);
        state.Upsert(new SyncedForward(Id(), "Website", target.Id, "localhost", 9000, 8080));
        state.Upsert(new SyncedHost(Id(), "app.test", "ssh", "host-trust", "personal-host-key"));
        state.SetPreference("terminal:type", "linux");
        state.Upsert(new SyncedConnection(Id(), "Other", "not-selected.test"));
        var membership = Id();
        state.Snapshot.Write("ConnectionGroupMembership:" + membership,
            new(membership, 0, new() { ["connection"] = target.Id, ["group"] = group.Id }), state.Data.Device);
        var preview = state.PreviewPublication(target.Id, credentials);
        Assert.Equal(credentials, preview.IncludeCredentials);
        Assert.Equal(credentials, preview.Items.Any(i => i.Contains("passwords and keys")));
        Assert.DoesNotContain(preview.Items, i => i.Contains("synthetic-secret"));
        var view = await client.PublishConnectionAsync(state, team, preview);
        Assert.Equal(2, view.Connections.Count);
        Assert.Empty(view.BlockedConnections);
        var copy = view.Connections.Single(c => c.Name == "App");
        Assert.NotEqual(target.Id, copy.Id);
        Assert.Equal(view.Connections.Single(c => c.Name == "Jump").Id, copy.ViaId);
        Assert.Equal(copy.Id, Assert.Single(view.Forwards).ConnectionId);
        Assert.Equal(credentials ? 2 : 1, view.Snippets.Count);
        if (credentials)
        {
            var shared = Assert.Single(view.Identities);
            Assert.Equal(login.Password, shared.Password);
            Assert.NotEqual(login.Id, shared.Id);
            Assert.Equal(shared.Id, copy.IdentityId);
            Assert.Equal(shared.Username, copy.Username);
        }
        else
        {
            Assert.Empty(view.Identities);
            Assert.Null(copy.IdentityId);
        }
        var link = state.ReadLink(team);
        var clear = VaultCrypto.Decrypt(drive.Items.Last().Envelope, Convert.FromBase64String(link.Key), "snapshot", team, 1);
        var text = Encoding.UTF8.GetString(clear);
        Assert.Equal(credentials, text.Contains("synthetic-secret"));
        Assert.DoesNotContain("host-trust", text);
        Assert.DoesNotContain("terminal:type", text);
        Assert.DoesNotContain("not-selected.test", text);
        Assert.DoesNotContain(state.VaultId, text);
        Assert.DoesNotContain(target.Id, text);
        Assert.DoesNotContain("CollectionLink", text);
        state.Upsert(startup with { Content = "changed" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PublishConnectionAsync(state, team, preview));
    }

    [Fact]
    public async Task PersonalBindingIsProjectedLocallyAndRetiredOnLeave()
    {
        using var drive = new TestDrive();
        var initial = await drive.Client.CreateAsync(Code());
        var state = await drive.Client.CreateCollectionAsync(initial, "root", "Sample", Code());
        var client = new DriveSyncClient(new HttpClient(drive, false), saved => state = saved);
        string team = Assert.Single(state.Collections).Id;
        var profile = new SyncedConnection(Id(), "Test", "host.test");
        state.Upsert(profile);
        var view = await client.PublishConnectionAsync(state, team, state.PreviewPublication(profile.Id));
        var shared = Assert.Single(view.Connections);
        var login = new SyncedIdentity(Id(), "Personal", "user", "secret", SnippetId: Id());
        string binding = "DriveIdentityBinding:" + shared.Id;
        state.Snapshot.Write(binding, new(shared.Id, 0, new() { ["identity"] = login.Id }), state.Data.Device);
        view = await client.OpenCollectionAsync(state, team);
        Assert.Contains(shared.Id, view.BlockedConnections);
        int count = drive.Uploads;
        state.Upsert(new SyncedSnippet(login.SnippetId!, "Setup", "echo personal"));
        state.Upsert(login);
        view = await client.OpenCollectionAsync(state, team);
        Assert.Empty(view.BlockedConnections);
        Assert.Equal(login, Assert.Single(view.Identities));
        Assert.Equal(login.Username, Assert.Single(view.Connections).Username);
        Assert.Single(view.Snippets);
        Assert.Equal(count, drive.Uploads);
        state.LeaveCollection(team);
        Assert.Null(state.Snapshot.Get(binding));
        Assert.Single(state.Identities);
    }

    [Fact]
    public async Task LostTeamReceiptDoesNotBlockPublishingAfterSourceDeletion()
    {
        using var drive = new TestDrive();
        var state = await drive.Client.CreateAsync(Code());
        state = await drive.Client.CreateCollectionAsync(state, "root", "Sample", Code());
        var team = Assert.Single(state.Collections).Id;
        var profile = new SyncedConnection(Id(), "First", "first.test");
        state.Upsert(profile);
        var client = new DriveSyncClient(new HttpClient(drive, false), staged => state = staged);
        drive.LoseReceipt = true;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PublishConnectionAsync(state, team, state.PreviewPublication(profile.Id)));
        int uploads = drive.Uploads;
        drive.LoseReceipt = false;
        state.DeleteConnection(profile.Id);
        var second = new SyncedConnection(Id(), "Second", "second.test");
        state.Upsert(second);

        var view = await client.PublishConnectionAsync(state, team, state.PreviewPublication(second.Id));
        Assert.Equal(uploads + 1, drive.Uploads);
        Assert.Equal(new[] { "first.test", "second.test" }, view.Connections.Select(c => c.Host).Order());
        Assert.Null(state.Data.Teams[team].Pending);
    }

    [Fact]
    public async Task TeamUploadCheckpointSurvivesFailureWithoutDuplicatingReviewedGraph()
    {
        using var drive = new TestDrive();
        var state = await drive.Client.CreateAsync(Code());
        state = await drive.Client.CreateCollectionAsync(state, "root", "Sample", Code());
        var team = Assert.Single(state.Collections).Id;
        var profile = new SyncedConnection(Id(), "Test", "host.test");
        state.Upsert(profile);
        var preview = state.PreviewPublication(profile.Id);
        var client = new DriveSyncClient(new HttpClient(drive, false), staged => state = staged);
        drive.LoseReceipt = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PublishConnectionAsync(state, team, preview));
        Assert.NotNull(state.Data.Teams[team].Pending);
        int uploads = drive.Uploads;
        drive.LoseReceipt = false;
        var view = await client.PublishConnectionAsync(state, team, preview);
        Assert.Equal(uploads, drive.Uploads);
        Assert.Single(view.Connections);
        Assert.Null(state.Data.Teams[team].Pending);
        var interrupted = new DriveSyncClient(new HttpClient(drive, false), staged =>
        {
            state = staged;
            throw new IOException("Interrupted before POST");
        });
        await Assert.ThrowsAsync<IOException>(() => interrupted.PublishConnectionAsync(state, team, preview));
        var different = new SyncedConnection(Id(), "Another", "other.test");
        state.Upsert(different);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.PublishConnectionAsync(state, team, state.PreviewPublication(different.Id)));
        view = await client.PublishConnectionAsync(state, team, preview);
        Assert.Equal(2, view.Connections.Count);
        Assert.Equal(uploads + 1, drive.Uploads);
    }

    [Fact]
    public async Task RevocationReadOnlyAndRotationNeverSilentlyPublish()
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        var state = await client.CreateAsync(Code());
        var profile = new SyncedConnection(Id(), "Test", "host.test");
        state.Upsert(profile);
        var preview = state.PreviewPublication(profile.Id);
        state = await client.CreateCollectionAsync(state, "root", "Team", Code());
        var collection = Assert.Single(state.Collections);
        string id = collection.Id;
        var folder = drive.Folders[collection.FolderId];
        int uploads = drive.Uploads;
        drive.DeniedFolder = folder.Id;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.OpenCollectionAsync(state, id));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        drive.DeniedFolder = null;
        drive.Folders[folder.Id] = folder with { Trashed = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.OpenCollectionAsync(state, id));
        drive.Folders[folder.Id] = folder with { MimeType = "text/plain" };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.OpenCollectionAsync(state, id));
        drive.Folders[folder.Id] = folder with { Capabilities = new(false, false) };
        Assert.False((await client.OpenCollectionAsync(state, id)).CanEdit);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PublishConnectionAsync(state, id, preview));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CreateCollectionAsync(state, folder.Id, "New", Code()));
        drive.Folders[folder.Id] = folder;
        drive.Add(drive.Items.Last().Envelope with { Epoch = 2 }, folder.Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.PublishConnectionAsync(state, id, preview));
        Assert.Equal(uploads, drive.Uploads);
    }

    [Fact]
    public async Task RejectsPrivateMetadataAndCrossVaultIdsInTeamSnapshots()
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        var state = await client.CreateAsync(Code());
        state = await client.CreateCollectionAsync(state, "root", "Test", Code());
        var team = Assert.Single(state.Collections);
        string id = team.Id;
        var link = state.ReadLink(id);
        var profile = new SyncedConnection(Id(), "Other", "private.test");
        state.Upsert(profile);
        var data = VaultSnapshot.Empty(team.Id);
        async Task Reject()
        {
            var bad = drive.Add(VaultCrypto.Encrypt(Wire.Encode(data), Convert.FromBase64String(link.Key),
                "snapshot", team.Id, 1, Id(), 1), team.FolderId);
            await Assert.ThrowsAsync<InvalidDataException>(() => client.OpenCollectionAsync(state, team.Id));
            drive.Items.Remove(bad);
        }
        data.CollectionKeys[Id()] = "synthetic";
        await Reject();
        data.CollectionKeys.Clear();
        data.PrivateBindings[Id()] = Id();
        await Reject();
        data.PrivateBindings.Clear();
        foreach (var type in new[] { "ConfigField", "ConfigValue", "Host", "DriveIdentityBinding", "CollectionLink" })
        {
            data.Write(type + ":" + Id(), null, Id());
            await Reject();
            data.Records.Clear();
        }
        data.Write("Connection:" + profile.Id, new(profile.Id, 0, []), Id());
        await Reject();
    }

    [Fact]
    public async Task ValidatesMembershipScopeAndRequiresPersonalAccount()
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.JoinCollectionAsync(SyncState.CreateLocal(), "root", Code()));
        var state = await client.CreateAsync(Code());
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateCollectionAsync(state, "root", " ", Code()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CreateCollectionAsync(state, "root", new string('n', 121), Code()));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.JoinCollectionAsync(state, "appDataFolder", Code()));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.JoinCollectionAsync(state, "root", Code()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.OpenCollectionAsync(state, Id()));
        Assert.Throws<InvalidOperationException>(() => state.PreviewPublication(Id()));
        drive.Add(drive.Items.First().Envelope, "root");
        await Assert.ThrowsAsync<InvalidDataException>(() => client.JoinCollectionAsync(state, "root", Code()));
    }
}
