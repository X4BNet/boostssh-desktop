using CommandDotNet;
using BoostSSH.Launching;

namespace BoostSSH;

internal static class CommandLine
{
    internal static (int Code, LaunchRequest? Request) Parse(string[] args)
    {
        var previous = LaunchCommands.Result.Value;
        var result = new ParsedLaunch();
        LaunchCommands.Result.Value = result;
        try
        {
            int code = new AppRunner<LaunchCommands>().Run(args);
            return (code, code == 0 ? result.Request : null);
        }
        catch (ArgumentException error) { Console.Error.WriteLine(error.Message); return (2, null); }
        finally { LaunchCommands.Result.Value = previous; }
    }
}

// CommandDotNet creates command instances. AsyncLocal keeps concurrent parser
// invocations independent without introducing a global callback or service locator.
internal sealed class ParsedLaunch { internal LaunchRequest? Request; }

public sealed class LaunchCommands
{
    internal static readonly AsyncLocal<ParsedLaunch?> Result = new();

    [DefaultCommand]
    public int Launch(LaunchOptions options) => Save(options, null);

    [Command("open", Description = "Open a saved connection by ID.")]
    public int Connect([Operand] string id, LaunchOptions options) => Save(options, id);

    [Command("ssh", Description = "Open an ad hoc SSH destination without saving it.")]
    public int Ssh([Operand] string endpoint, LaunchOptions options)
    {
        if (options.Destination != null) throw new ArgumentException("Specify the destination only once.");
        options.Destination = endpoint;
        return Save(options, null);
    }

    [Command("start-agent", Description = "Start the configured SSH agent in the notification area.")]
    public int Agent(LaunchOptions options) { options.Agent = true; return Save(options, null); }

    private static int Save(LaunchOptions options, string? id)
    {
        if (id != null && options.Connect != null) throw new ArgumentException("Specify the connection only once.");
        var request = new LaunchRequest(Guid.NewGuid(), id ?? options.Connect, options.Destination,
            options.Protocol, options.Username, options.Port, options.Name, options.Snippet,
            options.NewWindow, options.Tab, options.Agent, options.ProfileId, options.Vault);
        request.Validate();
        Result.Value!.Request = request;
        return 0;
    }
}

public sealed class LaunchOptions : IArgumentModel
{
    [Option("connect", Description = "Saved connection ID.")] public string? Connect { get; set; }
    [Option("destination", Description = "Ad hoc user@host[:port] or local shell name.")] public string? Destination { get; set; }
    [Option("protocol", Description = "ssh, mosh, telnet, or local.")] public string Protocol { get; set; } = "ssh";
    [Option("username")] public string? Username { get; set; }
    [Option("port")] public int? Port { get; set; }
    [Option("name")] public string? Name { get; set; }
    [Option("snippet", Description = "Saved startup snippet ID; confirmation is still required.")] public string? Snippet { get; set; }
    [Option("new-window")] public bool NewWindow { get; set; }
    [Option("tab")] public bool Tab { get; set; }
    [Option("agent")] public bool Agent { get; set; }
    [Option("profile-id", Description = "Require the catalogue's local profile identity.")] public string? ProfileId { get; set; }
    [Option("vault", Description = "Require the catalogue's address-book identity.")] public string? Vault { get; set; }
}
