namespace BoostSSH.Kubernetes;

// API compatibility lanes from the Android contract. These describe the
// embedded engine, never a version or path for user-installed CLIs.
internal sealed record Release(int Minor, string Kubectl, string Helm)
{
    internal const string Auto = "Auto";
    public string Label => $"1.{Minor}";

    internal static readonly Release[] All =
    [
        new(35, "1.35.12", "4.1.4"),
        new(36, "1.36.8", "4.2.4"),
        new(37, "1.37.4", "4.3.3"),
        new(38, "1.38.0", "4.3.3")
    ];

    internal static Release Pin(string label) =>
        All.SingleOrDefault(x => x.Label == label)
        ?? throw new InvalidDataException("This API version is unavailable. Choose a listed version.");

    internal static Release Closest(int major, int minor)
    {
        if (major != 1 || minor < 0) throw new InvalidDataException("Unsupported Kubernetes version.");
        return All.OrderBy(x => Math.Abs(x.Minor - minor)).ThenByDescending(x => x.Minor).First();
    }
}
