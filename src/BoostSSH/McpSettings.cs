namespace BoostSSH;

internal sealed record McpRequest(string Tool, string? Id = null, string? Query = null, string? Text = null,
    string? Kind = null, string? Name = null, string? Group = null);
internal sealed record McpReply(string State, McpItem[]? Items = null, string? Text = null);
internal sealed record McpItem(string Id, string Name, string Kind, string? State = null);

internal sealed partial class McpClientSession(string name) : IDisposable
{
    private readonly CancellationTokenSource closed = new();
    internal string Name { get; } = name;
    internal CancellationToken Closed => closed.Token;
    public void Dispose() => closed.Cancel();
}

internal enum McpAccess { Prompt, Always, Never }
internal sealed record McpRule(string Path, McpAccess Access, string? Digest = null);
internal sealed record McpAlias(string ConnectionId, string Name);

internal sealed record McpSettings(bool Enabled, McpAccess DefaultAccess, McpRule[] Rules, McpAlias[] Aliases)
{
    internal static McpSettings Off { get; } = new(false, McpAccess.Prompt, [], []);
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal McpSettings Reviewed()
    {
        if (DefaultAccess is not (McpAccess.Prompt or McpAccess.Never))
            throw new InvalidOperationException("Unknown processes must ask for permission or be blocked.");
        HashSet<string> ids = [], names = new(StringComparer.OrdinalIgnoreCase), paths = new(Paths);
        foreach (var alias in Aliases)
        {
            if (!ids.Add(alias.ConnectionId) || string.IsNullOrWhiteSpace(alias.Name) || alias.Name.Length > 128 ||
                alias.Name != alias.Name.Trim() || alias.Name.Any(char.IsControl) || !names.Add(alias.Name))
                throw new InvalidOperationException("Give each shared connection a unique, nonempty alias of up to 128 characters.");
        }
        var rules = Rules.Select(rule =>
        {
            if (!Enum.IsDefined(rule.Access) || !Path.IsPathFullyQualified(rule.Path) || rule.Path.StartsWith(@"\\"))
                throw new InvalidOperationException("Choose a local application using its full path.");
            var path = Path.GetFullPath(rule.Path);
            if (OperatingSystem.IsLinux() && File.Exists(path))
            {
                // Match /proc/<pid>/exe even when an ancestor such as /bin is a symlink.
                using var handle = File.OpenHandle(path);
                path = File.ResolveLinkTarget($"/proc/self/fd/{handle.DangerousGetHandle()}", false)?.FullName
                    ?? throw new IOException("Cannot identify the selected application.");
            }
            if (!paths.Add(path)) throw new InvalidOperationException("Only one rule is allowed for each application.");
            // Re-saving unrelated settings must never grant a replaced binary access.
            string? digest = rule.Access == McpAccess.Always
                ? rule.Digest ?? AgentCallerRule.Digest(path, long.MaxValue) : null;
            return new McpRule(path, rule.Access, digest);
        }).ToArray();
        return this with { Rules = rules };
    }

    internal McpAccess Decide(string executable, long started)
    {
        if (!Enabled) return McpAccess.Never;
        var match = Rules.FirstOrDefault(r => Paths.Equals(r.Path, executable));
        if (match == null) return DefaultAccess == McpAccess.Prompt ? McpAccess.Prompt : McpAccess.Never;
        if (match.Access != McpAccess.Always)
            return match.Access == McpAccess.Prompt ? McpAccess.Prompt : McpAccess.Never;
        try
        {
            if (match.Digest != null && match.Digest == AgentCallerRule.Digest(executable, started))
                return McpAccess.Always;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return McpAccess.Prompt;
    }
}
