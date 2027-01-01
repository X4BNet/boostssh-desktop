using System.Text.Json;
using BoostSSH.CommandPalette;
using BoostSSH.Launching;

namespace BoostSSH.CommandPalette.Windows.Tests;

public sealed class ProviderTests
{
    [Fact]
    public void PublishesConnectionsAtRootAndRefreshesLockedAndRemovedProfiles()
    {
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var catalogue = new SearchCatalogue("0123456789ABCDEF", "vault", new(null, "BoostSSH.Test_abcdef!BoostSSH"),
                [new("connection", "Database", "db.invalid", 2222, "ssh", "alice", "Development")]);
            string file = Path.Combine(folder, catalogue.ProfileId + ".json");
            File.WriteAllText(file, JsonSerializer.Serialize(catalogue));
            using var provider = new ConnectionsProvider(folder);
            var items = provider.TopLevelCommands();
            Assert.Equal(2, items.Length);
            Assert.Contains("Database", items[1].Title);
            Assert.Contains("alice@db.invalid:2222", items[1].Subtitle);
            Assert.Contains("Development", items[1].Subtitle);
            string commandId = items[1].Command.Id;
            Assert.Same(items[1].Command, provider.GetCommand(commandId));
            Assert.Null(provider.GetCommand("missing"));
            File.WriteAllText(file, JsonSerializer.Serialize(catalogue with
            {
                Connections = [new("shell", "Shell", "pwsh", 22, "local", "", "")]
            }));
            provider.Refresh();
            Assert.Equal("local://pwsh", provider.TopLevelCommands()[1].Subtitle);
            File.WriteAllText(file, JsonSerializer.Serialize(catalogue with { Locked = true, Connections = [] }));
            provider.Refresh();
            Assert.Equal("Unlock BoostSSH", Assert.Single(provider.TopLevelCommands()).Title);
            Assert.Null(provider.GetCommand(commandId));
            File.WriteAllText(Path.Combine(folder, "bad.json"), "{}");
            provider.Refresh();
            Assert.Single(provider.TopLevelCommands());
            File.Delete(file);
            provider.Refresh();
            Assert.Contains("Set up", Assert.Single(provider.TopLevelCommands()).Title);
            provider.Refresh();
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void PortableAndPackagedProvidersDoNotCrossProfiles()
    {
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var portable = new SearchCatalogue("0123456789ABCDEF", "portable",
                new(Path.Combine(folder, "BoostSSH.exe"), null), []);
            var packaged = new SearchCatalogue("FEDCBA9876543210", "store",
                new(null, "BoostSSH.Test_abcdef!BoostSSH"), []);
            foreach (var catalogue in new[] { portable, packaged })
                File.WriteAllText(Path.Combine(folder, catalogue.ProfileId + ".json"), JsonSerializer.Serialize(catalogue));
            using var standalone = new ConnectionsProvider(folder, portableOnly: true);
            using var embedded = new ConnectionsProvider(folder, "BoostSSH.Test_abcdef");
            Assert.Equal("Portable profile", Assert.Single(standalone.TopLevelCommands()).Subtitle);
            Assert.Equal("Microsoft Store profile", Assert.Single(embedded.TopLevelCommands()).Subtitle);
            using var other = new ConnectionsProvider(folder, "Another.Package_abcdef");
            Assert.Contains("Set up", Assert.Single(other.TopLevelCommands()).Title);
            standalone.Dispose();
            standalone.Refresh();
        }
        finally { Directory.Delete(folder, true); }
    }
}
