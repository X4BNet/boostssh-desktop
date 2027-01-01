using System.Text.Json;
using BoostSSH.Launching;
using BoostSSH.Sync;

namespace BoostSSH;

internal sealed class SearchPublisher(string profile, SearchTarget target, string directory)
{
    internal string FilePath => Path.Combine(directory, profile + ".json");

    internal static SearchCatalogue Project(string profile, SearchTarget target, SyncState state, bool locked)
    {
        if (locked) return new(profile, state.VaultId, target, [], Locked: true);
        var groups = state.Groups.ToDictionary(g => g.Id, g => g.Name);
        var blocked = state.BlockedConnections;
        return SearchCatalogue.Create(profile, state.VaultId, target, state.Connections
            .Where(c => !blocked.Contains(c.Id))
            // Imported local shells may lack a port. Use the editor's placeholder for the v1 format.
            .Select(c => new SearchConnection(c.Id, c.DisplayName(), c.Host,
                c.Protocol == "local" && c.Port is < 1 or > 65535 ? 22 : c.Port, c.Protocol, c.Username,
                groups.GetValueOrDefault(c.GroupId ?? "", ""))));
    }

    internal void Publish(bool enabled, SyncState state, bool locked)
    {
        if (!enabled) { File.Delete(FilePath); return; }
        var catalogue = Project(profile, target, state, locked);
        catalogue.ValidateTarget();
        Directory.CreateDirectory(directory);
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(catalogue));
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

internal sealed partial class CredentialBroker
{
    private void PublishSearch()
    {
        // Isolated developer/test profiles do not register globally.
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("BOOSTSSH_DATA_DIR") != null) return;
        try
        {
            var target = Paths.PackageFamilyName is { } family
                ? new SearchTarget(null, family + "!BoostSSH") : new SearchTarget(Environment.ProcessPath!, null);
            new SearchPublisher(Paths.ProfileId, target, SearchCatalogue.DirectoryPath)
                .Publish(store.Get<Preferences>("options")?.SearchConnections == true, Account.State, locked);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { Paths.Log(error); }
    }
}
