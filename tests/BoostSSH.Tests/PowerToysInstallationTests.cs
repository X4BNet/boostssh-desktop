using System.IO.Compression;
using System.Xml.Linq;

namespace BoostSSH.Tests;

public sealed class PowerToysInstallationTests
{
    private static string Package(string folder, string name = "BoostSSH.CommandPalette.msix",
        Func<XDocument, XDocument>? change = null, string? contents = null)
    {
        string file = Path.Combine(folder, name);
        using var archive = ZipFile.Open(file, ZipArchiveMode.Create);
        using var stream = new StreamWriter(archive.CreateEntry("AppxManifest.xml").Open());
        var doc = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "CommandPaletteManifest.xml"));
        if (change != null) doc = change(doc);
        stream.Write(contents ?? doc.ToString());
        return file;
    }

    [Fact]
    public async Task StoreBuildUsesTheIncludedCompanionWithoutLaunchingAnInstaller()
    {
        int picks = 0, opens = 0;
        var result = await PowerToysInstallation.Install(true, "", "x64",
            () => { picks++; return Task.FromResult<string?>(null); }, _ => opens++,
            TestContext.Current.CancellationToken);
        Assert.Equal(PowerToysInstallResult.Included, result);
        Assert.Equal(0, picks);
        Assert.Equal(0, opens);
    }

    [Fact]
    public async Task PortableBuildOpensTheValidatedAdjacentPackage()
    {
        using var fixture = new ProfileFixture();
        string package = Package(fixture.Folder);
        string? opened = null;
        var result = await PowerToysInstallation.Install(false, fixture.Folder, "x64",
            () => throw new InvalidOperationException("Must use adjacent package."), file => opened = file,
            TestContext.Current.CancellationToken);
        Assert.Equal(PowerToysInstallResult.InstallerOpened, result);
        Assert.Equal(package, opened);
    }

    [Fact]
    public async Task PortableBuildCanSelectAPackageAndCancelWithoutSideEffects()
    {
        using var fixture = new ProfileFixture();
        string selected = Package(fixture.Folder, "selected.msix");
        int opens = 0;
        var result = await PowerToysInstallation.Install(false, fixture.Folder, "x64",
            () => Task.FromResult<string?>(selected), file => { Assert.Equal(selected, file); opens++; },
            TestContext.Current.CancellationToken);
        Assert.Equal(PowerToysInstallResult.InstallerOpened, result);
        Assert.Equal(1, opens);
        result = await PowerToysInstallation.Install(false, fixture.Folder, "x64",
            () => Task.FromResult<string?>(null), _ => opens++, TestContext.Current.CancellationToken);
        Assert.Equal(PowerToysInstallResult.Cancelled, result);
        Assert.Equal(1, opens);
    }

    [Fact]
    public void VersionedPackagesMustMatchArchitectureAndBeUnambiguous()
    {
        using var fixture = new ProfileFixture();
        string x64 = Package(fixture.Folder, "BoostSSH-CommandPalette-1.0.0-win-x64-TEST.msix");
        string arm64 = Package(fixture.Folder, "BoostSSH-CommandPalette-1.0.0-win-arm64.msix");
        Assert.Equal(x64, PowerToysInstallation.FindPackage(fixture.Folder, "x64"));
        Assert.Equal(arm64, PowerToysInstallation.FindPackage(fixture.Folder, "arm64"));
        Package(fixture.Folder, "BoostSSH-CommandPalette-2.0.0-win-x64.msix");
        Assert.Null(PowerToysInstallation.FindPackage(fixture.Folder, "x64"));
        string conventional = Package(fixture.Folder);
        Assert.Equal(conventional, PowerToysInstallation.FindPackage(fixture.Folder, "x64"));
        Assert.Null(PowerToysInstallation.FindPackage(Path.Combine(fixture.Folder, "missing"), "x64"));
    }

    [Theory]
    [InlineData("architecture")]
    [InlineData("other-extension")]
    [InlineData("desktop-package")]
    [InlineData("wrong-server")]
    [InlineData("wrong-server-arguments")]
    [InlineData("missing-provider-class")]
    [InlineData("missing-identity")]
    [InlineData("multiple-servers")]
    [InlineData("missing-manifest")]
    [InlineData("oversize-manifest")]
    [InlineData("dtd")]
    [InlineData("wrong-file-type")]
    public async Task RejectsUnrelatedOrMalformedPackagesBeforeOpeningWindows(string kind)
    {
        using var fixture = new ProfileFixture();
        string file = kind == "missing-manifest" ? Path.Combine(fixture.Folder, "empty.msix") :
            Package(fixture.Folder, kind == "wrong-file-type" ? "wrong.zip" : "selected.msix", doc =>
            {
                XElement Node(string local) => doc.Descendants().First(e => e.Name.LocalName == local);
                switch (kind)
                {
                    case "architecture": Node("Identity").SetAttributeValue("ProcessorArchitecture", "arm64"); break;
                    case "other-extension": Node("AppExtension").SetAttributeValue("Name", "another.extension"); break;
                    case "desktop-package": Node("CreateInstance").SetAttributeValue("ClassId", "911EA305-5741-4C9B-BC74-608992C84866"); break;
                    case "wrong-server": Node("ExeServer").SetAttributeValue("Executable", "Other.exe"); break;
                    case "wrong-server-arguments": Node("ExeServer").SetAttributeValue("Arguments", "-Help"); break;
                    case "missing-provider-class": Node("Class").Remove(); break;
                    case "missing-identity": Node("Identity").Remove(); break;
                    case "multiple-servers": Node("ComServer").Add(new XElement(Node("ExeServer"))); break;
                }
                return doc;
            }, kind switch
            {
                "oversize-manifest" => new string('x', 256 * 1024 + 1),
                "dtd" => "<!DOCTYPE Package [<!ENTITY host SYSTEM 'file:///unavailable'>]><Package>&host;</Package>",
                _ => null
            });
        if (kind == "missing-manifest") { using var empty = ZipFile.Open(file, ZipArchiveMode.Create); }
        bool opened = false;
        Task<PowerToysInstallResult> Install() => PowerToysInstallation.Install(false, fixture.Folder, "x64",
            () => Task.FromResult<string?>(file), _ => opened = true, TestContext.Current.CancellationToken);
        if (kind == "dtd") await Assert.ThrowsAsync<System.Xml.XmlException>(Install);
        else await Assert.ThrowsAsync<InvalidDataException>(Install);
        Assert.False(opened);
    }

    [Fact]
    public async Task ClosingSettingsBeforeSelectionCompletesDoesNotOpenAnInstaller()
    {
        using var fixture = new ProfileFixture();
        string file = Package(fixture.Folder, "selected.msix");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bool opened = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PowerToysInstallation.Install(false, fixture.Folder, "x64",
            () => { cancellation.Cancel(); return Task.FromResult<string?>(file); }, _ => opened = true,
            cancellation.Token));
        Assert.False(opened);
    }
}
