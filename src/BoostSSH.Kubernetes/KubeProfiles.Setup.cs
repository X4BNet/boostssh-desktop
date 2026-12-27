using System.Security.Cryptography;
using System.Text.Json;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeProfiles
{
    private readonly SemaphoreSlim oidcGate = new(1, 1);
    internal Func<ClusterContext, CancellationToken, Task<ClusterContext>> SignIn { get; init; } = ClusterOidc.SignInAsync;
    internal Func<ClusterContext, CancellationToken, Task<ClusterContext>> Renew { get; init; } = ClusterOidc.RefreshAsync;

    public KubeProfileView Create(byte[] setup)
    {
        lock (unlockGate) return CreateCore(setup);
    }

    private KubeProfileView CreateCore(byte[] setup)
    {
        try
        {
            if (setup.Length > KubeConfig.MaxBytes) throw new InvalidDataException("The profile exceeds 2 MiB.");
            var request = JsonSerializer.Deserialize<ClusterSetup>(setup) ?? throw new InvalidDataException("Review the profile.");
            var selected = request.Validate();
            var config = new KubeConfig([selected], selected.Name);
            var all = store.Load();
            var previous = all.SingleOrDefault(p => p.Id == request.Replace);
            if (request.Replace != null && (previous == null || previous.Config.Contexts.Length != 1 ||
                selected.Name != previous.Context || selected.Server != previous.Selected.Server ||
                previous.Generation != request.Generation))
                throw new InvalidDataException("Reopen the matching profile or save a separate copy.");
            var next = previous == null
                ? new LocalProfile(Guid.NewGuid(), selected.Name, config, selected.Name, selected.Namespace, Release.Auto)
                : previous with { Config = config, Generation = Guid.NewGuid() };
            lock (unlockGate)
            {
                if (previous?.Protection != null)
                {
                    if (!string.IsNullOrEmpty(request.Passphrase))
                        throw new InvalidDataException("Clear the new passphrase field to keep the existing protection.");
                    next = ProtectedCluster.Seal(next, Key(previous.Id), previous.Protection.WrappedKey);
                }
                else if (!string.IsNullOrEmpty(request.Passphrase))
                {
                    var key = RandomNumberGenerator.GetBytes(32);
                    try
                    {
                        var wrapped = ProtectedCluster.Wrap(key, request.Passphrase, next.Id);
                        next = ProtectedCluster.Seal(next, key, wrapped);
                        store.Save(all.Where(p => p.Id != next.Id).Append(next));
                        Remember(next.Id, key);
                        return View(next with { Config = config });
                    }
                    finally { CryptographicOperations.ZeroMemory(key); }
                }
                store.Save(all.Where(p => p.Id != next.Id).Append(next));
                return View(next with { Config = config });
            }
        }
        catch (InvalidDataException) { throw; }
        catch (Exception) { throw new InvalidDataException("Check the cluster, credentials and local storage."); }
        finally { CryptographicOperations.ZeroMemory(setup); }
    }

    private LocalProfile OpenCredentials(LocalProfile p, byte[]? sessionKey = null)
    {
        lock (unlockGate)
            return p.Protection == null ? p : p with { Config = p.Protection.Open(p.Id, sessionKey ?? Key(p.Id)) };
    }

    internal async Task<LocalProfile> ResolveCredentialsAsync(LocalProfile profile, CancellationToken token,
        bool interactive = true, byte[]? sessionKey = null)
    {
        token.ThrowIfCancellationRequested();
        var open = OpenCredentials(profile, sessionKey);
        if (open.Selected.Oidc == null) return open with { Protection = null };
        await oidcGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            LocalProfile Current()
            {
                var current = store.Load().SingleOrDefault(p => p.Id == profile.Id);
                if (current?.Generation == profile.Generation)
                {
                    var active = OpenCredentials(current, sessionKey);
                    if (active.Context == open.Context && active.Selected.Server == open.Selected.Server &&
                        active.Selected.Authority == open.Selected.Authority && active.Selected.TlsName == open.Selected.TlsName &&
                        active.Selected.Oidc?.Issuer == open.Selected.Oidc?.Issuer &&
                        active.Selected.Oidc?.ClientId == open.Selected.Oidc?.ClientId)
                        return active;
                }
                throw new InvalidDataException("This connection changed. Reopen it before signing in.");
            }
            var latest = Current().Selected;
            if (latest.ExpiresAt is not { } expiry || expiry <= DateTimeOffset.UtcNow.AddMinutes(1))
            {
                await Task.Yield();
                var fresh = await (interactive ? SignIn : Renew)(latest, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (unlockGate)
                {
                    var current = Current();
                    if (current.Selected != latest) throw new InvalidDataException("The sign-in details changed. Reopen the connection.");
                    var updated = current with { Config = new KubeConfig([fresh], fresh.Name) };
                    if (current.Protection is { } seal) updated = ProtectedCluster.Seal(updated, sessionKey ?? Key(profile.Id), seal.WrappedKey);
                    store.Save(store.Load().Select(p => p.Id == updated.Id ? updated : p));
                }
                latest = fresh;
            }
            // The client needs the current token only. Keep durable grants in the broker.
            return open with { Config = new KubeConfig([latest with { Oidc = null }], latest.Name), Protection = null, UsesOidc = true };
        }
        finally { oidcGate.Release(); }
    }
}
