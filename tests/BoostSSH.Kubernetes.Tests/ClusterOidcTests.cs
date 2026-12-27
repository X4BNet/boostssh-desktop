using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class ClusterOidcTests
{
    private sealed class Issuer(string response, HttpStatusCode status) : HttpMessageHandler
    {
        internal int Attempts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://login.example.invalid", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            HttpResponseMessage Json(string text, HttpStatusCode code = HttpStatusCode.OK) =>
                new(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
            switch (request.RequestUri.AbsolutePath)
            {
                case "/.well-known/openid-configuration":
                    return Json("""
                        {
                          "issuer":"https://login.example.invalid",
                          "authorization_endpoint":"https://login.example.invalid/sign-in",
                          "token_endpoint":"https://login.example.invalid/token",
                          "jwks_uri":"https://login.example.invalid/keys"
                        }
                        """);
                case "/keys":
                    return Json("""{"keys":[]}""");
                case "/token":
                    Attempts++;
                    Assert.Equal(HttpMethod.Post, request.Method);
                    var data = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
                    Assert.Equal("refresh_token", data["grant_type"]);
                    Assert.Equal("sample", data["refresh_token"]);
                    return Json(response, status);
                default: throw new InvalidOperationException("Unexpected discovery URL.");
            }
        }
    }

    private static ClusterContext Sample => new("dev", "default", "https://api.example.invalid", null, null, null, null)
    {
        Oidc = new ClusterOidc("https://login.example.invalid", "desktop", "openid offline_access", "sample")
    };

    [Theory]
    [InlineData("invalid_grant", "new sign-in")]
    [InlineData("invalid_client", "refresh failed")]
    public async Task SilentRenewalNeverLaunchesABrowserOrLeaksProviderDiagnostics(string code, string expected)
    {
        using var source = new Issuer(JsonSerializer.Serialize(new { error = code, error_description = "private diagnostics" }),
            HttpStatusCode.BadRequest);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => ClusterOidc.Authenticate(Sample, false,
            TestContext.Current.CancellationToken, source, _ => throw new InvalidOperationException("No browser expected.")));
        Assert.Equal(1, source.Attempts);
        Assert.Contains(expected, failure.Message);
        Assert.DoesNotContain("private", failure.Message);
    }

    [Fact]
    public async Task ARefreshReturningOnlyAnAccessTokenCannotBeUsedAsAClusterIdentity()
    {
        using var source = new Issuer("""{"access_token":"unrelated","token_type":"Bearer","expires_in":3600}""",
            HttpStatusCode.OK);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => ClusterOidc.Authenticate(Sample, false,
            TestContext.Current.CancellationToken, source, _ => throw new InvalidOperationException("No browser expected.")));
        Assert.Equal(1, source.Attempts);
        Assert.Contains("new sign-in", failure.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InteractiveLoginPromptsOnceAndCancellationNeverCallsTheTokenEndpointAgain(bool hasRefresh)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        using var browser = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var source = new Issuer("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);
        Task<HttpResponseMessage>? callback = null;
        void Deny(Uri url)
        {
            Assert.Equal("https://login.example.invalid/sign-in", url.GetLeftPart(UriPartial.Path));
            var fields = HttpUtility.ParseQueryString(url.Query);
            Assert.Equal("S256", fields["code_challenge_method"]);
            Assert.False(string.IsNullOrWhiteSpace(fields["code_challenge"]));
            var local = new Uri(fields["redirect_uri"]!);
            Assert.Equal("127.0.0.1", local.Host);
            Assert.Equal("/callback", local.AbsolutePath);
            Assert.Null(callback);
            callback = browser.GetAsync(new Uri(local, "?error=access_denied&state=" + Uri.EscapeDataString(fields["state"]!)), lifetime.Token);
        }

        var profile = hasRefresh ? Sample : Sample with { Oidc = Sample.Oidc! with { Refresh = null } };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ClusterOidc.Authenticate(profile, true, lifetime.Token, source, Deny));
        Assert.Contains("sign-in failed", error.Message);
        Assert.NotNull(callback);
        using var completed = await callback;
        Assert.True(completed.IsSuccessStatusCode);
        Assert.Equal(hasRefresh ? 1 : 0, source.Attempts);
    }
}
