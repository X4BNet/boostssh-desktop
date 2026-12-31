namespace BoostSSH.Kubernetes;

internal enum KubectlPlatform { Windows, Ubuntu, Linux, MacOS }

internal sealed record KubectlInstallation(string Name, string Instructions, string Command, Uri Guide)
{
    internal const string VerifyCommand = "kubectl version --client --output=json";
    internal static readonly Uri VersionGuide = new("https://kubernetes.io/releases/version-skew-policy/#kubectl");

    internal static KubectlInstallation For(KubectlPlatform platform) => platform switch
    {
        KubectlPlatform.Windows => new("Windows",
            "Open PowerShell. With WinGet installed, run the command below. Otherwise, use the official guide to download kubectl.exe and add its folder to PATH. Install the Windows executable; a shell alias or a copy inside WSL cannot be used by Windows BoostSSH.",
            "winget install -e --id Kubernetes.kubectl",
            new("https://kubernetes.io/docs/tasks/tools/install-kubectl-windows/")),
        KubectlPlatform.Ubuntu => new("Ubuntu Desktop",
            "Open Terminal. If Snap is available, run the command below. Without Snap, use the official guide for the Kubernetes APT repository or a binary installation. Ensure the installation directory is on PATH.",
            "sudo snap install kubectl --classic",
            new("https://kubernetes.io/docs/tasks/tools/install-kubectl-linux/")),
        KubectlPlatform.Linux => new("Other Linux",
            "Use the official guide for your distribution's package manager, including its repository setup. Alternatively, the command below downloads the current stable x86-64 or ARM64 client, verifies its checksum, and installs it in /usr/local/bin. It needs curl, sha256sum and sudo. For an older cluster, choose a compatible version using the guide. Without administrator access, install in ~/.local/bin and add that directory to PATH.",
            """
            (
              set -eu
              case "$(uname -m)" in
                x86_64) arch=amd64 ;;
                aarch64|arm64) arch=arm64 ;;
                *) printf 'Use the official guide for this CPU architecture.\n'; exit 1 ;;
              esac
              version=$(curl -fsSL https://dl.k8s.io/release/stable.txt)
              work_dir=$(mktemp -d)
              cd "$work_dir"
              base="https://dl.k8s.io/release/$version/bin/linux/$arch"
              curl -fL "$base/kubectl" -o kubectl
              curl -fL "$base/kubectl.sha256" -o kubectl.sha256
              printf '%s  kubectl\n' "$(cat kubectl.sha256)" | sha256sum --check
              sudo install -m 0755 kubectl /usr/local/bin/kubectl
            )
            """,
            new("https://kubernetes.io/docs/tasks/tools/install-kubectl-linux/")),
        KubectlPlatform.MacOS => new("macOS",
            "Open Terminal. With Homebrew already installed, run the command below. Otherwise, use the official guide to download the Intel or Apple Silicon binary and add its folder to PATH. These instructions cover kubectl; current BoostSSH Desktop releases target Windows and Linux.",
            "brew install kubectl",
            new("https://kubernetes.io/docs/tasks/tools/install-kubectl-macos/")),
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    internal static KubectlPlatform Detect() => OperatingSystem.IsWindows() ? KubectlPlatform.Windows
        : OperatingSystem.IsMacOS() ? KubectlPlatform.MacOS : LinuxPlatform(File.ReadAllText);

    internal static KubectlPlatform LinuxPlatform(Func<string, string> read)
    {
        string release;
        try
        {
            try { release = read("/etc/os-release"); }
            catch (FileNotFoundException) { release = read("/usr/lib/os-release"); }
            catch (DirectoryNotFoundException) { release = read("/usr/lib/os-release"); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return KubectlPlatform.Linux;
        }
        string? id = null;
        foreach (string line in release.Split('\n'))
        {
            var entry = line.Trim();
            if (entry.StartsWith("ID=", StringComparison.Ordinal))
            {
                string value = entry[3..].Trim();
                id = value is "ubuntu" or "\"ubuntu\"" or "'ubuntu'" ? "ubuntu" : value;
            }
        }
        return id == "ubuntu" ? KubectlPlatform.Ubuntu : KubectlPlatform.Linux;
    }
}
