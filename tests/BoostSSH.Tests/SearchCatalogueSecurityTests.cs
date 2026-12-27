using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using BoostSSH.Launching;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class SearchCatalogueSecurityTests
{
    private const string Profile = "0123456789ABCDEF";
    private static SearchConnection Entry => new("connection-id", "Development", "dev.invalid", 22, "ssh", "alice", "");

    private sealed class CatalogueFile : IDisposable
    {
        private readonly string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        internal readonly string Folder = Path.Combine(Path.GetTempPath(), "BoostSSH.SearchTests-" + Guid.NewGuid().ToString("N"));
        internal string FilePath => Path.Combine(Folder, Profile + ".json");
        internal SearchTarget Target => new(Path.Combine(Folder, "BoostSSH.exe"), null);
        internal SearchCatalogue Valid => new(Profile, "vault", Target, [Entry]);
        internal CatalogueFile() => Directory.CreateDirectory(Folder);
        internal void Write(SearchCatalogue? catalogue) => File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(catalogue));
        public void Dispose()
        {
            Assert.Equal(temp, Path.GetDirectoryName(Path.GetFullPath(Folder)));
            Directory.Delete(Folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("version")]
    [InlineData("null-profile")]
    [InlineData("short-profile")]
    [InlineData("nonhex-profile")]
    [InlineData("different-profile")]
    [InlineData("null-vault")]
    [InlineData("empty-vault")]
    [InlineData("long-vault")]
    [InlineData("null-connections")]
    [InlineData("too-many-connections")]
    [InlineData("locked-with-connections")]
    public void UntrustedCataloguesCannotCrossTheirProfileOrEnvelopeBounds(string attack)
    {
        using var file = new CatalogueFile();
        var valid = file.Valid;
        var invalid = attack switch
        {
            "version" => valid with { Version = 2 },
            "null-profile" => valid with { ProfileId = null! },
            "short-profile" => valid with { ProfileId = "0123456789ABCDE" },
            "nonhex-profile" => valid with { ProfileId = "0123456789ABCDEG" },
            "different-profile" => valid with { ProfileId = "FEDCBA9876543210" },
            "null-vault" => valid with { VaultId = null! },
            "empty-vault" => valid with { VaultId = "" },
            "long-vault" => valid with { VaultId = new string('v', 1025) },
            "null-connections" => valid with { Connections = null! },
            "too-many-connections" => valid with { Connections = Enumerable.Repeat(Entry, 10001).ToArray() },
            "locked-with-connections" => valid with { Locked = true },
            _ => throw new ArgumentException(nameof(attack))
        };
        file.Write(invalid);
        Assert.Throws<InvalidDataException>(() => SearchCatalogue.Read(file.FilePath));
    }

    [Fact]
    public void CatalogueFileLimitIsInclusiveAndRejectsOversizeBeforeParsing()
    {
        using var file = new CatalogueFile();
        file.Write(file.Valid);
        using (var output = new FileStream(file.FilePath, FileMode.Open, FileAccess.Write))
        {
            output.Position = output.Length;
            byte[] padding = Enumerable.Repeat((byte)' ', 4096).ToArray();
            while (output.Position < 2 * 1024 * 1024)
                output.Write(padding.AsSpan(0, (int)Math.Min(padding.Length, 2 * 1024 * 1024 - output.Position)));
        }
        Assert.Equal(Entry, Assert.Single(SearchCatalogue.Read(file.FilePath).Connections));
        using (var output = new FileStream(file.FilePath, FileMode.Append, FileAccess.Write)) output.WriteByte((byte)' ');
        Assert.Throws<InvalidDataException>(() => SearchCatalogue.Read(file.FilePath));
        file.Write(null);
        Assert.Throws<InvalidDataException>(() => SearchCatalogue.Read(file.FilePath));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("zero-port")]
    [InlineData("large-port")]
    [InlineData("protocol")]
    public void InvalidSearchRowsAreRejectedBeforeTheyCanBeActivated(string attack)
    {
        using var file = new CatalogueFile();
        var invalid = attack switch
        {
            "null" => null!,
            "zero-port" => Entry with { Port = 0 },
            "large-port" => Entry with { Port = 65536 },
            "protocol" => Entry with { Protocol = "ftp" },
            _ => throw new ArgumentException(nameof(attack))
        };
        file.Write(file.Valid with { Connections = [invalid] });
        Assert.Throws<InvalidDataException>(() => SearchCatalogue.Read(file.FilePath));
    }

    [Theory]
    [InlineData("Id")]
    [InlineData("Name")]
    [InlineData("Host")]
    [InlineData("Username")]
    [InlineData("Group")]
    public void EveryDisplayedSearchFieldRejectsNullControlCharactersAndOverlongText(string field)
    {
        using var file = new CatalogueFile();
        foreach (string? value in new[] { null, "visible\nspoofed", new string('x', 1025) })
        {
            var invalid = field switch
            {
                "Id" => Entry with { Id = value! },
                "Name" => Entry with { Name = value! },
                "Host" => Entry with { Host = value! },
                "Username" => Entry with { Username = value! },
                "Group" => Entry with { Group = value! },
                _ => throw new ArgumentException(nameof(field))
            };
            file.Write(file.Valid with { Connections = [invalid] });
            Assert.Throws<InvalidDataException>(() => SearchCatalogue.Read(file.FilePath));
        }
    }

    [Theory]
    [InlineData("ssh")]
    [InlineData("mosh")]
    [InlineData("telnet")]
    [InlineData("local")]
    public void SupportedRowsPreserveBoundedMetadataAndSeparateActivationTokens(string protocol)
    {
        using var file = new CatalogueFile();
        var entry = Entry with { Protocol = protocol, Port = 65535, Name = new string('n', 1024), Username = "", Group = "" };
        file.Write(file.Valid with { VaultId = new string('v', 1024), Connections = [entry] });
        var catalogue = SearchCatalogue.Read(file.FilePath);
        Assert.Equal(entry, Assert.Single(catalogue.Connections));
        Assert.Empty(catalogue.Arguments());
        const string hostileId = "saved\" --destination attacker.invalid";
        Assert.Equal(new[] { "--connect", hostileId, "--profile-id", Profile, "--vault", catalogue.VaultId }, catalogue.Arguments(hostileId));
    }

    [Fact]
    public void ApplicationTargetsCannotSelectShellsAmbiguousTargetsOrMalformedPackageIds()
    {
        using var file = new CatalogueFile();
        SearchTarget?[] invalid =
        [
            null, new(null, null), new(file.Target.Executable, "Package!BoostSSH"),
            new("relative/BoostSSH.exe", null), new(Path.Combine(file.Folder, "cmd.exe"), null),
            new(Path.Combine(file.Folder, "bad\nsegment", "BoostSSH.exe"), null),
            new(null, "Package!Other"), new(null, "ab!BoostSSH"),
            new(null, "Package!Nested!BoostSSH"), new(null, new string('a', 161) + "!BoostSSH"),
            new(null, "Package?Name!BoostSSH"), new(null, "Package Name!BoostSSH"), new(null, "界Package!BoostSSH")
        ];
        foreach (var target in invalid)
        {
            file.Write(file.Valid with { Target = target! });
            Assert.Throws<InvalidDataException>(() => SearchCatalogue.Read(file.FilePath));
        }
        foreach (string name in new[] { "BoostSSH.exe", "BoostSSH-win-x64.exe", "BoostSSH-win-arm64.exe", "BoostSSH" })
            (file.Valid with { Target = new(Path.Combine(file.Folder, name), null) }).ValidateTarget();
        (file.Valid with { Target = new(null, "Package.Name-Id_123!BoostSSH") }).ValidateTarget();
    }

    [Fact]
    public void UnavailableApplicationTargetsFailWithoutStartingAnotherProgram()
    {
        using var file = new CatalogueFile();
        Assert.False(File.Exists(file.Target.Executable));
        Assert.Throws<Win32Exception>(() => file.Valid.Launch("saved-id"));
        if (!OperatingSystem.IsWindows())
            Assert.Throws<PlatformNotSupportedException>(() =>
                (file.Valid with { Target = new(null, "Package.Name!BoostSSH") }).Launch("saved-id"));
    }

    [Fact]
    public void SearchDirectoryOverrideIsExplicitAndRestoredAfterUse()
    {
        string? before = Environment.GetEnvironmentVariable("BOOSTSSH_SEARCH_DIR");
        try
        {
            Environment.SetEnvironmentVariable("BOOSTSSH_SEARCH_DIR", null);
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoostSSH", "Search"),
                SearchCatalogue.DirectoryPath);
            using var file = new CatalogueFile();
            Environment.SetEnvironmentVariable("BOOSTSSH_SEARCH_DIR", file.Folder);
            Assert.Equal(file.Folder, SearchCatalogue.DirectoryPath);
        }
        finally { Environment.SetEnvironmentVariable("BOOSTSSH_SEARCH_DIR", before); }
    }

    [Fact]
    public void SearchProjectionOmitsBlockedLoginsAndLockedMetadataAndDoesNotPublishInvalidTargets()
    {
        using var file = new CatalogueFile();
        var state = SyncState.CreateLocal();
        var visible = new SyncedConnection(Guid.NewGuid().ToString(), "Visible", "visible.invalid");
        var blocked = new SyncedConnection(Guid.NewGuid().ToString(), "Blocked", "blocked.invalid");
        state.Upsert(visible);
        state.Upsert(blocked);
        string key = "Connection:" + blocked.Id;
        var row = state.Snapshot.Get(key)!;
        state.Snapshot.Write(key, row with { Values = new(row.Values) { ["via"] = Guid.NewGuid().ToString() } }, state.Data.Device);
        var projected = SearchPublisher.Project(Profile, file.Target, state, false);
        Assert.Equal(visible.Id, Assert.Single(projected.Connections).Id);
        Assert.Empty(SearchPublisher.Project(Profile, file.Target, state, true).Connections);
        string directory = Path.Combine(file.Folder, "must-not-be-published");
        var publisher = new SearchPublisher(Profile, new(Path.Combine(file.Folder, "cmd.exe"), null), directory);
        Assert.Throws<InvalidDataException>(() => publisher.Publish(true, state, false));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void WindowsActivationQuotingPreservesTokensWithQuotesAndTrailingBackslashes()
    {
        Assert.Equal("\"\"", SearchCatalogue.Quote(""));
        if (!OperatingSystem.IsWindows()) return;
        string[] values = ["", "saved id", "id\" --destination attacker.invalid", "ends\\", "slashes\\\\and\\\"quote", "界", "semi;colon"];
        string line = "BoostSSH.exe " + string.Join(" ", values.Select(SearchCatalogue.Quote));
        nint argv = CommandLineToArgvW(line, out int count);
        Assert.NotEqual(IntPtr.Zero, argv);
        try
        {
            Assert.Equal(values.Length + 1, count);
            Assert.Equal(values, Enumerable.Range(1, count - 1)
                .Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * IntPtr.Size))).ToArray());
        }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
