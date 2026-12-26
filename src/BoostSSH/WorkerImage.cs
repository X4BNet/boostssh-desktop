using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;

namespace BoostSSH;

internal static class WorkerImage
{
    // The single-file publisher sets IncludeAllContentForSelfExtract. The location of the
    // extracted managed assembly is the directory containing the checked native worker.
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "IncludeAllContentForSelfExtract is required. An empty location fails closed.")]
    internal static FileStream? OpenBundled()
    {
        var assembly = typeof(WorkerImage).Assembly;
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == "BoostSSH.Worker.SHA256");
        if (metadata == null) return null; // Framework-dependent builds run their managed worker.
        // Linux keeps the executable beside the launcher so the archive can
        // preserve its executable bits. Windows extracts the single-file payload.
        if (OperatingSystem.IsLinux())
        {
            // AppContext.BaseDirectory may be the single-file extraction cache.
            string launcher = Environment.ProcessPath ?? throw new InvalidDataException("Missing launcher path.");
            return OpenVerified(Path.Combine(Path.GetDirectoryName(launcher)!, "BoostSSH.Worker"), metadata.Value);
        }
        var directory = Path.GetDirectoryName(assembly.Location);
        if (string.IsNullOrEmpty(directory)) throw new InvalidDataException("Missing extraction directory.");
        return OpenVerified(Path.Combine(directory, "BoostSSH.Worker.exe"), metadata.Value);
    }

    internal static FileStream OpenVerified(string path, string? digest)
    {
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Bundled worker verification failed.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }
}
