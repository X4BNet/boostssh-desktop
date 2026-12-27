// A test-only protocol peer. No external network, shell, plugins or user profiles.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
if (!Directory.GetCurrentDirectory().Split(Path.DirectorySeparatorChar).Last().StartsWith("run-") ||
    !File.Exists("lease")) return 1;

// Invoked on the console code path as a temporary kubectl stand-in.
if (args.Length != 0)
{
    if (args is ["version", "--client", "--output=json"] && !File.Exists("config"))
    {
        Console.WriteLine("""{"clientVersion":{"gitVersion":"v1.37.4"}}""");
        return 0;
    }
    if (args is ["get", "pods", "-o", "wide", "--namespace", "dev", "--kubeconfig", var quickPath] &&
        quickPath == Path.GetFullPath("config")) return await RoutedPods.Run(quickPath);
    if (args is not ["get", var name, "--namespace", "atlas", "--request-timeout=30s", "--kubeconfig", var path] ||
        path != Path.GetFullPath("config")) return 1;
    if (name == "waiting")
    {
        File.WriteAllText("started", "");
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 1;
    }
    var config = JsonNode.Parse(File.ReadAllText("config"))!;
    var cluster = config["clusters"]![0]!["cluster"]!;
    if (cluster["server"]?.ToString() != "https://api.example.invalid:6443" ||
        config["contexts"]![0]!["context"]!["namespace"]?.ToString() != "atlas") return 1;
    var route = cluster["proxy-url"] == null ? "direct" : "routed";
    Console.WriteLine($"{route} synthetic-token CERT KEY");
    return 0;
}

static void Reply(object response) => Console.WriteLine(JsonSerializer.Serialize(response));
var cancelled = new HashSet<string>();
while (Console.ReadLine() is { } line)
{
    var message = JsonNode.Parse(line)!;
    var id = message["id"]!.ToString();
    var data = message["args"];
    switch (message["op"]!.ToString())
    {
        case "open":
            if (data?["server"]?.ToString() != "https://api.example.invalid:6443")
                Reply(new { id, error = "certificate rejected: synthetic-token" });
            else Reply(new { id, result = true });
            break;
        case "token":
            if (data?["token"]?.ToString().StartsWith("rejected.") == true) Reply(new { id, error = "expired" });
            else Reply(new { id, result = true });
            break;
        case "apply" or "edit":
            var preview = JsonNode.Parse("""
                [{"name":"demo","kind":"Deployment","target":"fixture",
                  "reference":{"namespace":"atlas","resource":"deployments","name":"demo","uid":"app-id","resourceVersion":"7"},
                  "before":{"metadata":{"uid":"app-id","resourceVersion":"7"},"spec":{"replicas":2}},
                  "object":{"metadata":{"uid":"app-id","resourceVersion":"7"},"spec":{"replicas":3}}}]
                """);
            Reply(new { id, result = preview });
            break;
        case "info":
            Reply(new { id = "not-an-id", result = "ignored" });
            Reply(new { id = Guid.NewGuid(), result = "ignored" });
            Reply(new { id, result = cancelled });
            break;
        case "forward":
            Reply(new { id, @event = "open", port = 4321 });
            break;
        case "watch" when (data?["resource"]?.ToString() == "pending"):
            break;
        case "watch" or "logs" or "exec" or "upload":
            Reply(new { id, @event = "open" });
            break;
        case "write":
            Reply(new { id, @event = "data", data = message["data"] });
            break;
        case "resize":
            var size = $"{message["columns"]}x{message["rows"]}";
            Reply(new { id, @event = "data", data = Encoding.UTF8.GetBytes(size) });
            break;
        case "eof":
            Reply(new { id, result = "finished" });
            break;
        case "cancel":
            cancelled.Add(id);
            break;
        case "format":
            switch (data?["text"]?.ToString())
            {
                case "oversized":
                    Reply(new { id, result = new string('x', 5 * 1024 * 1024) });
                    break;
                case "multibyte":
                    Console.WriteLine("{\"id\":\"" + id + "\",\"result\":\"" + new string('語', 1800000) + "\"}");
                    break;
                case "bad-chunk":
                    Reply(new { id, @event = "data", data = new byte[65537] });
                    break;
                case "malformed":
                    Console.WriteLine("not a response");
                    break;
                default:
                    Reply(new { id, result = data?["text"] });
                    break;
            }
            break;
        default:
            Reply(new { id, error = "Forbidden: synthetic-token" });
            break;
    }
}
return 0;
