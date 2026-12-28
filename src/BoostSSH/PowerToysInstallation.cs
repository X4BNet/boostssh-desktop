using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace BoostSSH;

internal enum PowerToysInstallResult { Cancelled, Included, InstallerOpened }

internal static class PowerToysInstallation
{
    private const string ProviderClass = "683B7A19-142C-42AF-81B2-BA3726D1431E";
    private static readonly XNamespace AppExtension = "http://schemas.microsoft.com/appx/manifest/uap/windows10/3";
    private static readonly XNamespace Com = "http://schemas.microsoft.com/appx/manifest/com/windows10";

    internal static Task<PowerToysInstallResult> Install(Window owner, CancellationToken token) =>
        Install(Paths.IsPackaged, Path.GetDirectoryName(Environment.ProcessPath!)!,
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            async () =>
            {
                var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Choose the BoostSSH PowerToys companion",
                    AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("BoostSSH companion package") { Patterns = ["*.msix"] }]
                });
                return files.FirstOrDefault()?.TryGetLocalPath();
            },
            file =>
            {
                using var process = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            }, token);

    internal static async Task<PowerToysInstallResult> Install(bool packaged, string directory, string architecture,
        Func<Task<string?>> choosePackage, Action<string> openInstaller, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (packaged) return PowerToysInstallResult.Included;
        string? file = FindPackage(directory, architecture) ?? await choosePackage();
        if (file == null) return PowerToysInstallResult.Cancelled;
        file = Path.GetFullPath(file);
        await Task.Run(() => ValidatePackage(file, architecture), token);
        // Closing Settings while inspecting a package must not open another app.
        token.ThrowIfCancellationRequested();
        openInstaller(file);
        return PowerToysInstallResult.InstallerOpened;
    }

    internal static string? FindPackage(string directory, string architecture)
    {
        string conventional = Path.Combine(directory, "BoostSSH.CommandPalette.msix");
        if (File.Exists(conventional)) return conventional;
        if (!Directory.Exists(directory)) return null;
        var candidates = Directory.EnumerateFiles(directory, "BoostSSH-CommandPalette-*.msix")
            .Where(file => Path.GetFileName(file).EndsWith("-win-" + architecture + ".msix", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(file).EndsWith("-win-" + architecture + "-TEST.msix", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    internal static void ValidatePackage(string file, string architecture)
    {
        const string invalid = "Choose a BoostSSH PowerToys companion .msix package for this version of Windows.";
        if (!Path.GetExtension(file).Equals(".msix", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(invalid);
        if (new FileInfo(file).Length > 512L * 1024 * 1024) throw new InvalidDataException(invalid);
        using var archive = ZipFile.OpenRead(file);
        var manifest = archive.GetEntry("AppxManifest.xml");
        if (manifest == null || manifest.Length > 256 * 1024)
            throw new InvalidDataException(invalid);
        using var contents = manifest.Open();
        using var reader = XmlReader.Create(contents, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256 * 1024
        });
        var document = XDocument.Load(reader);
        var identity = document.Root?.Element(document.Root.Name.Namespace + "Identity");
        string? target = (string?)identity?.Attribute("ProcessorArchitecture");
        var extensions = document.Descendants(AppExtension + "AppExtension")
            .Where(e => (string?)e.Attribute("Name") == "com.microsoft.commandpalette"
                && (string?)e.Attribute("Id") == "BoostSSH.ConnectionSearch").ToArray();
        var servers = document.Descendants(Com + "ExeServer").ToArray();
        var server = servers.Length == 1 ? servers[0] : null;
        if (target != architecture || extensions.Length != 1 ||
            !extensions[0].Descendants().Any(e => e.Name.LocalName == "CreateInstance"
                && (string?)e.Attribute("ClassId") == ProviderClass) ||
            server == null || (string?)server.Attribute("Executable") != "BoostSSH.CommandPalette.exe" ||
            (string?)server.Attribute("Arguments") != "-RegisterProcessAsComServer" ||
            !server.Elements(Com + "Class").Any(e => (string?)e.Attribute("Id") == ProviderClass))
            throw new InvalidDataException(invalid);
        // This identifies the companion; Windows App Installer verifies its
        // signature, publisher trust, and installation requirements.
    }
}
