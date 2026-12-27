using System.Diagnostics;
using System.Text.Json;

// Run only via --codex with a disposable CODEX_HOME. Exercise Codex's MCP
// client directly: no model invocation, account, network host or API key.
internal static class CodexSmoke
{
    internal static void Run(string cli, string home, Action allow, Action decline, Action preview, Action draft)
    {
        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = home, CreateNoWindow = true, ArgumentList = { "app-server" }
        };
        start.Environment["CODEX_HOME"] = home;
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        int sequence = 0;
        JsonElement Request(string method, object parameters)
        {
            int id = ++sequence;
            child.StandardInput.WriteLine(JsonSerializer.Serialize(new { id, method, @params = parameters }));
            while (true)
            {
                var line = child.StandardOutput.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
                if (line == null) throw new IOException("Codex stopped before replying to " + method);
                var json = JsonSerializer.Deserialize<JsonElement>(line);
                if (!json.TryGetProperty("id", out var key) || key.GetInt32() != id) continue;
                if (json.TryGetProperty("result", out var result)) return result;
                throw new IOException("Codex failed on " + method);
            }
        }
        try
        {
            Request("initialize", new { clientInfo = new { name = "boostssh_test", version = "1" },
                capabilities = new { experimentalApi = true } });
            child.StandardInput.WriteLine("""{"method":"initialized"}""");
            var thread = Request("thread/start", new { cwd = home, ephemeral = true, sandbox = "read-only" })
                .GetProperty("thread").GetProperty("id");
            var listing = Request("mcpServerStatus/list", new { detail = "toolsAndAuthOnly" });
            var tools = listing.GetProperty("data").EnumerateArray().Single(x =>
                x.GetProperty("name").GetString() == "boostssh").GetProperty("tools");
            if (tools.EnumerateObject().Count() != 7) throw new InvalidDataException("Missing MCP tools.");

            JsonElement Call(string tool, object args, string expected, Action? review = null)
            {
                var result = Task.Run(() => Request("mcpServer/tool/call",
                    new { server = "boostssh", threadId = thread, tool, arguments = args }));
                review?.Invoke();
                var reply = result.GetAwaiter().GetResult().GetProperty("structuredContent");
                string? state = reply.GetProperty("state").GetString();
                if (state != expected) throw new InvalidDataException($"{tool} returned {state}, expected {expected}.");
                Console.WriteLine($"PASS Codex {tool} {state}");
                return reply;
            }
            Call("boostssh_status", new { }, "ready", allow);
            var entry = Call("boostssh_find", new { }, "ready").GetProperty("items").EnumerateArray().Single();
            if (entry.GetProperty("name").GetString() != "Example") throw new InvalidDataException("Wrong shared alias.");
            var id = entry.GetProperty("id").GetString();
            Call("boostssh_open", new { id }, "declined", decline);
            // A connection handle cannot be used to focus an unrelated session.
            Call("boostssh_focus", new { id }, "unavailable");
            Call("boostssh_read_share", new { }, "nothing_shared");
            Call("boostssh_suggest", new { text = "Example suggestion" }, "previewed", preview);
            Call("boostssh_propose", new { kind = "group", name = "Example group" }, "saved", draft);
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(5000)) child.Kill(true);
        }
    }
}
