using BoostSSH.Transport;

namespace BoostSSH;

/// <summary>Only machine-selected shells or a validated Mosh client can start a PTY.
/// Never interpret a synchronized profile field as a command or executable path.</summary>
internal static class LocalPty
{
    internal static IReadOnlyList<string> Choices { get; } =
        OperatingSystem.IsLinux() ? ["bash", "sh"] : ["bash", "powershell", "cmd"];

    internal static bool IsSupported(string shell) => Choices.Contains(shell, StringComparer.OrdinalIgnoreCase);

    internal static string Resolve(string shell)
    {
        string name = Choices.FirstOrDefault(x => x.Equals(shell, StringComparison.OrdinalIgnoreCase))
            ?? throw new NotSupportedException($"Choose a local shell available on this machine ({string.Join(", ", Choices)}).");
        return OperatingSystem.IsLinux() ? "/bin/" + name : WindowsPty.Resolve(name);
    }

    internal static IShell Open(string shell, MoshLaunch? mosh = null)
    {
        string file = mosh?.Executable ?? Resolve(shell);
        if (OperatingSystem.IsLinux()) return new LinuxPty(file, mosh);
        if (OperatingSystem.IsWindows()) return new WindowsPty(file, mosh);
        throw new PlatformNotSupportedException();
    }
}
