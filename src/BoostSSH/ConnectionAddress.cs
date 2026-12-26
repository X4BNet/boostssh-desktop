namespace BoostSSH;

/// <summary>Human-readable destinations for saved and running sessions. This is
/// display text only. Connections use the separate, original transport fields.</summary>
internal static class ConnectionAddress
{
    public static string Format(string protocol, string user, string host, int port)
    {
        string scheme = protocol.ToLowerInvariant();
        if (scheme == "local") return host;
        string login = string.IsNullOrEmpty(user) ? "" : Uri.EscapeDataString(user) + "@";
        string address = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        int standard = scheme == "telnet" ? 23 : 22;
        return $"{scheme}://{login}{address}" + (port == standard ? "" : $":{port}");
    }
}
