using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Duende.IdentityModel.OidcClient;

namespace BoostSSH.Kubernetes;

internal sealed record ClusterOidc(string Issuer, string ClientId, string Scopes, string? Refresh = null)
{
    public override string ToString() => Issuer;

    internal void Validate()
    {
        if (!Uri.TryCreate(Issuer, UriKind.Absolute, out var issuer) || issuer.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(issuer.UserInfo + issuer.Fragment + issuer.Query) ||
            string.IsNullOrWhiteSpace(ClientId) || ClientId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(Scopes) || Scopes.Any(char.IsControl) || !Scopes.Split(' ').Contains("openid"))
            throw new InvalidDataException("Enter an HTTPS issuer, a client ID and scopes including openid.");
    }

    internal static Task<ClusterContext> SignInAsync(ClusterContext context, CancellationToken token) =>
        Authenticate(context, true, token);

    internal static Task<ClusterContext> RefreshAsync(ClusterContext context, CancellationToken token) =>
        Authenticate(context, false, token);

    internal static async Task<ClusterContext> Authenticate(ClusterContext context, bool interactive, CancellationToken token,
        HttpMessageHandler? backchannel = null, Action<Uri>? launch = null)
    {
        var oidc = context.Oidc!;
        oidc.Validate();
        if (!interactive && string.IsNullOrEmpty(oidc.Refresh))
            throw new InvalidDataException("OpenID Connect requires a new sign-in. Reopen this workspace.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        using var loopback = new TcpListener(IPAddress.Loopback, 0);
        loopback.Start();
        var redirect = new Uri($"http://127.0.0.1:{((IPEndPoint)loopback.LocalEndpoint).Port}/callback");
        using var handler = backchannel ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        var client = new OidcClient(new OidcClientOptions
        {
            Authority = oidc.Issuer, ClientId = oidc.ClientId, Scope = oidc.Scopes,
            RedirectUri = redirect.AbsoluteUri, LoadProfile = false, BackchannelHandler = handler
        });
        string? idToken, refresh;
        if (oidc.Refresh != null)
        {
            var result = await client.RefreshTokenAsync(oidc.Refresh, cancellationToken: ct);
            if (result.IsError && result.Error != "invalid_grant")
                throw new InvalidDataException("OpenID Connect refresh failed. Check the issuer and try again.");
            idToken = result.IsError ? null : result.IdentityToken;
            refresh = result.RefreshToken ?? oidc.Refresh;
        }
        else idToken = refresh = null;
        if (string.IsNullOrWhiteSpace(idToken))
        {
            if (!interactive) throw new InvalidDataException("OpenID Connect requires a new sign-in. Reopen this workspace.");
            // OidcClient owns discovery, PKCE and binding the response to this login.
            var state = await client.PrepareLoginAsync(cancellationToken: ct);
            if (!Uri.TryCreate(state.StartUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("The sign-in endpoint must use HTTPS.");
            ct.ThrowIfCancellationRequested();
            if (launch != null) launch(url);
            else Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            string reply = await CallbackAsync(loopback, redirect, ct);
            var result = await client.ProcessResponseAsync(reply, state, cancellationToken: ct);
            if (result.IsError || string.IsNullOrWhiteSpace(result.IdentityToken))
                throw new InvalidDataException("OpenID Connect sign-in failed. Check your application's redirect URI and scopes.");
            idToken = result.IdentityToken;
            refresh = result.RefreshToken;
        }
        var active = context with { Token = idToken, Oidc = oidc with { Refresh = refresh } };
        if (active.ExpiresAt is not { } expiration || expiration <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("The issuer did not return a current ID token.");
        return active;
    }

    internal static async Task<string> CallbackAsync(TcpListener listener, Uri redirect, CancellationToken ct)
    {
        while (true)
        {
            using var caller = await listener.AcceptTcpClientAsync(ct);
            using var stream = caller.GetStream();
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            read.CancelAfter(TimeSpan.FromSeconds(5));
            var data = new byte[16384];
            try
            {
                int used = 0;
                while (used < data.Length && data.AsSpan(0, used).IndexOf("\r\n\r\n"u8) < 0)
                {
                    int count = await stream.ReadAsync(data.AsMemory(used), read.Token);
                    if (count == 0) break;
                    used += count;
                }
                int end = data.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
                var headers = Encoding.ASCII.GetString(data, 0, Math.Max(0, end)).Split("\r\n");
                var parts = headers[0].Split(' ');
                var hosts = headers.Where(h => h.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
                bool valid = parts.Length == 3 && parts[0] == "GET" &&
                    parts[1].StartsWith(redirect.AbsolutePath + "?", StringComparison.Ordinal) &&
                    hosts.Length == 1 && hosts[0][5..].Trim().Equals(redirect.Authority, StringComparison.OrdinalIgnoreCase);
                var answer = valid ? "200 OK" : "400 Bad Request";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {answer}\r\nContent-Type: text/plain\r\n" +
                    "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\nReturn to BoostSSH to check sign-in."), ct);
                if (valid) return redirect.GetLeftPart(UriPartial.Authority) + parts[1];
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or OperationCanceledException) { }
        }
    }
}
