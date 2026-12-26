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
        var view = await KubernetesWindow.ReadImport(source, new KubeProfiles(folder.Root).Import);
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
        await Assert.ThrowsAsync<InvalidDataException>(() => KubernetesWindow.ReadImport(memory, _ => throw new InvalidOperationException()));
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse(new string(' ', KubeConfig.MaxBytes + 1)));
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse(new string('[', 23) + "0" + new string(']', 23)));
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse("[]"));
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse("{}"));
        Assert.Throws<FormatException>(() => KubeConfig.Parse(Config.Replace("Q0E=", "invalid*")));
        Assert.ThrowsAny<Exception>(() => KubeConfig.Parse(Config + "\n---\nkind: Config"));
    }

    [Theory]
    [InlineData("null")]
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
