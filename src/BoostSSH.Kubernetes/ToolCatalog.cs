using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("windows")]

namespace BoostSSH.Kubernetes;

internal sealed record Release(int Minor, string Kubectl, string Helm)
{
    internal const string Auto = "Auto";
    public string Label => $"1.{Minor}";

    // Mirror the versions in native/kubernetes/releases.lock.json. The Android ZIP hashes
    // are ABI-specific and cannot authenticate the corresponding upstream Windows builds.
    internal static readonly Release[] All =
    [
        new(35, "1.35.12", "4.1.4"),
        new(36, "1.36.8", "4.2.4"),
        new(37, "1.37.4", "4.3.3"),
        new(38, "1.38.0", "4.3.3")
    ];

    internal static Release Pin(string label) =>
        All.SingleOrDefault(x => x.Label == label)
        ?? throw new InvalidDataException("This pinned client is unavailable. Choose a listed version.");

    internal static Release Closest(int major, int minor)
    {
        if (major != 1 || minor < 0) throw new InvalidDataException("Unsupported Kubernetes version.");
        return All.OrderBy(x => Math.Abs(x.Minor - minor)).ThenByDescending(x => x.Minor).First();
    }

    // SHA-256 values published at the kubectl.exe.sha256 and helm-*.zip.sha256sum
    // endpoints on dl.k8s.io and get.helm.sh respectively. No runtime trust-on-first-use.
    private static readonly Dictionary<string, (string X64, string Arm64)> Digests = new()
    {
        ["1.35.12"] = ("df17980a56974926afe33c0389438ec1a189c2e47ae88c94804173ee05ec1e90",
                       "334c08b042a66b83b61a4c5473e1ad1dd055d1d2fec9494367f977c81f2ff57c"),
        ["1.36.8"] = ("e6674d529c08c2baa4dd92e37e4911f673d354c444e92337728b688e026632e5",
                      "02aa76f8ae031b829cbf4d559328a68c1244f13daadeb1f450d92746993623f0"),
        ["1.37.4"] = ("f167b827e2592ab050128d6d73c6d369fad6e6092b89c27ef1c48b923688acee",
                      "70169e0334a33371bd9581b30ccbc74fb74c862154c8695a3db13256c1608d17"),
        ["1.38.0"] = ("c3e0e4e867cb37aa0e84cb40d7a371701381d9d456798d5fa723dc3b440fbd63",
                      "506ecf235394f623acaa617ca7fdde68c1b51ae6030fcbd61b149ec1ea57524f"),
        ["4.1.4"] = ("bd60f567f667631a2c9b698dfabe5e3cd52eaaf4264163c0a9cae566db8560e8",
                     "d0a651026da4a26b28bdfc3d455ce3dfacbc267182dc2225c2172b1dcc549643"),
        ["4.2.4"] = ("e94d83a4706fd82078c98dade2079fa9d9680c1c2bfb93bfc304ee6bc2412a32",
                     "dbe8b49ea9877abe3d77354a792efb01920da9f65a492fcb8b4fce4e08bbae8f"),
        ["4.3.3"] = ("ba71dfd72058f833fdbda342c8679afe934e5685b453c8adb5eea32ed56b8d18",
                     "1ceedde39647d3ea2a06d1d2af3ef0e9133834400948339243c0032fb6b0a074")
    };

    internal ToolPackage Package(bool helm, Architecture architecture)
    {
        string version = helm ? Helm : Kubectl;
        var hashes = Digests[version];
        var (arch, hash) = architecture switch
        {
            Architecture.X64 => ("amd64", hashes.X64),
            Architecture.Arm64 => ("arm64", hashes.Arm64),
            _ => throw new PlatformNotSupportedException()
        };
        return helm
            ? new(new($"https://get.helm.sh/helm-v{version}-windows-{arch}.zip"), hash,
                  $"windows-{arch}/helm.exe")
            : new(new($"https://dl.k8s.io/release/v{version}/bin/windows/{arch}/kubectl.exe"), hash, null);
    }
}

internal sealed record ToolPackage(Uri Address, string Digest, string? Entry);
