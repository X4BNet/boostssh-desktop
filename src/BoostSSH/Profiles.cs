using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BoostSSH;

internal sealed record Endpoint(string User, string Host, int Port)
{
    public static Endpoint Parse(string input, int defaultPort)
    {
        input = input.Trim();
        if (input.Length == 0 || input.Any(x => char.IsControl(x) || char.IsWhiteSpace(x)) ||
            input.IndexOfAny(['/', '\\', '#', '?']) >= 0) throw new FormatException("Enter a host or user@host.");
        var user = "";
        int at = input.IndexOf('@');
        if (at >= 0)
        {
            user = input[..at];
            input = input[(at + 1)..];
            if (user.Length == 0 || user.Contains(':') || input.Contains('@'))
                throw new FormatException("Enter only the username before @.");
        }
        string host = input;
        string? port = null;
        if (input.StartsWith('['))
        {
            int end = input.IndexOf(']');
            if (end <= 1 || !IsV6(input[1..end])) throw new FormatException("Invalid IPv6 address.");
            host = input[1..end];
            if (input.Length > end + 1)
            {
                if (input[end + 1] != ':') throw new FormatException("Expected a colon before the port.");
                port = input[(end + 2)..];
            }
        }
        else if (input.Contains(':'))
        {
            int i = input.IndexOf(':');
            if (i == input.LastIndexOf(':')) { host = input[..i]; port = input[(i + 1)..]; }
            else if (!IsV6(input)) throw new FormatException("Put brackets around IPv6 addresses with a port.");
        }
        if (host.Length == 0 || host.IndexOfAny(['[', ']']) >= 0)
            throw new FormatException("Enter a host.");
        if ((port != null && !int.TryParse(port, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out defaultPort)) || defaultPort is < 1 or > 65535)
            throw new FormatException("Port must be between 1 and 65535.");
        return new(user, host, defaultPort);
    }

    internal static Endpoint ParseForward(string input)
    {
        var endpoint = Parse(input, 0);
        if (endpoint.User.Length != 0) throw new FormatException("Enter only a host and port.");
        return endpoint;
    }

    private static bool IsV6(string host)
    {
        var address = host.AsSpan();
        int marker = address.IndexOf('%');
        if (marker >= 0)
        {
            // A zone may be a numeric interface index or a name. A port must
            // follow the closing bracket, never become part of the zone.
            var zone = address[(marker + 1)..];
            if (zone.IsEmpty || zone.IndexOfAny('%', ':') >= 0) return false;
            address = address[..marker];
        }
        return IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
    }

    public override string ToString() => (User.Length == 0 ? "" : User + "@")
        + (Host.Contains(':') ? $"[{Host}]" : Host) + ":" + Port;
}

internal sealed record Preferences(bool Tabs = false, bool Ask = true, bool PqOnly = false,
    double Font = 15, bool Dark = false, bool CompactTabs = false, bool SearchConnections = false);
internal sealed record SavedKey(string Algorithm, string Value);

internal sealed class Profiles : IDisposable
{
    private readonly LocalProfiles? local;
    internal BrokerChannel? Broker { get; }
    internal Profiles(BrokerChannel broker) => Broker = broker;
    internal string? Root { get; }
    public Profiles(string root) { Root = root; local = new(root); }

    public static string TrustKey(string host, int port) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{host.ToLowerInvariant()}:{port}")));

    public T? Get<T>(string key) where T : class
    {
        if (local != null) return local.Get<T>(key);
        var bytes = Broker!.Call<byte[]?>("setting.read", key);
        return bytes == null ? null : JsonSerializer.Deserialize<T>(bytes);
    }

    public void Set<T>(string key, T value) where T : class
    {
        if (local != null) local.Set(key, value);
        else Broker!.Call<bool>("setting.write", new ProfileSetting(key, JsonSerializer.SerializeToUtf8Bytes(value)));
    }

    public void Remove(string key)
    {
        if (local != null) local.Remove(key);
        else Broker!.Call<bool>("setting.write", new ProfileSetting(key));
    }

    public void Dispose() => local?.Dispose();
}
