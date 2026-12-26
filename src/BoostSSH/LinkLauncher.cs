using System.Diagnostics;
using System.IO.Pipes;
using BoostSSH.Protection;

namespace BoostSSH;

internal sealed partial class Link
{
    internal static async Task<(Process Process, Link Link)> Start(string role, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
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
            token.ThrowIfCancellationRequested();
            child = Process.Start(info) ?? throw new InvalidOperationException();
            await WaitForChild(server, child, token);
            return (child, new Link(server));
        }
        catch
        {
            server.Dispose();
            child?.Dispose();
            throw;
        }
    }

    internal static async Task WaitForChild(NamedPipeServerStream server, Process child, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var connected = server.WaitForConnectionAsync(timeout.Token);
        var exited = child.WaitForExitAsync(timeout.Token);
        try
        {
            // An early exit cannot produce a connection. Give the supervisor
            // the failure immediately so it can advance the launch queue.
            var first = await Task.WhenAny(connected, exited);
            await first;
            if (first == exited) throw new IOException("Child process exited before connecting.");
            if (!ProcessPlatform.Current.IsPeer(server, child.Id))
                throw new UnauthorizedAccessException();
        }
        catch
        {
            // No relay owns this child yet. Disposing Process alone leaves it running.
            if (!child.HasExited)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync();
            }
            throw;
        }
        finally
        {
            timeout.Cancel();
            await Task.WhenAll(connected, exited).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
