using System.IO.Pipes;
using System.Text;
using BoostSSH.Kubernetes;

namespace BoostSSH;

internal sealed partial class BrokerKubernetes
{
    public bool SupportsBash => true;
    public IWorkspaceTerminal OpenBash(Func<string, CancellationToken, Task<string>> query) => new KubernetesBash(query);
}

/// <summary>A local PTY with a per-window query bridge. The bootstrap contains no
/// cluster settings. Each client must be our own executable and each request still
/// needs interactive approval in the owning workspace before the broker is called.</summary>
internal sealed class KubernetesBash : IWorkspaceTerminal
{
    private readonly IShell shell;
    private readonly CancellationTokenSource stop = new();
    private readonly Task listener;
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("boostssh-shell-");
    private readonly string startup;
    private readonly byte[] buffer = new byte[16384];
    internal readonly string Channel = Guid.NewGuid().ToString("N");

    internal KubernetesBash(Func<string, CancellationToken, Task<string>> query, Func<string, IShell>? open = null)
    {
        startup = Path.Combine(home.FullName, "workspace.bash");
        try
        {
            File.WriteAllText(startup, Bootstrap(Environment.ProcessPath!, Channel));
            shell = (open ?? LocalPty.OpenBash)(startup);
            listener = Serve(query, stop.Token);
        }
        catch
        {
            Cleanup();
            throw;
        }
    }

    internal static string Bootstrap(string executable, string channel)
    {
        if (executable.Any(char.IsControl)) throw new InvalidDataException("Unsupported application path.");
        if (OperatingSystem.IsWindows()) executable = executable.Replace('\\', '/');
        string app = executable.Replace("'", "'\\''");
        // Piping stdout also gives the Windows GUI executable a standard output handle.
        return $$"""
            unset HISTFILE
            kubectl() {
              MSYS2_ARG_CONV_EXCL='*' '{{app}}' --kube-query {{channel}} {{Environment.ProcessId}} "$@" | cat
              local result=${PIPESTATUS[0]}
              if ((result)); then printf '%s\n' 'Query unavailable, unsupported or declined. Type help in the kubectl console.' >&2; fi
              return "$result"
            }
            complete -W 'get describe logs events top version explain api-resources api-versions pods nodes services deployments namespaces' kubectl
            printf '%s\n' 'Local Bash. Try kubectl get pods | head. Confirm each query in BoostSSH. Type exit to finish.'

            """.ReplaceLineEndings("\n");
    }

    private static string Endpoint(string channel) => "BoostSSH.Kube." + channel;

    private async Task Serve(Func<string, CancellationToken, Task<string>> query, CancellationToken token)
    {
        NamedPipeServerStream Listen() => new(Endpoint(Channel), PipeDirection.InOut, 2,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var waiting = Listen();
        try
        {
            while (!token.IsCancellationRequested)
            {
                await waiting.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var pipe = waiting;
                // Keep the Unix listening socket alive across clients. Recreating it after
                // closing the last instance loses requests queued while the reply drains.
                waiting = Listen();
                try
                {
                    using var link = new Link(pipe);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    var request = await link.Read(deadline.Token);
                    var platform = ProcessPlatform.Current;
                    if (request is not { Kind: Op.Call, Text: { } command } ||
                        !platform.IsPeer(pipe, request.A) || !platform.MatchesImage(request.A, Environment.ProcessPath!)) continue;

                    Packet reply = new(Op.Fail);
                    try
                    {
                        _ = KubectlConsoleCommands.Parse(command, "default");
                        deadline.CancelAfter(TimeSpan.FromMinutes(2));
                        string result = await query(command, deadline.Token).WaitAsync(deadline.Token);
                        if (Encoding.UTF8.GetByteCount(result) <= ClusterProtocol.MaxResponse)
                            reply = new(Op.Result, Data: Encoding.UTF8.GetBytes(result));
                    }
                    catch (Exception) { /* No diagnostics, paths or cluster errors go to a subprocess. */ }
                    await link.Send(reply, token);
                    await link.Finish();
                }
                catch (Exception) when (token.IsCancellationRequested) { break; }
                catch (Exception) { /* An abandoned client cannot prevent the next command. */ }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { waiting.Dispose(); }
    }

    // Run before any profile, broker, UI or instance activation code.
    internal static async Task<int> QueryAsync(string[] args, Stream? output = null)
    {
        if (args is not ["--kube-query", var channel, var pid, .. var words] ||
            !Guid.TryParseExact(channel, "N", out _) || !int.TryParse(pid, out int owner) || owner < 1 ||
            words.Length is 0 or > 32 || words.Any(word => word.Length == 0 || word.Any(char.IsWhiteSpace))) return 2;
        string command = string.Join(' ', words);
        try
        {
            _ = KubectlConsoleCommands.Parse(command, "default");
            using var link = Link.Connect(Endpoint(channel), owner);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(125));
            await link.Send(new(Op.Call, Text: command, A: Environment.ProcessId), limit.Token);
            if (await link.Read(limit.Token) is not { Kind: Op.Result, Data: { } bytes }) return 1;
            var stdout = output ?? Console.OpenStandardOutput();
            await stdout.WriteAsync(bytes, limit.Token);
            await stdout.FlushAsync(limit.Token);
            return 0;
        }
        catch (Exception) { return 1; }
    }

    public async Task<WorkspaceFrame> Next(CancellationToken token)
    {
        // A synchronous Windows pseudoconsole pipe can stay blocked until disposal.
        // Let the terminal pump unwind on close so DisposeAsync can release the PTY.
        int count = await shell.ReadAsync(buffer, token).WaitAsync(token);
        return count == 0 ? new("result") : new("data", Data: buffer[..count]);
    }

    public Task Write(byte[] data, CancellationToken token) => shell.WriteAsync(data, token).WaitAsync(token);
    public Task Resize(int columns, int rows, CancellationToken token) => shell.ResizeAsync(columns, rows, token);

    private void Cleanup()
    {
        stop.Dispose();
        try { File.Delete(startup); home.Delete(); }
        catch (Exception) { /* Never recursively remove user-created files. */ }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await stop.CancelAsync();
            await shell.DisposeAsync();
            await listener;
        }
        finally { Cleanup(); }
    }
}
