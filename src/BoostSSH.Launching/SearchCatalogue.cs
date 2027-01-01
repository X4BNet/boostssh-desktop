using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BoostSSH.Launching;

public sealed record SearchConnection(string Id, string Name, string Host, int Port, string Protocol,
    string Username, string Group);
public sealed record SearchTarget(string? Executable, string? AppUserModelId);
public sealed record SearchCatalogue(string ProfileId, string VaultId, SearchTarget Target,
    SearchConnection[] Connections, bool Locked = false, int Version = 1)
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxConnections = 10_000;

    public static string DirectoryPath => Environment.GetEnvironmentVariable("BOOSTSSH_SEARCH_DIR") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoostSSH", "Search");

    public static SearchCatalogue Read(string file)
    {
        using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > MaxBytes) throw new InvalidDataException("Catalogue is too large.");
        var catalogue = JsonSerializer.Deserialize<SearchCatalogue>(input) ?? throw new InvalidDataException();
        if (catalogue.Version != 1 || catalogue.ProfileId is not { Length: 16 } ||
            !catalogue.ProfileId.All(char.IsAsciiHexDigit) || catalogue.VaultId is not { Length: > 0 and <= 1024 } ||
            Path.GetFileNameWithoutExtension(file) != catalogue.ProfileId ||
            catalogue.Connections is not { Length: <= MaxConnections } ||
            catalogue.Locked && catalogue.Connections.Length != 0)
            throw new InvalidDataException("Invalid catalogue.");
        catalogue.ValidateTarget();
        if (!catalogue.Connections.All(CanList)) throw new InvalidDataException("Invalid connection.");
        return catalogue;
    }

    public static SearchCatalogue Create(string profile, string vault, SearchTarget target,
        IEnumerable<SearchConnection> connections)
    {
        var catalogue = new SearchCatalogue(profile, vault, target, []);

        // Count the escaped UTF-8 bytes inside the empty array, including separators.
        int remaining = MaxBytes - JsonSerializer.SerializeToUtf8Bytes(catalogue).Length;
        List<SearchConnection> entries = [];
        foreach (var entry in connections.Where(CanList).Take(MaxConnections))
        {
            remaining -= JsonSerializer.SerializeToUtf8Bytes(entry).Length + (entries.Count == 0 ? 0 : 1);
            if (remaining < 0) break;
            entries.Add(entry);
        }
        return catalogue with { Connections = entries.ToArray() };
    }

    private static bool CanList(SearchConnection? c)
    {
        static bool Text(string? value) => value is { Length: <= 1024 } && !value.Any(char.IsControl);
        return c is { Port: >= 1 and <= 65535, Protocol: "ssh" or "mosh" or "telnet" or "local" } &&
            Text(c.Id) && Text(c.Name) && Text(c.Host) && Text(c.Username) && Text(c.Group);
    }

    public void ValidateTarget()
    {
        if (Target == null || (Target.Executable == null) == (Target.AppUserModelId == null))
            throw new InvalidDataException("Choose one application target.");
        if (Target.Executable is { } exe &&
            (!Path.IsPathFullyQualified(exe) || exe.Any(char.IsControl) ||
             Path.GetFileName(exe) is not ("BoostSSH.exe" or "BoostSSH-win-x64.exe" or "BoostSSH-win-arm64.exe" or "BoostSSH")))
            throw new InvalidDataException("Invalid BoostSSH executable.");
        if (Target.AppUserModelId is { } id &&
            (!id.EndsWith("!BoostSSH", StringComparison.Ordinal) || id.Length > 160 || id.IndexOf('!') < 3 || id.Count(c => c == '!') != 1 ||
             id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or '!'))))
            throw new InvalidDataException("Invalid packaged application.");
    }

    public string[] Arguments(string? connection = null) => connection == null ? [] :
        ["--connect", connection, "--profile-id", ProfileId, "--vault", VaultId];

    public void Launch(string? connection = null)
    {
        ValidateTarget();
        var arguments = Arguments(connection);
        if (Target.Executable is { } exe)
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            // PowerToys must not accidentally inherit a developer's isolated profile.
            start.Environment.Remove("BOOSTSSH_DATA_DIR");
            foreach (var arg in arguments) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("Unable to start BoostSSH.");
        }
        else
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Packaged activation requires Windows.");
            var activation = (IApplicationActivationManager)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), true)!)!;
            try
            {
                // All tokens are quoted individually for Windows application activation.
                Marshal.ThrowExceptionForHR(activation.ActivateApplication(Target.AppUserModelId!,
                    string.Join(" ", arguments.Select(Quote)), 0, out _));
            }
            finally { Marshal.ReleaseComObject(activation); }
        }
    }

    internal static string Quote(string value)
    {
        var result = new System.Text.StringBuilder().Append((char)34);
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == (char)92) { slashes++; continue; }
            result.Append((char)92, c == (char)34 ? slashes * 2 + 1 : slashes);
            result.Append(c);
            slashes = 0;
        }
        return result.Append((char)92, slashes * 2).Append((char)34).ToString();
    }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);
    }
}
