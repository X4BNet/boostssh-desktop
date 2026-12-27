using System.Security.Cryptography;

namespace BoostSSH.Kubernetes;

// A workspace can outlive the profile editor. Its unlock capability is scoped to
// that workspace and the original target generation, never to another profile.
internal sealed class WorkspaceRenewal(
    DateTimeOffset expires, byte[]? key, Func<byte[]?, CancellationToken, Task<ClusterContext>> renew) : IDisposable
{
    private readonly SemaphoreSlim serial = new(1);
    private readonly Lock gate = new();
    private bool disposed;
    private DateTimeOffset expiry = expires;

    internal async Task BeforeRequest(Func<string, CancellationToken, Task> update, CancellationToken token)
    {
        await serial.WaitAsync(token).ConfigureAwait(false);
        byte[]? copy = null;
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (expiry > DateTimeOffset.UtcNow.AddMinutes(1)) return;
                copy = key?.ToArray();
            }
            var current = await renew(copy, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(current.Token) || current.ExpiresAt is not { } until || until <= DateTimeOffset.UtcNow)
                throw new InvalidDataException();
            lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
            await update(current.Token, token).ConfigureAwait(false);
            expiry = until;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Do not echo diagnostics from an issuer, or retry the user's operation.
            throw new InvalidDataException("Could not refresh OpenID Connect. Reopen this workspace to sign in. The request was not sent.");
        }
        finally
        {
            if (copy != null) CryptographicOperations.ZeroMemory(copy);
            serial.Release();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (key != null) CryptographicOperations.ZeroMemory(key);
        }
    }
}

internal sealed partial class KubeProfiles
{
    internal WorkspaceRenewal? Renewal(LocalProfile profile)
    {
        if (!profile.UsesOidc) return null;
        var id = profile.Id;
        var generation = profile.Generation;
        LocalProfile Current() => store.Load().SingleOrDefault(p => p.Id == id && p.Generation == generation)
            ?? throw new InvalidDataException("This connection changed. Reopen the workspace.");
        lock (unlockGate)
        {
            var key = Current().Protection != null ? Key(id).ToArray() : null;
            return new WorkspaceRenewal(profile.Selected.ExpiresAt ?? DateTimeOffset.MinValue, key,
                async (sessionKey, token) =>
                {
                    var resolved = await ResolveCredentialsAsync(Current(), token, interactive: false, sessionKey).ConfigureAwait(false);
                    if (!resolved.UsesOidc) throw new InvalidDataException("Sign-in settings changed.");
                    return resolved.Selected;
                });
        }
    }
}

internal sealed partial class EngineSession
{
    internal WorkspaceRenewal? Renewal { private get; set; }

    private async Task RefreshBeforeRequest(CancellationToken token)
    {
        if (Renewal is not { } renewal) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        await renewal.BeforeRequest(UpdateToken, stop.Token).ConfigureAwait(false);
    }

    private async Task UpdateToken(string token, CancellationToken cancel)
    {
        // Install the redaction filter before sending anything. Keep old values for
        // in-flight responses and limit retained tokens to the session lifetime.
        if (!secrets.Contains(token, StringComparer.Ordinal)) secrets = [.. secrets, token];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var id = Guid.NewGuid();
        try
        {
            var frame = await Begin(new(Guid.Empty, id, "token", new() { ["token"] = token }), timeout.Token);
            while (frame.Event == "waiting" && requests.TryGetValue(id, out var pending))
                frame = await Next(id, pending, timeout.Token);
            if (frame.Checked().Event != "result") throw new InvalidDataException();
            cliContext = cliContext with { Token = token };
        }
        finally { requests.TryRemove(id, out _); }
    }
}
