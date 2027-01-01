using BoostSSH.Launching;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace BoostSSH.CommandPalette;

public sealed partial class ConnectionsProvider : CommandProvider
{
    private readonly string directory;
    private readonly string? packageFamily;
    private readonly bool portableOnly;
    private readonly Timer timer;
    private readonly object gate = new();
    private string snapshot = "";
    private ICommandItem[] commands = [];
    private Dictionary<string, ICommand> byId = [];
    private bool disposed;

    public ConnectionsProvider() : this(SearchCatalogue.DirectoryPath, portableOnly: true) { }
    public ConnectionsProvider(string directory, string? packageFamily = null, bool portableOnly = false)
    {
        this.directory = directory;
        this.packageFamily = packageFamily;
        this.portableOnly = portableOnly;
        DisplayName = "BoostSSH";
        Frozen = false;
        Id = "boostssh.connections";
        Icon = new IconInfo("");
        Refresh();
        timer = new Timer(_ => Refresh(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public void Refresh()
    {
        lock (gate)
        {
            if (disposed) return;
            var sources = new List<SearchCatalogue>();
            try
            {
                if (Directory.Exists(directory))
                    foreach (string file in Directory.EnumerateFiles(directory, "*.json").Order())
                    {
                        try
                        {
                            var source = SearchCatalogue.Read(file);
                            if (portableOnly ? source.Target.Executable != null :
                                packageFamily == null || source.Target.AppUserModelId == packageFamily + "!BoostSSH")
                                sources.Add(source);
                        }
                        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
                            System.Text.Json.JsonException or ArgumentException) { }
                    }
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { }
            string next = System.Text.Json.JsonSerializer.Serialize(sources);
            if (next == snapshot) return;
            snapshot = next;
            var items = new List<ICommandItem>();
            var lookup = new Dictionary<string, ICommand>();
            void Add(string id, string title, string subtitle, SearchCatalogue catalogue, string? connection)
            {
                var command = new LaunchConnection(catalogue, connection) { Id = id };
                lookup[id] = command;
                items.Add(new CommandItem(command) { Title = title, Subtitle = subtitle, Icon = Icon });
            }
            foreach (var source in sources)
            {
                string key = source.ProfileId + ":" + source.VaultId;
                Add(key + ":open", source.Locked ? "Unlock BoostSSH" : "Open BoostSSH",
                    source.Target.AppUserModelId == null ? "Portable profile" : "Microsoft Store profile", source, null);
                foreach (var connection in source.Connections.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
                    Add(key + ":" + connection.Id, connection.Name + " · BoostSSH",
                        connection.Protocol + "://" + (connection.Username.Length == 0 ? "" : connection.Username + "@") +
                        connection.Host + (connection.Protocol == "local" ? "" : ":" + connection.Port) +
                        (connection.Group.Length == 0 ? "" : " · " + connection.Group),
                        source, connection.Id);
            }
            if (items.Count == 0)
                items.Add(new CommandItem(new NoOpCommand()) { Title = "Set up BoostSSH search",
                    Subtitle = "In BoostSSH Settings, enable Show saved connections in PowerToys search." });
            commands = [..items];
            byId = lookup;
        }
        RaiseItemsChanged();
    }

    public override ICommandItem[] TopLevelCommands() { lock (gate) return commands; }
    public override ICommand? GetCommand(string id) { lock (gate) return byId.GetValueOrDefault(id); }
    public override void Dispose() { lock (gate) { disposed = true; timer.Dispose(); } base.Dispose(); }

    private sealed partial class LaunchConnection(SearchCatalogue source, string? connection) : InvokableCommand
    {
        public override string Name => "Open";
        public override CommandResult Invoke()
        {
            try { source.Launch(connection); return CommandResult.Dismiss(); }
            catch (Exception error) when (error is InvalidDataException or IOException or System.ComponentModel.Win32Exception or
                System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            { return CommandResult.ShowToast("Could not open BoostSSH. Start the app and refresh its search registration in Settings."); }
        }
    }
}
