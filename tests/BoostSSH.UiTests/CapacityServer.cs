using System.Diagnostics;
using System.Security.Cryptography;
using BoostSSH.Sync;

internal sealed class CapacityServer : IDisposable
{
    private readonly Process python;
    private int active;
    public int Active => Volatile.Read(ref active);
    public readonly string Id = Guid.NewGuid().ToString();

    public CapacityServer(string root)
    {
        python = Process.Start(new ProcessStartInfo("python")
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "ssh_capacity.py") },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        try
        {
            string[] hello = python.StandardOutput.ReadLine()!.Split(' ');
            int port = int.Parse(hello[0]);
            var state = SyncState.CreateLocal();
            string identity = Guid.NewGuid().ToString();
            state.Upsert(new SyncedHost(Guid.NewGuid().ToString(),"127.0.0.1:" + port,"ssh-rsa",
                "SHA256:" + Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(hello[1]))),hello[1]));
            state.Upsert(new SyncedIdentity(identity, "Load", "load", "synthetic"));
            state.Upsert(new SyncedConnection(Id, "Load", "127.0.0.1", port, "load", IdentityId:identity));
            using var store = new BoostSSH.LocalProfiles(root);
            store.Set("vault", state.Export());
            _ = Watch();
        }
        catch { Dispose(); throw; }
    }

    private async Task Watch()
    {
        while (await python.StandardOutput.ReadLineAsync() is string line)
        {
            if (line.Split(' ') is ["active", var count, _]) Volatile.Write(ref active, int.Parse(count));
        }
    }

    public void Dispose()
    {
        if (!python.HasExited)
        {
            python.StandardInput.Close();
            if (!python.WaitForExit(1000)) python.Kill();
        }
        python.Dispose();
    }
}
