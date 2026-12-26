namespace BoostSSH;

internal static class Paths
{
    public static string Root { get; } = Environment.GetEnvironmentVariable("BOOSTSSH_DATA_DIR") is string path
        && Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "BoostSSH");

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
