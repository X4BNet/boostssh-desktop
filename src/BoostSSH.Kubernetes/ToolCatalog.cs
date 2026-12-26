using System.Runtime.InteropServices;

namespace BoostSSH.Kubernetes;

internal sealed record Release(int Minor, string Kubectl, string Helm)
{
    internal const string Auto = "Auto";
    public string Label => $"1.{Minor}";

    // The shared contract pins the client pairs. Each upstream build has a separate digest.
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

    internal ToolPackage Package(bool helm, Architecture architecture, ToolPlatform? platform = null) =>
        (platform ?? ToolPlatform.Current).Package(helm, helm ? Helm : Kubectl, architecture);
}

internal sealed record ToolPlatform(string System, string Suffix, string ArchiveExtension,
    IReadOnlyDictionary<string, (string X64, string Arm64)> Digests)
{
    internal static ToolPlatform Current => OperatingSystem.IsLinux() ? Linux : Windows;

    // Pinned from the upstream kubectl[.exe].sha256 and helm-*.sha256sum endpoints.
    internal static readonly ToolPlatform Windows = new("windows", ".exe", ".zip",
        new Dictionary<string, (string, string)>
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
    });

    internal static readonly ToolPlatform Linux = new("linux", "", ".tar.gz",
        new Dictionary<string, (string, string)>
    {
        ["1.35.12"] = ("8f92535a14b567adbda5b48f8192105ad42f53027d9b5f9edb869451809917e6",
                       "5b00a68918f73c03b370264504ba5d378b39493d3267130b69f29cab0e019569"),
        ["1.36.8"] = ("ce77dd448bc306a1dee7b5913fa805b2dd1d6039340b8032b17be1b1c0c79f4d",
                      "3ad73beb978d0457a1f5368c79dd8bbc0b2205bce24ed74c7a14c305bb7b7beb"),
        ["1.37.4"] = ("dbb78632a3ce9f64c5dbe98bf4200d3063ef67f806745cdf95caf0e1497f4ca8",
                      "266da77a984d697e61062c7e37ddfee81b95804913ea7e564a9188a04784d871"),
        ["1.38.0"] = ("1926169e7cc6b4db41157ea544fb523ef2bf610602d2685839e5628fea9c6cdd",
                      "221b7e17e75568a6b65f8c73e8c2db5392784c0083328b83e9c80e603817eee0"),
        ["4.1.4"] = ("70b2c30a19da4db264dfd68c8a3664e05093a361cefd89572ffb36f8abfa3d09",
                     "13d03672be289045d2ff00e4e345d61de1c6f21c1257a45955a30e8ae036d8f1"),
        ["4.2.4"] = ("c306b46f719b0a4da32d0f78ee21bf90ce8d602f15b22ab753f0674d1670a7f3",
                     "564de2191b881e9f71b5606b25345821ea1682f06ab90499d3ab22b530176da1"),
        ["4.3.3"] = ("6cdf79e68da335e67f615c89c9ff090ff4733dbfef5ee8fd5f93ffbdd7460656",
                     "4df87b2eb63600185b960efb3eb16524e4cc50a0165555943639fae4ca462637")
    });

    internal ToolPackage Package(bool helm, string version, Architecture architecture)
    {
        var hashes = Digests[version];
        var (arch, hash) = architecture switch
        {
            Architecture.X64 => ("amd64", hashes.X64),
            Architecture.Arm64 => ("arm64", hashes.Arm64),
            _ => throw new PlatformNotSupportedException()
        };
        return helm
            ? new(new($"https://get.helm.sh/helm-v{version}-{System}-{arch}{ArchiveExtension}"), hash,
                  $"{System}-{arch}/helm{Suffix}", this, version)
            : new(new($"https://dl.k8s.io/release/v{version}/bin/{System}/{arch}/kubectl{Suffix}"), hash, null, this, version);
    }
}

internal sealed record ToolPackage(Uri Address, string Digest, string? Entry, ToolPlatform Platform, string Version)
{
    internal ToolDownload Download => new(Entry == null ? "kubectl" : "Helm", Version, Address.Host);
}

// The desktop sees the public description only. The broker selects the URI and digest.
internal sealed record ToolDownload(string Name, string Version, string Host);
