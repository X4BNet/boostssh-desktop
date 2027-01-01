using System.Text;
using BoostSSH.Sync;
using Google.Apis.Auth.OAuth2.Responses;

namespace BoostSSH.Tests;

public sealed class ProfileTests
{
    [Theory]
    [InlineData(" x@y ","x","y",22)]
    [InlineData("[fe80::1%en0]:2222","","fe80::1%en0",2222)]
    [InlineData("host:32","","host",32)]
    [InlineData("::1","","::1",22)]
    [InlineData("alice@[::a]","alice","::a",22)]
    public void EndpointRoundTrip(string raw,string user,string host,int port)
    {
        var ep = Endpoint.Parse(raw,22);
        Assert.Equal(new Endpoint(user,host,port),ep);
        Assert.Equal(ep,Endpoint.Parse(ep.ToString(),22));
        Assert.Equal((host.Contains(':')?"["+host+"]":host)+(port==22?"":":"+port), App.Canonical(host,port));
    }

    [Theory]
    [InlineData("")]
    [InlineData("foo bar")]
    [InlineData("foo\nbar")]
    [InlineData("ssh://host")]
    [InlineData("alice:secret@test")]
    [InlineData("@h")]
    [InlineData("a@b@c")]
    [InlineData("[abcd]")]
    [InlineData("[]")]
    [InlineData("[::1]x")]
    [InlineData("1:2:3")]
    [InlineData("h:")]
    [InlineData("h:-5")]
    [InlineData("h:99999")]
    [InlineData("a@")]
    [InlineData("::1%")]
    [InlineData("fe80::1%en0:2222")]
    [InlineData("[fe80::1%zone:22]")]
    [InlineData("fe80::1%zone%zone")]
    [InlineData("[fe80::1%%2]")]
    [InlineData("x]")]
    public void RejectBadEndpoints(string raw) => Assert.Throws<FormatException>(()=>Endpoint.Parse(raw,22));

    [Fact]
    public void EquivalentProfileDirectoryNamesUseTheSameSupervisor()
    {
        string folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ProfileOne"));
        string id = Paths.InstanceIdFor(folder);
        Assert.Equal(id, Paths.InstanceIdFor(Path.GetFullPath(folder + Path.DirectorySeparatorChar)));
        Assert.Equal(id, Paths.InstanceIdFor(Path.GetFullPath(folder + Path.AltDirectorySeparatorChar)));
        Assert.NotEqual(id, Paths.InstanceIdFor(folder + "2"));
        Assert.Equal(OperatingSystem.IsWindows(), id == Paths.InstanceIdFor(folder.ToLowerInvariant()));
    }

    [Fact]
    public void ProfileOverridesStayExplicitForBothDistributions()
    {
        static string UnexpectedLookup() => throw new InvalidOperationException();
        string path = Path.Combine(Path.GetTempPath(), "A", "..", "BoostSSH override");
        foreach (var family in new string?[] { null, "Example.Store_0123456789abc" })
            Assert.Equal(Path.GetFullPath(path), Paths.ResolveRoot(path, family, UnexpectedLookup));

        var portable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "BoostSSH");
        Assert.Equal(portable, Paths.ResolveRoot(null, null, UnexpectedLookup));
        Assert.Equal(portable, Paths.ResolveRoot("relative", null, UnexpectedLookup));
        Assert.Equal(Environment.GetEnvironmentVariable("BOOSTSSH_DATA_DIR"), Paths.Root);
        if (OperatingSystem.IsLinux()) Assert.False(Paths.IsPackaged);
    }

    [Fact]
    public void MissingRedirectionCannotSilentlyOpenThePortableProfile()
    {
        const string family = "Example.Store_0123456789abc";
        foreach (string wrong in new[] { Path.GetTempPath(), Path.Combine("Packages", family, "LocalState"),
                     Path.Combine(Path.GetTempPath(), "OtherFamily", "LocalState") })
            Assert.Throws<IOException>(() => Paths.ResolveRoot(null, family, () => wrong));
        Assert.Throws<UnauthorizedAccessException>(() =>
            Paths.ResolveRoot(null, family, () => throw new UnauthorizedAccessException()));
    }

    [Fact]
    public void PackageKeepsASeparateWriterAndSupervisorAcrossUpdates()
    {
        const string family = "Example.Store_0123456789abc";
        using var portable = new ProfileFixture();
        portable.Store.Set("source", "portable");
        string state = Path.Combine(portable.Folder, "Packages", family, "LocalState");
        string packaged = Paths.ResolveRoot("relative", family, () => state);
        Assert.Equal(Path.Combine(state, "BoostSSH"), packaged);
        Assert.NotEqual(Paths.InstanceIdFor(portable.Folder), Paths.InstanceIdFor(packaged));
        using (var store = new Profiles(packaged))
        {
            Assert.Null(store.Get<string>("source"));
            store.Set("source", "store");
            Assert.Throws<IOException>(() => new Profiles(packaged));
        }
        string updated = Paths.ResolveRoot(null, family, () => state + Path.DirectorySeparatorChar);
        Assert.Equal(Paths.InstanceIdFor(packaged), Paths.InstanceIdFor(updated));
        using var reopened = new Profiles(updated);
        Assert.Equal("store", reopened.Get<string>("source"));
        Assert.Equal("portable", portable.Store.Get<string>("source"));
    }

    [Fact]
    public async Task SingleWriterProtectedProfilesAndTokens()
    {
        using var fixture = new ProfileFixture();
        var store = fixture.Store;
        Assert.Throws<IOException>(()=>new Profiles(fixture.Folder));
        var preferences = new Preferences(true,false,true,14,true);
        store.Set("options",preferences);
        Assert.Equal(preferences,store.Get<Preferences>("options"));
        var auth = new RefreshStore(store,"test-client");
        await auth.StoreAsync("user",new TokenResponse { AccessToken="unused", RefreshToken="refresh-secret" });
        await auth.StoreAsync("user",new TokenResponse { AccessToken="other" });
        var cached = await auth.GetAsync<TokenResponse>("user");
        Assert.Null(cached.AccessToken);
        Assert.Equal("refresh-secret",cached.RefreshToken);
        Assert.Null(await auth.GetAsync<string>("user"));
        using var file = new FileStream(Path.Combine(fixture.Folder,"profiles.db"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] db = new byte[file.Length];
        await file.ReadExactlyAsync(db, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("refresh-secret",Encoding.UTF8.GetString(db));
        await auth.DeleteAsync<TokenResponse>("user");
        Assert.Null(await auth.GetAsync<TokenResponse>("user"));
        Assert.Equal(Profiles.TrustKey("ABC",22),Profiles.TrustKey("abc",22));
    }

    [Fact]
    public async Task AccountEditSurvivesRestartAndFailedTransaction()
    {
        using var fixture = new ProfileFixture();
        using var account = new Account(fixture.Store);
        string id = Guid.NewGuid().ToString();
        bool edited = false;
        account.Changed += () => edited = true;
        account.Edit(s=>s.Upsert(new SyncedConnection(id,"Test","example",Username:"alice")));
        Assert.True(edited);
        Assert.Throws<ArgumentException>(()=>account.Edit(s=>s.SetPreference("password","forbidden")));
        await account.BackgroundSync();
        using var next = new Account(fixture.Store);
        Assert.Equal("alice",Assert.Single(next.State.Connections).Username);
        Assert.False(next.State.IsLinked);
        Assert.Equal("no",Account.Failure(new InvalidOperationException("no")));
        Assert.Equal("Cancelled",Account.Failure(new OperationCanceledException()));
        Assert.DoesNotContain("sensitive",Account.Failure(new Exception("sensitive")));
        Assert.Throws<InvalidDataException>(()=>FileActions.Join(".", ".."));
        Assert.Throws<InvalidDataException>(()=>FileActions.Join(".", "foo/bar"));
        Assert.Throws<InvalidDataException>(()=>FileActions.Join(".", ""));
        Assert.Throws<InvalidDataException>(()=>FileActions.Join(".", "\0"));
        Assert.Equal("/home/name",FileActions.Join("/home/","name"));
    }

    [Fact]
    public async Task AtomicWriteAllowsLongDestinationNamesAndCleansUpOnFailure()
    {
        using var fixture = new ProfileFixture();
        string path = Path.Combine(fixture.Folder, new string('x', 220) + ".txt");
        await AtomicFile.Write(path, stream => stream.WriteAsync("saved"u8.ToArray()).AsTask(), false);
        Assert.Equal("saved", File.ReadAllText(path));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AtomicFile.Write(path, _ => throw new OperationCanceledException(), true));
        Assert.Equal("saved", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(fixture.Folder, "*.partial"));
    }

    [Fact]
    public async Task FailedDownloadCannotReplaceExistingFile()
    {
        using var fixture = new ProfileFixture();
        string path = Path.Combine(fixture.Folder,"data.bin");
        await AtomicFile.Write(path, s=>s.WriteAsync(new byte[]{1}).AsTask(),false);
        await Assert.ThrowsAsync<IOException>(()=>AtomicFile.Write(path,s=>Task.CompletedTask,false));
        await Assert.ThrowsAsync<IOException>(()=>AtomicFile.Write(path,s=>throw new IOException(),true));
        Assert.Equal(new byte[]{1},File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(fixture.Folder,"*.partial"));
        await AtomicFile.Write(path, s=>Task.CompletedTask,true);
        Assert.Empty(File.ReadAllBytes(path));
    }
}
