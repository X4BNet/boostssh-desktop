using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

// Snapshot ancestors when accepting the pipe. A closed parent cannot make an
// observed block disappear. Hold the actual client handle for this connection.
internal sealed class AgentCaller : IDisposable
{
    private readonly AgentCallerNode[] chain;
    private readonly bool restricted, trusted, incomplete, wsl;
    private readonly string? wslInfo;
    private readonly Func<bool> alive;
    private SafeProcessHandle? client;
    private bool disposed;

    internal AgentCaller(AgentCallerNode[] chain, bool restricted = false, bool trusted = false,
        bool incomplete = false, bool wsl = false, string? wslInfo = null, Func<bool>? alive = null)
    {
        this.chain = chain;
        this.restricted = restricted;
        this.trusted = trusted;
        this.incomplete = incomplete;
        this.wsl = wsl;
        this.wslInfo = wslInfo;
        this.alive = alive ?? (() => true);
    }

    public bool IsAlive => !disposed && alive();
    public void Dispose()
    {
        disposed = true;
        client?.Dispose();
    }

    public static AgentCaller Open(int pid, long created, TrustedShells shells, bool wsl = false, string? wslInfo = null)
    {
        var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        try
        {
            if (handle.IsInvalid || created <= 0 || Born(handle) != created)
                throw new UnauthorizedAccessException("Agent client unavailable.");
            bool restricted = IsRestricted(handle);
            bool trusted = !wsl && shells.Contains(handle);
            var chain = Inspect(handle, pid, created, out bool incomplete);
            return new AgentCaller(chain, restricted, trusted, incomplete, wsl, wslInfo,
                () => Born(handle) == created && (!trusted || shells.Contains(handle))) { client = handle };
        }
        catch { handle.Dispose(); throw; }
    }

    private static long Born(SafeProcessHandle handle) =>
        GetProcessTimes(handle, out long born, out long exited, out _, out _) && exited == 0 ? born : 0;

    private static bool IsRestricted(SafeProcessHandle handle)
    {
        if (!OpenProcessToken(handle, 8, out var token)) throw new UnauthorizedAccessException();
        using (token)
        {
            if (!GetTokenInformation(token, 29, out int appContainer, 4, out _))
                throw new UnauthorizedAccessException();
            return appContainer != 0 || IsTokenRestricted(token);
        }
    }

    private static AgentCallerNode[] Inspect(SafeProcessHandle handle, int pid, long created, out bool incomplete)
    {
        incomplete = true;
        var chain = new List<AgentCallerNode>();
        SafeProcessHandle? parent = null;
        try
        {
            while (chain.Count < 32)
            {
                var h = parent ?? handle;
                int length = 32768;
                var image = new StringBuilder(length);
                if (!QueryFullProcessImageName(h, 0, image, ref length)) break;
                string path = image.ToString();
                if (chain.Count > 0 && IsRoot(path)) { incomplete = false; break; }
                length = 512;
                var family = new StringBuilder(length);
                int status = GetPackageFamilyName(h, ref length, family);
                chain.Add(new(pid, path, status == 0 ? family.ToString() : "", created));
                if (NtQueryInformationProcess(h, 0, out var info, Marshal.SizeOf<BasicInfo>(), out _) != 0) break;
                pid = (int)info.Parent;
                parent?.Dispose();
                parent = OpenProcess(0x1000, false, pid);
                if (parent.IsInvalid) break;
                long time = Born(parent);
                if (time <= 0 || time > created) break; // exited or recycled
                created = time;
            }
        }
        finally { parent?.Dispose(); }
        if (chain.Count == 0) throw new UnauthorizedAccessException("Cannot identify the agent client.");
        return chain.ToArray();
    }

    internal static bool IsRoot(string image) =>
        AgentCallerRule.EqualPath(image, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        || AgentCallerRule.EqualPath(image, Path.Combine(Environment.SystemDirectory, "services.exe"))
        || AgentCallerRule.EqualPath(image, Path.Combine(Environment.SystemDirectory, "winlogon.exe"));

    private bool Matches(AgentCallerRule rule, AgentCallerRequest request)
    {
        int i = Array.FindIndex(chain, n => AgentCallerRule.EqualPath(n.Path, rule.Path));
        if (i < 0 || (i > 0 && !rule.Children)) return false;
        if (!rule.Allow) return true;
        if (!request.CanRemember && !trusted) return false;
        // A generic shell approval must never silently approve a newly
        // recognized assistant elsewhere in the calling tree.
        var suggested = chain[request.Suggested];
        if (rule.Assistant != null)
        {
            if (!AgentCallerRule.EqualPath(suggested.Path, rule.Assistant) ||
                !Pinned(suggested, rule.AssistantHash)) return false;
        }
        else if (suggested.Assistant != null && chain[i].Assistant != suggested.Assistant) return false;
        if (rule.Operation != null && (rule.Operation != request.Operation || rule.KeyId != request.KeyId))
            return false;
        if (!Pinned(chain[i], rule.Hash)) return false;
        if (rule.Client == null) return true;
        if (!AgentCallerRule.EqualPath(chain[0].Path, rule.Client)) return false;
        return i == 0 ? rule.Hash == rule.ClientHash : Pinned(chain[0], rule.ClientHash);
    }

    private static bool Pinned(AgentCallerNode node, string? hash) =>
        hash != null && hash == AgentCallerRule.Digest(node.Path, node.Created);

    private AgentCallerRule Rule(int i, AgentCallerRequest request, bool allow)
    {
        var group = chain[i];
        if (!allow) return new(group.Path, false, i > 0);
        var suggested = chain[request.Suggested];
        bool pinAssistant = suggested.Assistant != null && i != request.Suggested;
        string digest = AgentCallerRule.Digest(group.Path, group.Created);
        return new(group.Path, true, i > 0, digest,
            chain[0].Path, i == 0 ? digest : AgentCallerRule.Digest(chain[0].Path, chain[0].Created),
            request.Operation, request.KeyId, pinAssistant ? suggested.Path : null,
            pinAssistant ? AgentCallerRule.Digest(suggested.Path, suggested.Created) : null);
    }

    public async Task<bool> AuthorizeAsync(AgentCallerPolicy policy, string operation, string keyId,
        Func<AgentCallerRequest, Task<AgentCallerAnswer>> prompt, Action<AgentCallerRule> remember, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsAlive || (policy.TrustedOnly && !trusted)) return false;
        if (operation is not ("List keys" or "Sign") || (operation == "Sign" && string.IsNullOrWhiteSpace(keyId))) return false;
        // An interrupted chain cannot clear a deny-descendants rule. A job
        // assigned by this broker is an independent, positive group boundary.
        if (incomplete && !trusted && (policy.BlockAi || policy.BlockCodex ||
            (policy.Rules ?? []).Any(r => !r.Allow && r.Children))) return false;
        if (policy.BlockRestricted && (restricted || wsl)) return false;
        bool codex = chain.Any(n => n.Assistant == "Codex");
        if (policy.BlockAi && (wsl || chain.Any(n => n.Assistant != null))) return false;
        if (policy.BlockCodex && (wsl || codex)) return false;
        if (policy.BlockSandbox && (wsl || (codex && restricted) ||
            chain.Any(n => n.Name.ToLowerInvariant() is "codex-command-runner.exe" or "codex-windows-sandbox.exe")))
            return false;

        var request = new AgentCallerRequest(chain, AgentGroups.Suggest(chain), operation, keyId,
            trusted, restricted, incomplete, wsl, wslInfo);
        AgentCallerRule[] rules = policy.Rules ?? [];
        if (rules.Any(r => !r.Allow && Matches(r, request))) return false;
        if (policy.Mode == AgentCallerMode.Off) return true;
        if (policy.Mode == AgentCallerMode.BlockList) return request.CanRemember || trusted;
        if (rules.Any(r => r.Allow && Matches(r, request))) return IsAlive;
        if (policy.Mode != AgentCallerMode.Prompt) return false;
        if (trusted) return true; // The user already approved this job's launch.
        var choice = await prompt(request).WaitAsync(token).ConfigureAwait(false);
        if (!IsAlive || (uint)choice.Target >= (uint)chain.Length) return false;
        if (choice.Remember && request.CanRemember)
        {
            var decision = Rule(choice.Target, request, choice.Allow);
            token.ThrowIfCancellationRequested();
            if (!IsAlive) return false;
            remember(decision);
        }
        return choice.Allow && IsAlive;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public nint Status, Peb, Affinity, Priority, Pid, Parent; }
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle process, out long born, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder image, ref int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int length, StringBuilder family);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int type, out BasicInfo info, int size, out int written);
    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, out int info, int size, out int written);
    [DllImport("advapi32.dll")] private static extern bool IsTokenRestricted(SafeAccessTokenHandle token);
}
