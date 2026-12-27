using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace BoostSSH.Tests;

public sealed class McpStdioTests
{
    [Fact]
    public void ExtraMcpArgumentsNeverStartTheDesktop() =>
        Assert.Equal(2, Program.Main(["--mcp", "--viewer"]));

    [Fact]
    public async Task StandardStreamsDiscoverAndInvokeExactlySevenToolsWithoutApprovalAtDiscovery()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        Pipe input = new(), output = new();
        var requests = new List<McpRequest>();
        Task<McpReply> Send(McpRequest request, CancellationToken cancellation)
        {
            requests.Add(request);
            return Task.FromResult(new McpReply("ok", [new("s", "Staging", "session", "ready")], "Résumé\n👋"));
        }

        await using var stdin = input.Reader.AsStream();
        await using var stdout = output.Writer.AsStream();
        var server = McpStdio.Serve(stdin, stdout, Send, ct);
        await using var client = new StreamWriter(input.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true };
        using var reader = new StreamReader(output.Reader.AsStream());
        int id = 0;
        async Task<JsonElement> RoundTrip(string method, object parameters)
        {
            await client.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++id, method, @params = parameters }));
            string? line = await reader.ReadLineAsync(ct);
            var response = JsonSerializer.Deserialize<JsonElement>(line!);
            Assert.Equal(id, response.GetProperty("id").GetInt32());
            return response.GetProperty("result");
        }

        var init = await RoundTrip("initialize", new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "test", version = "1.0" }
        });
        Assert.Equal("boostssh", init.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.True(init.GetProperty("capabilities").TryGetProperty("tools", out _));
        await client.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        var tools = (await RoundTrip("tools/list", new { })).GetProperty("tools").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!);
        Assert.Equal(7, tools.Count);
        Assert.Empty(requests);
        foreach (var (name, tool) in tools)
        {
            Assert.False(tool.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean());
            Assert.Equal(name is "boostssh_status" or "boostssh_find",
                tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        }
        var schema = tools["boostssh_propose"].GetProperty("inputSchema");
        Assert.Equal(3, schema.GetProperty("properties").GetProperty("kind").GetProperty("enum").GetArrayLength());
        Assert.Equal(new[] { "kind", "name" }, schema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));

        async Task Invoke(object arguments, McpRequest expected)
        {
            Assert.Contains(expected.Tool, tools.Keys);
            var result = await RoundTrip("tools/call", new { name = expected.Tool, arguments });
            Assert.False(result.GetProperty("isError").GetBoolean());
            var structured = result.GetProperty("structuredContent");
            Assert.Equal("Résumé\n👋", structured.GetProperty("text").GetString());
            Assert.Equal("Staging", structured.GetProperty("items")[0].GetProperty("name").GetString());
            Assert.Equal(structured.GetRawText(), result.GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal(expected, requests[^1]);
        }
        await Invoke(new { }, new("boostssh_status"));
        await Invoke(new { query = "Stage" }, new("boostssh_find", Query: "Stage"));
        await Invoke(new { id = "target" }, new("boostssh_open", Id: "target"));
        await Invoke(new { id = "s" }, new("boostssh_focus", Id: "s"));
        await Invoke(new { }, new("boostssh_read_share"));
        await Invoke(new { id = "s", text = "Review" }, new("boostssh_suggest", Id: "s", Text: "Review"));
        await Invoke(new { kind = "connection", id = "target", name = "App", group = "Development" },
            new("boostssh_propose", "target", Kind: "connection", Name: "App", Group: "Development"));
        await Invoke(new { kind = "group", name = "Logs" }, new("boostssh_propose", Kind: "group", Name: "Logs"));
        await Invoke(new { kind = "snippet", name = "Date", text = "date" },
            new("boostssh_propose", Text: "date", Kind: "snippet", Name: "Date"));
        Assert.Equal(9, requests.Count);
        await client.DisposeAsync();
        await server.WaitAsync(ct);
    }

    [Fact]
    public async Task ClosingStdinCancelsPendingToolCall()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var waiting = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pipe input = new();
        await using var stdin = input.Reader.AsStream();
        await using var writer = new StreamWriter(input.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true };
        async Task<McpReply> Send(McpRequest request, CancellationToken cancel)
        {
            waiting.SetResult(cancel);
            await Task.Delay(Timeout.Infinite, cancel);
            throw new InvalidOperationException();
        }

        var server = McpStdio.Serve(stdin, Stream.Null, Send, ct);
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","clientInfo":{"name":"app","version":"1"},"capabilities":{}}}""");
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"boostssh_status"}}""");
        var pending = await waiting.Task.WaitAsync(ct);
        Assert.False(pending.IsCancellationRequested);
        await writer.DisposeAsync();
        await server.WaitAsync(ct);
        Assert.True(pending.IsCancellationRequested);
    }

    [Fact]
    public void RejectsUnexpectedFieldsInvalidDraftShapesAndExcessiveDataAtBothBoundaries()
    {
        var group = new McpRequest("boostssh_propose", Kind: "group", Name: "Group");
        McpRequest[] invalid =
        [
            new("unknown"), new("boostssh_find", Query: new string('q', 129)),
            new("boostssh_find", Query: "a\nb"), new("boostssh_status", Id: "s"),
            new("boostssh_open"), new("boostssh_focus", Id: " "),
            new("boostssh_read_share", Text: "x"), new("boostssh_suggest"),
            new("boostssh_suggest", Text: new string('é', 4097)), new("boostssh_suggest", Text: "abc\0"),
            new("boostssh_propose"), group with { Name = null }, group with { Kind = "identity" },
            group with { Text = "x" }, group with { Group = "g" }, group with { Id = "t" },
            group with { Kind = "connection", Text = "x" }, group with { Kind = "snippet" },
            group with { Kind = "snippet", Id = "t", Text = "x" },
            group with { Kind = "snippet", Group = "g", Text = "x" }
        ];
        Assert.All(invalid, request => Assert.False(McpStdio.Valid(request)));
        Assert.False(McpStdio.ValidText(null));
        Assert.False(McpStdio.ValidText(" "));
        Assert.True(McpStdio.Valid(new("boostssh_find")));
        Assert.True(McpStdio.Valid(new("boostssh_find", Query: new string('q', 128))));
        Assert.True(McpStdio.Valid(new("boostssh_suggest", Text: new string('é', 4096))));
        Assert.True(McpStdio.Valid(new("boostssh_suggest", Text: "First\r\n\tSecond")));
    }

    [Theory]
    [InlineData("boostssh_status", "desktop_unavailable", false)]
    [InlineData("boostssh_find", "desktop_unavailable", true)]
    [InlineData("boostssh_find", "denied", true)]
    [InlineData("boostssh_find", "timed_out", true)]
    [InlineData("boostssh_find", "invalid_arguments", true)]
    [InlineData("boostssh_find", "busy", true)]
    [InlineData("boostssh_find", "unavailable", true)]
    [InlineData("boostssh_read_share", "nothing_shared", false)]
    public async Task ReportsDesktopStateToTheClient(string tool, string state, bool error)
    {
        var result = await McpStdio.Call(new() { Name = tool },
            (_, _) => Task.FromResult(new McpReply(state)), TestContext.Current.CancellationToken);
        Assert.Equal(error, result.IsError);
        Assert.Equal(state, result.StructuredContent!.Value.GetProperty("state").GetString());
    }

    [Fact]
    public async Task BadArgumentsDoNotReachTheDesktopAndErrorsNeverIncludePrivateValues()
    {
        int sent = 0;
        Task<McpReply> Throw(McpRequest request, CancellationToken ct)
        {
            sent++;
            ct.ThrowIfCancellationRequested();
            throw new IOException("private fixture data");
        }
        var ct = TestContext.Current.CancellationToken;
        var call = new CallToolRequestParams { Name = "boostssh_open" };
        foreach (string invalid in new[] { "{}", """{"id":4}""", """{"id":"s","extra":"ignored"}""", """{"id":null}""" })
        {
            call.Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(invalid);
            var result = await McpStdio.Call(call, Throw, ct);
            Assert.True(result.IsError);
            Assert.Equal("invalid_arguments", result.StructuredContent!.Value.GetProperty("state").GetString());
        }
        await Assert.ThrowsAsync<McpProtocolException>(() =>
            McpStdio.Call(new() { Name = "missing" }, Throw, ct).AsTask());
        Assert.Equal(0, sent);
        var error = await McpStdio.Call(new() { Name = "boostssh_status" }, Throw, ct);
        Assert.True(error.IsError);
        Assert.Equal("desktop_unavailable", error.StructuredContent!.Value.GetProperty("state").GetString());
        Assert.DoesNotContain("private", Assert.IsType<TextContentBlock>(Assert.Single(error.Content)).Text);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            McpStdio.Call(new() { Name = "boostssh_status" }, Throw, new CancellationToken(true)).AsTask());
    }
}
