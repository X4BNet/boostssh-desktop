namespace BoostSSH;

internal static class Paths
{
    public static string Root { get; } = Environment.GetEnvironmentVariable("BOOSTSSH_DATA_DIR") is string path
        && Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoostSSH");

    public static string ProfileId => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(Root.ToUpperInvariant())))[..16];

    public static void Log(Exception error)
    {
        try
        {
            Directory.CreateDirectory(Root);
            // Do not include user data or exception messages from protocols and authentication.
            File.AppendAllText(Path.Combine(Root, "startup.log"),
                $"{DateTimeOffset.UtcNow:u} {error.GetType().Name} {error.StackTrace}{Environment.NewLine}");
        }
        catch (Exception) { /* A read-only profile may be the original failure. */ }
    }
}
