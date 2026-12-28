using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

internal sealed class TestFolder : IDisposable
{
    internal string Root { get; } = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, "fixture-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(Root, true);
}

public sealed class KubeConfigTests
{
    internal const string Config = """
        apiVersion: v1
        kind: Config
        clusters:
        - name: north
          cluster:
            server: https://api.example.invalid:6443/
            certificate-authority-data: Q0E=
            insecure-skip-tls-verify: false
        - name: south
          cluster: { server: 'https://other.example.invalid' }
        users:
        - name: tokenUser
          user:
            token: synthetic-token
            extensions: [{ignored: test}]
        - name: clientUser
          user:
            client-certificate-data: Q0VSVA==
            client-key-data: S0VZ
        contexts:
        - name: Test
          context: {user: tokenUser, cluster: north, namespace: dev}
        - name: Other
          context: {user: clientUser, cluster: south}
        current-context: Test
        """;

    internal static LocalProfile Profile()
    {
        var config = KubeConfig.Parse(Config);
        return new(Guid.NewGuid(), "Test profile", config, config.Current, "dev", Release.Auto);
    }

    [Fact]
    public async Task ValidConfigYieldsOneMinimalIsolatedJsonDocumentPerContext()
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("\ufeff" + Config));
        using var folder = new TestFolder();
        var view = await KubernetesWindow.ReadImport(source, new KubeProfiles(folder.Root).Import, TestContext.Current.CancellationToken);
        Assert.Equal("Test", view.Context);
        var config = KubeConfig.Parse(Config);
        Assert.Equal("Test", config.Current);
        Assert.Equal(2, config.Contexts.Length);
        var context = config.Contexts[0];
        Assert.Equal("Test", context.ToString());
        Assert.Equal("dev", context.Namespace);
        Assert.Equal("https://api.example.invalid:6443", context.Server);
        var selected = Encoding.UTF8.GetString(context.ForClient("new-namespace"));
        Assert.DoesNotContain("ignored", selected);
        Assert.DoesNotContain("other.example", selected);
        Assert.DoesNotContain("client-key-data", selected);
        using var document = JsonDocument.Parse(selected);
        Assert.Equal("selected", document.RootElement.GetProperty("current-context").GetString());
        var emitted = Assert.Single(KubeConfig.Parse(selected).Contexts);
        Assert.Equal("new-namespace", emitted.Namespace);
        Assert.Equal("synthetic-token", emitted.Token);

        var other = config.Contexts[1];
        Assert.Equal("default", other.Namespace);
        string certificate = Encoding.UTF8.GetString(other.ForClient("qa"));
        Assert.Contains("client-key-data", certificate);
        Assert.DoesNotContain("synthetic-token", certificate);
        Assert.Null(other.Authority);
        Assert.Null(other.Token);
        Assert.Equal("Test", KubeConfig.Parse(Config.Replace("current-context: Test", "")).Current);
    }

    [Theory]
    [InlineData("token: synthetic-token", "exec: {command: command} ")]
    [InlineData("token: synthetic-token", "auth-provider: {name: test}")]
    [InlineData("token: synthetic-token", "tokenFile: local-path")]
    [InlineData("token: synthetic-token", "client-key: local-path")]
    [InlineData("token: synthetic-token", "token: invalid whitespace")]
    [InlineData("token: synthetic-token", "token: \"ab\\ncd\"")]
    [InlineData("client-key-data: S0VZ", "")]
    [InlineData("client-certificate-data: Q0VSVA==", "")]
    [InlineData("insecure-skip-tls-verify: false", "insecure-skip-tls-verify: true")]
    [InlineData("insecure-skip-tls-verify: false", "insecure-skip-tls-verify: maybe")]
    [InlineData("insecure-skip-tls-verify: false", "proxy-url: 'https://proxy.example.invalid'")]
    [InlineData("certificate-authority-data: Q0E=", "certificate-authority: local-path")]
    [InlineData("https://api.example.invalid:6443/", "http://api.example.invalid")]
    [InlineData("https://api.example.invalid:6443/", "https://test@api.example.invalid")]
    [InlineData("https://api.example.invalid:6443/", "https://api.example.invalid?q")]
    [InlineData("https://api.example.invalid:6443/", "https://api.example.invalid#fragment")]
    [InlineData("https://api.example.invalid:6443/", "invalid")]
    [InlineData("user: tokenUser,", "user: missing,")]
    [InlineData("cluster: north,", "cluster: missing,")]
    [InlineData("name: Other", "name: Test")]
    [InlineData("name: Other", "name: ''")]
    [InlineData("cluster: south", "cluster: north, cluster: south")]
    [InlineData("cluster: south", "cluster: !something south")]
    [InlineData("cluster: south", "cluster: &reference south")]
    [InlineData("cluster: south", "cluster: *reference")]
    public void SharedConfigsCannotInvokeCodeReadFilesOrDisableVerification(string old, string replacement)
    {
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse(Config.Replace(old, replacement)));
    }

    [Fact]
    public async Task RejectOversizedNestedInvalidOrAmbiguousData()
    {
        using var memory = new MemoryStream(new byte[KubeConfig.MaxBytes + 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => KubernetesWindow.ReadImport(memory,
            _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse(new string(' ', KubeConfig.MaxBytes + 1)));
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse(new string('[', 23) + "0" + new string(']', 23)));
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse("[]"));
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse("{}"));
        Assert.Throws<FormatException>(() => KubeConfig.Parse(Config.Replace("Q0E=", "invalid*")));
        Assert.ThrowsAny<Exception>(() => KubeConfig.Parse(Config + "\n---\nkind: Config"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("Null")]
    [InlineData("NULL")]
    [InlineData("~")]
    [InlineData("")]
    public void NullUsersAndContextFieldsUseDefaults(string missing)
    {
        var config = KubeConfig.Parse($$"""
            clusters:
            - name: north
              cluster: {server: 'https://example.invalid'}
            users: {{missing}}
            contexts:
            - name: Test
              context: {cluster: north, user: {{missing}}, namespace: {{missing}}}
            - name: Quoted
              context: {cluster: north, namespace: "null"}
            """);
        Assert.Equal("default", config.Contexts[0].Namespace);
        Assert.Equal("null", config.Contexts[1].Namespace);
    }

    [Fact]
    public void ClusterHintsAreAcceptedButExcludedFromTheClientConfig()
    {
        var config = KubeConfig.Parse(Config.Replace("insecure-skip-tls-verify: false",
            "disable-compression: true\n    extensions: [{name: display-only}]"));
        var client = Encoding.UTF8.GetString(config.Contexts[0].ForClient("dev"));
        Assert.DoesNotContain("disable-compression", client);
        Assert.DoesNotContain("display-only", client);
        Assert.Equal(config.Contexts[0].Server, Assert.Single(KubeConfig.Parse(client).Contexts).Server);
    }

    [Fact]
    public void ManyContextsSharingOneUserCannotExceedTheExpandedProfileLimit()
    {
        var yaml = new StringBuilder("clusters: [{name: north, cluster: {server: 'https://api.example.invalid'}}]\n")
            .Append("users: [{name: shared, user: {token: ").Append('a', 16384).Append("}}]\ncontexts:\n");
        for (int i = 0; i < 1024; i++)
            yaml.Append("- name: ctx").Append(i).Append("\n  context: {cluster: north, user: shared}\n");
        Assert.True(yaml.Length < KubeConfig.MaxBytes);
        var error = Assert.Throws<InvalidDataException>(() => KubeConfig.Parse(yaml.ToString()));
        Assert.Contains("Expanded contexts", error.Message);
    }

    [Fact]
    public void OversizedImportClearsTheInputAndLeavesNoSavedProfiles()
    {
        using var tmp = new TestFolder();
        var profiles = new KubeProfiles(tmp.Root);
        var data = new byte[KubeConfig.MaxBytes + 1];
        Array.Fill(data, (byte)'x');
        var error = Assert.Throws<InvalidDataException>(() => profiles.Import(data));
        Assert.Contains("2 MiB", error.Message);
        Assert.False(data.AsSpan().ContainsAnyExcept((byte)0));
        Assert.Empty(profiles.List());
    }

    [Fact]
    public void SavingGroupAssignmentsRequiresACatalogAndPreservesTheDraftOnFailure()
    {
        using var tmp = new TestFolder();
        var profiles = new KubeProfiles(tmp.Root);
        var draft = profiles.Import(Encoding.UTF8.GetBytes(Config));
        var edit = new KubeEdit(draft.Id, draft.Name, draft.Context, draft.Namespace, draft.Pin);
        foreach (var grouped in new[] { edit with { GroupIds = ["existing"] }, edit with { NewGroupNames = ["Team"] } })
        {
            var error = Assert.Throws<InvalidDataException>(() => profiles.Save(grouped));
            Assert.Contains("group catalog", error.Message);
            Assert.Empty(profiles.List());
        }
        Assert.Equal(draft.Id, Assert.Single(profiles.Save(edit)).Id);
    }

    [Fact]
    public void LinuxProfileStorageRejectsSharedOrRedirectedDirectories()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tmp = new TestFolder();
        var path = Path.Combine(tmp.Root, "kubernetes");
        var shared = Directory.CreateDirectory(path);
        shared.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead;
        Assert.Throws<IOException>(() => new LocalProfiles(tmp.Root));
        shared.Delete();
        var target = Directory.CreateDirectory(Path.Combine(tmp.Root, "target"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateSymbolicLink(path, target.FullName);
        Assert.Throws<IOException>(() => new LocalProfiles(tmp.Root));
        Assert.Empty(target.EnumerateFileSystemInfos());
    }

    [Fact]
    public void ExplicitNullNamespaceIsNotANamespaceNamedNull()
    {
        var config = KubeConfig.Parse(Config.Replace("namespace: dev", "namespace: null"));
        Assert.Equal("default", config.Contexts[0].Namespace);
    }

    [Fact]
    public void AnonymousAuthDoesNotPickUpUnrelatedCredentials()
    {
        var config = KubeConfig.Parse(Config.Replace("user: tokenUser, ", ""));
        Assert.Null(config.Contexts[0].Token);
        Assert.Equal("{}", JsonDocument.Parse(config.Contexts[0].ForClient("default"))
            .RootElement.GetProperty("users")[0].GetProperty("user").GetRawText());
    }

    [Fact]
    public void ProtectedNullCatalogLoadsAsAnEmptyCollection()
    {
        using var tmp = new TestFolder();
        var store = new LocalProfiles(tmp.Root);
        var path = Path.Combine(store.Folder, "profiles.dat");
        using (var protection = BoostSSH.Protection.ProfileProtection.Open(tmp.Root, path))
            File.WriteAllBytes(path, protection.Protect("null"u8.ToArray()));
        Assert.Empty(store.Load());
    }

    [Fact]
    public void AccountStorageIsProtectedAndFailsClosedOnCorruption()
    {
        using var tmp = new TestFolder();
        var store = new LocalProfiles(tmp.Root);
        Assert.Empty(store.Load());
        var profile = Profile();
        store.Save([profile]);
        var reopened = new LocalProfiles(tmp.Root);
        var result = Assert.Single(reopened.Load());
        Assert.Equal("Test profile", result.ToString());
        Assert.Equal(profile.Selected.Token, result.Selected.Token);
        var file = Assert.Single(Directory.GetFiles(store.Folder));
        var bytes = File.ReadAllBytes(file);
        Assert.DoesNotContain("synthetic-token", Encoding.UTF8.GetString(bytes));
        bytes[^1] ^= 0xff;
        File.WriteAllBytes(file, bytes);
        Assert.Throws<CryptographicException>(() => reopened.Load());
    }
}
