using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace BoostSSH.Kubernetes;

internal sealed partial record ClusterContext(string Name, string Namespace, string Server, string? Authority,
                                      string? Token, string? Certificate, string? Key)
{
    // UI controls may call ToString. Never include credential fields.
    public override string ToString() => Name;
    public string? TlsName { get; init; }
    public bool Insecure { get; init; }
    public ClusterOidc? Oidc { get; init; }
    public bool EncryptedKey { get; init; }
    public string? KeyPassphrase { get; init; }

    /// <summary>Construct a new, single-context config. Never pass imported YAML to a process.</summary>
    internal byte[] ForClient(string ns, string? brokerProxy = null)
    {
        var cluster = new JsonObject { ["server"] = Server };
        // Set exclusively by the broker while reusing an active SSH route.
        if (brokerProxy != null) cluster["proxy-url"] = brokerProxy;
        var user = new JsonObject();
        if (Authority != null) cluster["certificate-authority-data"] = Authority;
        if (TlsName != null) cluster["tls-server-name"] = TlsName;
        if (Insecure) cluster["insecure-skip-tls-verify"] = true;
        if (Token != null) user["token"] = Token;
        if (Certificate != null)
        {
            user["client-certificate-data"] = Certificate;
            user["client-key-data"] = Key;
        }
        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["apiVersion"] = "v1", ["kind"] = "Config", ["current-context"] = "selected",
            ["clusters"] = new[] { new { name = "selected", cluster } },
            ["users"] = new[] { new { name = "selected", user } },
            ["contexts"] = new[] { new { name = "selected", context = new { cluster = "selected", user = "selected", @namespace = ns } } }
        });
    }
}

internal sealed record KubeConfig(ClusterContext[] Contexts, string Current)
{
    internal const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>Only plain maps, arrays and scalar data are accepted. No object construction or alias expansion.</summary>
    internal static KubeConfig Parse(string yaml) => ParseCore(yaml, null);

    internal static KubeConfig Preview(string yaml, List<string> issues) => ParseCore(yaml, issues);

    private static KubeConfig ParseCore(string yaml, List<string>? issues)
    {
        if (yaml.Length > MaxBytes) throw new InvalidDataException("The kubeconfig is too large.");
        var parser = new Parser(new StringReader(yaml));
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        var root = Map(Read(parser, 0));
        parser.Consume<DocumentEnd>();
        parser.Consume<StreamEnd>();

        var clusters = Items(root, "clusters", "cluster");
        var users = Items(root, "users", "user");
        var contexts = Items(root, "contexts", "context");
        if (contexts.Count == 0) throw new InvalidDataException("No contexts in this kubeconfig.");

        var entries = new List<ClusterContext>();
        int remaining = MaxBytes * 8;
        foreach (var (name, context) in contexts)
        {
            ClusterContext entry;
            try { entry = ParseEntry(name, context); }
            catch (Exception ex) when (issues != null && ex is InvalidDataException or FormatException or InvalidOperationException)
            {
                issues.Add(name + " — " + (ex is InvalidDataException ? ex.Message : "Check the context and its embedded data."));
                continue;
            }
            entries.Add(entry);
            remaining -= JsonSerializer.SerializeToUtf8Bytes(entry).Length;
            if (remaining < 0) throw new InvalidDataException("Expanded contexts exceed the local profile size limit.");
        }
        string current = Value(root, "current-context");
        return new(entries.ToArray(), entries.Any(c => c.Name == current) ? current : entries.FirstOrDefault()?.Name ?? "");

        ClusterContext ParseEntry(string name, JsonObject context)
        {
            if (!clusters.TryGetValue(Value(context, "cluster"), out var cluster))
                throw new InvalidDataException("A context refers to an unknown cluster.");
            string userName = Value(context, "user");
            var user = userName.Length == 0 ? new JsonObject() : users.GetValueOrDefault(userName)
                ?? throw new InvalidDataException("A context refers to an unknown user.");

            if (user.Any(pair => pair.Key is not ("token" or "client-certificate-data" or "client-key-data" or "extensions")))
                throw new InvalidDataException("Use an embedded token or certificate. Credential plugins and file references are disabled.");
            if (cluster.Any(pair => pair.Key is not ("server" or "certificate-authority-data" or
                  "tls-server-name" or "insecure-skip-tls-verify" or "disable-compression" or "extensions")) ||
                !bool.TryParse(Value(cluster, "insecure-skip-tls-verify", "false"), out bool skipTls) || skipTls)
                throw new InvalidDataException("Use a verified HTTPS server and an embedded CA, without proxies or local files.");

            string server = Value(cluster, "server");
            if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidDataException("A cluster has an invalid HTTPS server address.");
            string? certificate = Data(user, "client-certificate-data");
            string? key = Data(user, "client-key-data");
            if ((certificate == null) != (key == null))
                throw new InvalidDataException("Supply both client certificate and key.");
            string token = Value(user, "token");
            if (token.Any(char.IsWhiteSpace)) throw new InvalidDataException("The token contains whitespace.");
            var tls = Value(cluster, "tls-server-name");
            if (tls.Length > 253 || tls.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':')) ||
                tls.Length != 0 && Uri.CheckHostName(tls) == UriHostNameType.Unknown)
                throw new InvalidDataException("Enter a DNS name or IP address for the TLS server name.");
            return new ClusterContext(name, Value(context, "namespace", "default"), uri.AbsoluteUri.TrimEnd('/'),
                Data(cluster, "certificate-authority-data"), token == "" ? null : token, certificate, key)
                {
                    TlsName = tls == "" ? null : tls,
                    EncryptedKey = key != null && Convert.FromBase64String(key).AsSpan()
                        .IndexOf("-----BEGIN ENCRYPTED PRIVATE KEY-----"u8) >= 0
                };
        }
    }

    private static JsonNode? Read(IParser parser, int depth)
    {
        if (depth > 20 || parser.Current is not NodeEvent node || !node.Anchor.IsEmpty || !node.Tag.IsEmpty)
            throw new InvalidDataException("Unsupported YAML structure.");
        if (parser.TryConsume<Scalar>(out var scalar))
        {
            // A quoted "null" is a real name. An unquoted YAML null means absent.
            if (scalar.Style == ScalarStyle.Plain && scalar.Value is "" or "~" or "null" or "Null" or "NULL")
                return null;
            return JsonValue.Create(scalar.Value);
        }
        if (parser.TryConsume<SequenceStart>(out _))
        {
            var list = new JsonArray();
            while (!parser.TryConsume<SequenceEnd>(out _)) list.Add(Read(parser, depth + 1));
            return list;
        }
        parser.Consume<MappingStart>();
        var map = new JsonObject();
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var key = parser.Consume<Scalar>();
            if (!map.TryAdd(key.Value, Read(parser, depth + 1)))
                throw new InvalidDataException("Duplicate kubeconfig key.");
        }
        return map;
    }

    private static Dictionary<string, JsonObject> Items(JsonObject root, string section, string field)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in root[section]?.AsArray() ?? [])
        {
            var item = Map(node);
            string name = Value(item, "name");
            if (name.Length == 0 || !result.TryAdd(name, Map(item[field])))
                throw new InvalidDataException("A cluster, user or context has a missing or duplicate name.");
        }
        return result;
    }

    private static JsonObject Map(JsonNode? node) =>
        node as JsonObject ?? throw new InvalidDataException("Expected a kubeconfig mapping.");

    private static string Value(JsonObject map, string key, string fallback = "")
    {
        string text = map[key]?.GetValue<string>() ?? "";
        if (text.Any(char.IsControl)) throw new InvalidDataException("A kubeconfig field contains control characters.");
        return text == "" ? fallback : text;
    }

    private static string? Data(JsonObject map, string key)
    {
        var encoded = map[key]?.GetValue<string>();
        if (string.IsNullOrEmpty(encoded)) return null;
        return Convert.ToBase64String(Convert.FromBase64String(encoded));
    }
}
