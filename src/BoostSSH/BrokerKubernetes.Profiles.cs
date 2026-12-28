using System.Security.Cryptography;
using System.Text.Json;
using BoostSSH.Kubernetes;

namespace BoostSSH;

internal sealed record KubeUnlock(Guid Id, byte[] Password);
internal sealed record KubeProtection(Guid Id, Guid Generation, byte[] Password);

internal sealed partial class BrokerKubernetes
{
    public KubeProfileView Create(byte[] setup)
    {
        try
        {
            var result = broker.Call<KubeProfileView>("kube.create", setup);
            // Setup runs off the UI thread while deriving profile protection.
            if (changed != null) Avalonia.Threading.Dispatcher.UIThread.Post(changed);
            return result;
        }
        catch (InvalidOperationException e) { throw new InvalidDataException(e.Message); }
        finally { CryptographicOperations.ZeroMemory(setup); }
    }

    public KubeProfileView Unlock(Guid id, byte[] password)
    {
        try
        {
            var result = broker.Call<KubeProfileView>("kube.unlock", new KubeUnlock(id, password));
            if (changed != null) Avalonia.Threading.Dispatcher.UIThread.Post(changed);
            return result;
        }
        catch (InvalidOperationException e) { throw new InvalidDataException(e.Message); }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    public KubeProfileView Protect(Guid id, Guid generation, byte[] password)
    {
        try
        {
            var result = broker.Call<KubeProfileView>("kube.protect", new KubeProtection(id, generation, password));
            if (changed != null) Avalonia.Threading.Dispatcher.UIThread.Post(changed);
            return result;
        }
        catch (InvalidOperationException e) { throw new InvalidDataException(e.Message); }
        finally { CryptographicOperations.ZeroMemory(password); }
    }
}

internal sealed partial class CredentialBroker
{
    private KubeProfileView CreateKubernetes(KubeProfiles profiles, JsonElement value)
    {
        var created = profiles.Create(value.GetBytesFromBase64());
        if (created.Generation != Guid.Empty) CloseWorkspaces(created.Id);
        return created;
    }

    private KubeProfileView ProtectKubernetes(KubeProfiles profiles, JsonElement value)
    {
        var request = value.Deserialize<KubeProtection>()!;
        var result = profiles.Protect(request.Id, request.Generation, request.Password);
        CloseWorkspaces(request.Id);
        return result;
    }

    private static KubeProfileView UnlockKubernetes(KubeProfiles profiles, JsonElement value)
    {
        var request = value.Deserialize<KubeUnlock>()!;
        return profiles.Unlock(request.Id, request.Password);
    }
}
