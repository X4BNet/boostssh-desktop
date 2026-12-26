using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace BoostSSH;

internal enum AgentCallerMode { Prompt, AllowList, BlockList, Off }

// An allow from the prompt is bound to both endpoints of the selected subtree,
// the particular operation and the requested public key. An explicit block
// applies to the whole selected group, including replacement versions.
internal sealed record AgentCallerRule(string Path, bool Allow, bool Children = true,
    string? Hash = null, string? Client = null, string? ClientHash = null,
    string? Operation = null, string? KeyId = null, string? Assistant = null, string? AssistantHash = null)
{
    internal static AgentCallerRule ForApp(string path, bool allow, bool children)
    {
        path = System.IO.Path.GetFullPath(path);
        return new(path, allow, children, allow ? Digest(path, long.MaxValue) : null);
    }

    internal static string Digest(string path, long started)
    {
        if (!System.IO.Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Choose a local executable.");
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (File.GetLastWriteTimeUtc(file.SafeFileHandle).ToFileTimeUtc() > started)
            throw new IOException("The application has changed since it started.");
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal static bool EqualPath(string a, string b) =>
        StringComparer.OrdinalIgnoreCase.Equals(a, b);

    internal bool SameScope(AgentCallerRule other) =>
        EqualPath(Path, other.Path) && Children == other.Children && Operation == other.Operation &&
        KeyId == other.KeyId && StringComparer.OrdinalIgnoreCase.Equals(Client, other.Client) &&
        StringComparer.OrdinalIgnoreCase.Equals(Assistant, other.Assistant);
}

internal sealed record AgentCallerPolicy(AgentCallerMode Mode = AgentCallerMode.Prompt,
    AgentCallerRule[]? Rules = null, bool BlockAi = false, bool BlockRestricted = false,
    bool TrustedOnly = false, bool BlockSandbox = false, bool BlockCodex = false)
{
    internal AgentCallerPolicy WithRule(AgentCallerRule rule) =>
        this with { Rules = [.. (Rules ?? []).Where(r => !r.SameScope(rule)), rule] };
}

internal sealed record AgentCallerNode(int Pid, string Path, string Package, long Created)
{
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);
    // These are ranking or denial hints only. Never grant access based on names.
    [JsonIgnore] public string? Assistant => AgentGroups.Assistant(Name, Package);
}

internal sealed record AgentCallerRequest(AgentCallerNode[] Chain, int Suggested, string Operation,
    string KeyId, bool Trusted, bool Restricted, bool Incomplete, bool Wsl, string? WslInfo)
{
    internal bool CanRemember => !Incomplete && !Wsl;
}

internal sealed record AgentCallerAnswer(bool Allow = false, int Target = -1, bool Remember = false);

internal static class AgentGroups
{
    // Family names include their publisher suffix. The executable digest, not
    // the package label, authorizes a remembered group across launches.
    internal static string? Assistant(string name, string family)
    {
        if (family.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)) return "Codex";
        if (family.StartsWith("OpenAI.ChatGPT_", StringComparison.OrdinalIgnoreCase)) return "ChatGPT";
        return name.ToLowerInvariant() switch
        {
            "codex.exe" or "codex-command-runner.exe" or "codex-windows-sandbox.exe" => "Codex",
            "chatgpt.exe" => "ChatGPT",
            "claude.exe" or "claude-code.exe" => "Claude",
            "cursor.exe" => "Cursor",
            "windsurf.exe" => "Windsurf",
            "copilot.exe" or "github-copilot-cli.exe" => "Copilot",
            "gemini.exe" => "Gemini",
            "opencode.exe" => "OpenCode",
            _ => null
        };
    }

    // Leaf first. Prefer the closest recognized assistant, then the first
    // meaningful application above command wrappers. The UI shows the full
    // observed chain so the user can choose a narrower or broader scope.
    internal static int Suggest(AgentCallerNode[] chain)
    {
        int assistant = Array.FindIndex(chain, n => n.Assistant != null);
        if (assistant >= 0) return assistant;
        int shell = 0;
        for (int i = 1; i < chain.Length; ++i)
        {
            switch (chain[i].Name.ToLowerInvariant())
            {
                case "ssh.exe" or "ssh-add.exe" or "git.exe" or "conhost.exe" or "openconsole.exe":
                    continue;
                case "cmd.exe" or "powershell.exe" or "pwsh.exe" or "bash.exe" or "node.exe" or "python.exe":
                    if (shell == 0) shell = i;
                    continue;
                default:
                    return i;
            }
        }
        return shell;
    }
}
