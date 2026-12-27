using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BoostSSH;

internal static class Paths
{
    private static readonly Lazy<string?> package = new(() => OperatingSystem.IsWindows() ? CurrentPackage() : null);
    private static readonly Lazy<string> root = new(() => ResolveRoot(
        Environment.GetEnvironmentVariable("BOOSTSSH_DATA_DIR"), PackageFamilyName, PackageLocalState));

    internal static string? PackageFullName => package.Value;
    internal static string? PackageFamilyName => PackageFullName is { } full
        ? full[..full.IndexOf('_')] + full[full.LastIndexOf('_')..] : null;
    internal static bool IsPackaged => PackageFamilyName != null;
    public static string Root => root.Value;

    internal static string ResolveRoot(string? dataDirectory, string? packageFamily, Func<string> packageLocalState)
    {
        if (dataDirectory != null && Path.IsPathFullyQualified(dataDirectory))
            return Path.GetFullPath(dataDirectory);
        if (packageFamily == null)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "BoostSSH");

        // Windows can merge virtualized AppData with existing portable files. Use
        // the physical LocalState path for both the writer and its supervisor ID.
        string state = Path.TrimEndingDirectorySeparator(packageLocalState());
        if (!Path.IsPathFullyQualified(state) || !state.EndsWith(
                Path.DirectorySeparatorChar + Path.Combine(packageFamily, "LocalState"), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Windows did not return the package's local data folder.");
        return Path.Combine(state, "BoostSSH");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint length, [Out] char[] name);

    private static string? CurrentPackage()
    {
        const int NoPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE
        var name = new char[256];
        uint length = (uint)name.Length;
        return GetCurrentPackageFullName(ref length, name) switch
        {
            0 => OwnPackage(Environment.ProcessPath!, new string(name, 0, (int)length - 1)),
            NoPackage => null,
            int error => throw new Win32Exception(error)
        };
    }

    // A child of a packaged IDE can inherit that IDE's identity. BoostSSH's
    // MSIX always places the executable directly in its package directory.
    internal static string? OwnPackage(string executable, string fullName) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(executable)), fullName, StringComparison.OrdinalIgnoreCase)
            ? fullName : null;

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);

    private static string PackageLocalState()
    {
        // KF_FLAG_FORCE_APP_DATA_REDIRECTION returns ApplicationData.LocalFolder
        // for full-trust desktop packages on Windows 10 1709 and later.
        Guid localAppData = new("f1b32785-6fba-4fcf-9d55-7b8e7f157091");
        int result = SHGetKnownFolderPath(localAppData, 0x00080000, 0, out nint path);
        try
        {
            Marshal.ThrowExceptionForHR(result);
            return Marshal.PtrToStringUni(path) ?? throw new IOException("Missing package data folder.");
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    public static string ProfileId => InstanceIdFor(Root);

    internal static string InstanceIdFor(string path)
    {
        // A trailing separator does not create a separate profile or writer.
        path = Path.TrimEndingDirectorySeparator(path);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(path)))[..16];
    }

    internal static void EnsureProfile()
    {
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(Root);
    }

    public static void Log(Exception error)
    {
        try
        {
            EnsureProfile();
            // Do not include user data or exception messages from protocols and authentication.
            File.AppendAllText(Path.Combine(Root, "startup.log"),
                $"{DateTimeOffset.UtcNow:u} {error.GetType().Name} {error.StackTrace}{Environment.NewLine}");
        }
        catch (Exception) { /* A read-only profile may be the original failure. */ }
    }
}
