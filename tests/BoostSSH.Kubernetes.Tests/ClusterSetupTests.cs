using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

// Avalonia's headless application owns process-wide state during initialization
// and teardown. Exercise the live credential store in a stable test host,
// including concurrent operations within a test.
[CollectionDefinition(DisableParallelization = true)]
public sealed class ClusterProtectionCollection;

[Collection(typeof(ClusterProtectionCollection))]
public sealed class ClusterSetupTests
{
    private static ClusterContext Sample => new("dev", "default", "https://example.invalid", null, "fixture-token", null, null);
    private static byte[] Encode(ClusterSetup request) => JsonSerializer.SerializeToUtf8Bytes(request);
    private static string Token(long exp) => "fixture." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { exp })).TrimEnd('=') + ".fixture";

    [Fact]
    public async Task ImportedFilesAreBoundedStrictUtf8AndMayBeCancelled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var text = new MemoryStream(Encoding.UTF8.GetBytes("\uFEFFkind: Config"));
        Assert.Equal("kind: Config", await KubernetesWindow.ReadText(text, ct));
        await using var malformed = new MemoryStream([0xff, 0xf8, 0xff]);
        await Assert.ThrowsAsync<DecoderFallbackException>(() => KubernetesWindow.ReadText(malformed, ct));
        await using var oversized = new MemoryStream(new byte[KubeConfig.MaxBytes + 20]);
        await Assert.ThrowsAsync<InvalidDataException>(() => KubernetesWindow.ReadText(oversized, ct));
        Assert.Equal(KubeConfig.MaxBytes + 1, oversized.Position);
        oversized.Position = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => KubernetesWindow.ReadText(oversized, new CancellationToken(true)));
        Assert.Equal(0, oversized.Position);
    }

    [Fact]
    public void MixedPreviewSkipsExternalProgramsAndKeepsVerifiedSiblings()
    {
        Assert.True(KubernetesWindow.ConfigName("config"));
        Assert.True(KubernetesWindow.ConfigName("test.YAML"));
        Assert.False(KubernetesWindow.ConfigName("hidden.yaml.exe"));
        var issues = new List<string>();
        var yaml = KubeConfigTests.Config.Replace("token: synthetic-token", "exec: { command: ignored }");
        var preview = KubeConfig.Preview(yaml, issues);
        Assert.Equal("Other", preview.Current);
        Assert.Equal("Other", Assert.Single(preview.Contexts).Name);
        Assert.Contains("plugins", Assert.Single(issues));
        Assert.DoesNotContain("ignored", issues[0]);
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse(yaml));
        var empty = KubeConfig.Preview(yaml.Replace("client-key-data: S0VZ", "client-key-data: '!'"), []);
        Assert.Empty(empty.Contexts);
    }

    [Fact]
    public void ValidateRestrictsTlsOverridesAndDoesNotPersistUntrustedFlags()
    {
        var context = Sample with { TlsName = "api.example.invalid" };
        var setup = new ClusterSetup(context);
        Assert.Equal(context, setup.Validate());
        Assert.Contains("tls-server-name", Encoding.UTF8.GetString(context.ForClient("default")));
        foreach (var name in new[] { "user@example.invalid", "h:443", new string('x', 254) })
            Assert.Throws<InvalidDataException>(() => new ClusterSetup(Sample with { TlsName = name }).Validate());
        var insecure = Sample with { Insecure = true };
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(insecure).Validate());
        var manual = new ClusterSetup(insecure, AllowUnverified: true);
        Assert.Contains("Warning", manual.Validate().AuthStatus);
        Assert.Throws<InvalidDataException>(() => (manual with { Replace = Guid.NewGuid() }).Validate());
        Assert.Throws<InvalidDataException>(() => (manual with { Context = insecure with { TlsName = "example.invalid" } }).Validate());
        Assert.Throws<InvalidDataException>(() => (manual with { Context = insecure with { Authority = "configured" } }).Validate());
        var oidc = new ClusterOidc("https://auth.example.invalid", "desktop", "openid");
        Assert.Throws<InvalidDataException>(() => (manual with { Context = insecure with { Oidc = oidc } }).Validate());
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(Sample with { Oidc = oidc }).Validate());
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(Sample with { Name = "one\ntwo" }).Validate());
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(Sample with { Name = new string('x', 513) }).Validate());
        Assert.Throws<InvalidDataException>(() => KubeConfig.Parse(Encoding.UTF8.GetString(insecure.ForClient("dev"))));
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(Sample with { Name = " " }).Validate());
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(Sample with { Key = "YQ==" }).Validate());
    }

    [Fact]
    public void EncryptedPemIsCheckedAndTokenExpiryIsMetadataOnly()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pem = key.ExportEncryptedPkcs8PrivateKeyPem("fixture", new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 12000));
        string Enc(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        string certificate = Enc(cert.ExportCertificatePem());
        var context = Sample with { Token = null, Authority = certificate, Certificate = certificate, Key = Enc(pem) };
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(context, KeyPassword: "wrong").Validate());
        var checkedPem = new ClusterSetup(context, KeyPassword: "fixture").Validate();
        Assert.Contains("expires", checkedPem.AuthStatus);
        Assert.NotNull(checkedPem.ExpiresAt);
        Assert.Equal(checkedPem, new ClusterSetup(checkedPem).Validate());
        Assert.Contains("expired", (Sample with { Token = Token(100) }).AuthStatus);
        Assert.Null((Sample with { Token = "a.***.b" }).ExpiresAt);
        Assert.Null((Sample with { Token = "a.e30.b" }).ExpiresAt);
        Assert.Contains("No credentials", (Sample with { Token = null }).AuthStatus);
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(Sample with { Authority = Enc("invalid") }).Validate());
    }

    [Fact]
    public void ClientCertificatesMustMatchTheSelectedPrivateKey()
    {
        using var signing = ECDsa.Create();
        using var unrelated = ECDsa.Create();
        var request = new CertificateRequest("CN=client", signing, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        string Enc(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        var profile = Sample with { Token = null, Certificate = Enc(certificate.ExportCertificatePem()),
            Key = Enc(signing.ExportPkcs8PrivateKeyPem()) };
        Assert.Contains("Client certificate", new ClusterSetup(profile).Validate().AuthStatus);
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(profile with { Key = Enc(unrelated.ExportPkcs8PrivateKeyPem()) }).Validate());
        Assert.Throws<InvalidDataException>(() => new ClusterSetup(profile with { Oidc = new ClusterOidc("https://auth.example.invalid", "desktop", "openid") }).Validate());
    }

    [Fact]
    public Task ProtectedCredentialsDoNotCrossTheUiOrOutliveTheWindow() =>
        WizardProfileProcess.Check(CheckProtectionLifetime);

    internal static async Task CheckProtectionLifetime(CancellationToken ct)
    {
        using var tmp = new TestFolder();
        var profiles = new KubeProfiles(tmp.Root);
        var request = new ClusterSetup(Sample, Passphrase: "fixture");
        var raw = Encode(request);
        var view = profiles.Create(raw);
        Assert.False(view.Locked);
        Assert.False(raw.AsSpan().ContainsAnyExcept((byte)0));
        Assert.DoesNotContain("fixture", JsonSerializer.Serialize(view));
        var disk = new LocalProfiles(tmp.Root);
        var stored = Assert.Single(disk.Load());
        Assert.NotNull(stored.Protection);
        Assert.Null(stored.Selected.Token);
        Assert.Equal("fixture-token", (await profiles.ResolveCredentialsAsync(stored, ct)).Selected.Token);
        profiles.Close();
        Assert.True(Assert.Single(profiles.List()).Locked);
        await Assert.ThrowsAsync<InvalidDataException>(() => profiles.ResolveCredentialsAsync(stored, ct));
        var wrong = "wrong"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => profiles.Unlock(view.Id, wrong));
        Assert.False(wrong.AsSpan().ContainsAnyExcept((byte)0));
        Assert.False(profiles.Unlock(view.Id, "fixture"u8.ToArray()).Locked);
        Assert.Throws<InvalidDataException>(() => profiles.Create(Encode(request with { Replace = view.Id })));
        profiles.Create(Encode(new ClusterSetup(Sample with { Token = "new" }, view.Id)));
        var changed = Assert.Single(disk.Load());
        Assert.NotNull(changed.Protection);
        Assert.Equal("new", (await profiles.ResolveCredentialsAsync(changed, ct)).Selected.Token);
        profiles.Close();
    }

    [Fact]
    public void ReplacementMustMatchAndPreservesSettings()
    {
        using var tmp = new TestFolder();
        var profiles = new KubeProfiles(tmp.Root);
        var initial = profiles.Create(Encode(new ClusterSetup(Sample)));
        Assert.False(profiles.Unlock(initial.Id, []).Locked);
        profiles.Save(new(initial.Id, "Favourite", initial.Context, "new", initial.Pin));
        var changed = new ClusterSetup(Sample with { Token = "second" }, initial.Id);
        var saved = profiles.Create(Encode(changed));
        Assert.Equal("Favourite", saved.Name);
        Assert.Equal("new", saved.Namespace);
        Assert.Equal("second", Assert.Single(new LocalProfiles(tmp.Root).Load()).Selected.Token);
        foreach (var bad in new[] { changed with { Replace = Guid.NewGuid() }, changed with { Context = Sample with { Name = "other" } },
            changed with { Context = Sample with { Server = "https://other.invalid" } } })
            Assert.Throws<InvalidDataException>(() => profiles.Create(Encode(bad)));
        Assert.Throws<InvalidDataException>(() => profiles.Create(new byte[KubeConfig.MaxBytes + 1]));
        Assert.Throws<InvalidDataException>(() => profiles.Create([0]));
    }

    [Fact]
    public async Task OpenIdRequiresExplicitConfigurationAndRefreshGrantsStayInTheBroker()
    {
        using var tmp = new TestFolder();
        var oidc = new ClusterOidc("https://auth.example.invalid", "client", "openid offline_access");
        var request = new ClusterSetup(Sample with { Token = null, Oidc = oidc });
        foreach (var bad in new[] { oidc with { Issuer = "http://auth.example.invalid" }, oidc with { ClientId = "" },
            oidc with { ClientId = "invalid\n" }, oidc with { Scopes = "openid\n" }, oidc with { Scopes = " " },
            oidc with { Issuer = "https://user@auth.example.invalid" }, oidc with { Scopes = "email" }, oidc with { Refresh = "bad" } })
            Assert.Throws<InvalidDataException>(() => new ClusterSetup(request.Context with { Oidc = bad }).Validate());
        int logins = 0;
        using var release = new SemaphoreSlim(0);
        var profiles = new KubeProfiles(tmp.Root)
        {
            SignIn = async (c, ct) =>
            {
                Interlocked.Increment(ref logins);
                await release.WaitAsync(ct);
                return c with { Token = Token(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()), Oidc = oidc with { Refresh = "refresh-grant" } };
            }
        };
        var view = profiles.Create(Encode(request));
        Assert.Contains("OpenID", view.Selected.AuthStatus);
        var profile = Assert.Single(new LocalProfiles(tmp.Root).Load());
        var ct = TestContext.Current.CancellationToken;
        var first = profiles.ResolveCredentialsAsync(profile, ct);
        var second = profiles.ResolveCredentialsAsync(profile, ct);
        release.Release(2);
        foreach (var result in await Task.WhenAll(first, second))
        {
            Assert.NotNull(result.Selected.Token);
            Assert.Null(result.Selected.Oidc);
        }
        Assert.Equal(1, logins);
        Assert.Equal("refresh-grant", Assert.Single(new LocalProfiles(tmp.Root).Load()).Selected.Oidc!.Refresh);
        Assert.DoesNotContain("refresh-grant", JsonSerializer.Serialize(profiles.List()));
        profiles.Remove(view.Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => profiles.ResolveCredentialsAsync(profile, ct));
    }

    [Fact]
    public async Task BrowserCallbackOnlyAcceptsTheCorrectLoopbackEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/callback");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = ClusterOidc.CallbackAsync(listener, redirect, timeout.Token);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var invalid = await client.GetAsync(new Uri(redirect, "/wrong"), timeout.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var wrongMethod = await client.PostAsync(new Uri(redirect, "?code=fixture"), null, timeout.Token);
        Assert.Equal(HttpStatusCode.BadRequest, wrongMethod.StatusCode);
        using var wrongHost = new HttpRequestMessage(HttpMethod.Get, new Uri(redirect, "?code=fixture"));
        wrongHost.Headers.Host = "unrelated.invalid";
        using var rejected = await client.SendAsync(wrongHost, timeout.Token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.False(received.IsCompleted);
        using var valid = await client.GetAsync(new Uri(redirect, "?code=fixture"), timeout.Token);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.Equal(redirect.AbsoluteUri + "?code=fixture", await received);
    }

    [AvaloniaFact]
    public async Task ManualSetupAndPastePreviewCreateIndependentProfiles()
    {
        using var folder = new TestFolder();
        var profiles = new KubeProfiles(folder.Root);
        var window = new KubernetesWindow(profiles) { Width = 600 };
        window.Show();
        try
        {
            T Find<T>(Window w, string id) where T : Control => w.GetVisualDescendants().OfType<T>()
                .Single(c => AutomationProperties.GetAutomationId(c) == "Kube." + id);
            void Click(Window w, string id)
            {
                Find<Button>(w, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }
            Dispatcher.UIThread.RunJobs();
            Click(window, "Setup");
            var setup = Assert.Single(window.OwnedWindows);
            Find<TextBox>(setup, "Paste").Text = KubeConfigTests.Config.Replace("client-key-data: S0VZ", "client-key-data: invalid*");
            Click(setup, "Preview");
            Assert.True(Find<Button>(setup, "Create").IsEnabled);
            Click(setup, "Manual");
            var auth = Find<ComboBox>(setup, "Authentication");
            auth.SelectedIndex = 1;
            auth.SelectedIndex = 2;
            auth.SelectedIndex = 0;
            Click(setup, "Back");
            Click(setup, "Manual");
            Find<TextBox>(setup, "ManualName").Text = "Manual";
            Find<TextBox>(setup, "ManualServer").Text = "https://api.example.invalid";
            Find<TextBox>(setup, "Token").Text = "manual-token";
            Click(setup, "Create");
            for (var i = 0; i < 100 && setup.IsVisible; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.False(setup.IsVisible);
            Assert.Equal("Manual", Assert.Single(profiles.List()).Name);
        }
        finally { window.Close(); }
    }
}
