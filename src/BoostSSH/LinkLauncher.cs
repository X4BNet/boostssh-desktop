using System.Diagnostics;
using System.IO.Pipes;
using BoostSSH.Protection;

namespace BoostSSH;

internal sealed partial class Link
{
    internal static async Task<(Process Process, Link Link)> Start(string role, CancellationToken token)
    {
        string name = $"BoostSSH.{Guid.NewGuid():N}";
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Process? child = null;
        try
        {
            // Keep the checked payload open until the expected child connects.
            using var worker = role == "--worker" ? WorkerImage.OpenBundled() : null;
            var info = new ProcessStartInfo(worker == null ? Environment.ProcessPath! : VerifiedExecutable.LaunchPath(worker))
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { role, name, Environment.ProcessId.ToString() }
            };
            if (worker != null) info.ArgumentList.Add(Environment.ProcessPath!);
            child = Process.Start(info) ?? throw new InvalidOperationException();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await server.WaitForConnectionAsync(timeout.Token);
            if (!ProcessPlatform.Current.IsPeer(server, child.Id))
                throw new UnauthorizedAccessException();
            return (child, new Link(server));
        }
        catch
        {
            server.Dispose();
            child?.Dispose();
            throw;
        }
    }
}
