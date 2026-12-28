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

    // Only for an app-created startup file in a private session directory.
    // Profiles never choose the executable, arguments or shell startup code.
    internal static IShell OpenBash(string startupFile)
    {
        if (!Path.IsPathFullyQualified(startupFile) || startupFile.Any(char.IsControl) ||
            startupFile.Contains(Path.PathSeparator) || OperatingSystem.IsWindows() && startupFile.Contains('"'))
            throw new ArgumentException("Choose an absolute startup file path.", nameof(startupFile));
        string path = Path.GetFullPath(startupFile);
        if (!File.Exists(path)) throw new FileNotFoundException("The shell startup file is unavailable.");
        string file = Resolve("bash");
        if (OperatingSystem.IsLinux()) return new LinuxPty(file, null, path);
        if (OperatingSystem.IsWindows()) return new WindowsPty(file, null, path);
        throw new PlatformNotSupportedException();
    }

    // Keep the normal starting directory, but isolate shell state and client
    // discovery. In particular don't import BASH_FUNC_*, BASH_ENV, PROMPT_COMMAND,
    // kubeconfig, user plugins, interpreter options or dynamic loader overrides.
    internal static char[] BashEnvironment(string startupFile)
    {
        var home = Path.GetDirectoryName(startupFile)!;
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HOME"] = home,
            ["TERM"] = "xterm-256color",
            ["COLORTERM"] = "truecolor",
            ["LANG"] = "C.UTF-8",
            ["HISTFILE"] = "/dev/null",
            ["INPUTRC"] = "/dev/null",
            ["KUBECONFIG"] = Path.Combine(home, ".kube", "config"),
            ["KUBECTL_KUBERC"] = "false",
            ["PATH"] = "/usr/bin:/bin"
        };
        // .NET resolves pipe names relative to TMPDIR. The helper and the
        // workspace must agree even when the desktop uses a custom temp root.
        if (OperatingSystem.IsLinux()) env["TMPDIR"] = Path.GetTempPath();
        // Reuse the launcher's standard single-file extraction cache instead
        // of unpacking the desktop distribution into each temporary HOME.
        env["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(OperatingSystem.IsWindows()
            ? Path.GetTempPath() : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".net");
        if (OperatingSystem.IsWindows())
        {
            string system = Environment.SystemDirectory;
            var git = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git");
            env["SystemRoot"] = Path.GetDirectoryName(system)!;
            env["USERPROFILE"] = env["TEMP"] = env["TMP"] = env["LOCALAPPDATA"] = env["APPDATA"] = home;
            env["CHERE_INVOKING"] = "1";
            env["NoDefaultCurrentDirectoryInExePath"] = "1";
            env["PATH"] = string.Join(';', Path.Combine(git, "usr", "bin"), Path.Combine(git, "bin"), system);
        }
        return (string.Join('\0', env.Select(pair => pair.Key + "=" + pair.Value)) + "\0\0").ToCharArray();
    }
}
