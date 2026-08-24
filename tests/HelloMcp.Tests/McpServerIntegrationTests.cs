using System.Text.Json;
using HelloMcp.Chat.Agent;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace HelloMcp.Tests;

/// <summary>
/// Starts the real server as a child process and drives it through the real MCP client
/// over stdio. These are the tests that would actually catch a broken contract: the tool
/// implementations are exercised through JSON-RPC, schema generation and all.
/// </summary>
[Collection(nameof(McpServerFixture))]
public sealed class McpServerIntegrationTests : IClassFixture<McpServerFixture>
{
    private readonly McpServerFixture _fixture;

    public McpServerIntegrationTests(McpServerFixture fixture) => _fixture = fixture;

    [Fact]
    public void Handshake_ReportsServerIdentity()
    {
        Assert.Equal("hello-mcp-server", _fixture.Client.ServerInfo.Name);
        Assert.False(string.IsNullOrWhiteSpace(_fixture.Client.ServerInfo.Version));
    }

    [Fact]
    public void Handshake_ProvidesInstructionsForTheModel() =>
        Assert.False(string.IsNullOrWhiteSpace(_fixture.Client.ServerInstructions));

    [Fact]
    public void ListTools_ExposesEveryTool()
    {
        var names = _fixture.Tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal);

        Assert.Equal(["add", "echo", "get_server_time", "say_hello"], names);
    }

    [Fact]
    public void ToolSchemas_DescribeTheirArguments()
    {
        var sayHello = _fixture.Tool("say_hello");
        var properties = sayHello.JsonSchema.GetProperty("properties");

        Assert.True(properties.TryGetProperty("name", out _));
        Assert.True(properties.TryGetProperty("language", out _));

        // Descriptions are what an LLM reads to choose a tool, so they must be present.
        Assert.False(string.IsNullOrWhiteSpace(sayHello.Description));
        Assert.True(sayHello.Description!.Length > 40);
    }

    [Fact]
    public async Task CallTool_SayHello_ReturnsGreeting()
    {
        var result = await _fixture.CallAsync("say_hello", new() { ["name"] = "Kuldeep" });

        Assert.NotEqual(true, result.IsError);
        Assert.StartsWith("Hello, Kuldeep!", Text(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallTool_SayHello_HonoursLanguage()
    {
        var result = await _fixture.CallAsync(
            "say_hello", new() { ["name"] = "Ada", ["language"] = "fr" });

        Assert.StartsWith("Bonjour, Ada!", Text(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallTool_InvalidLanguage_ReturnsProtocolErrorNotCrash()
    {
        var result = await _fixture.CallAsync(
            "say_hello", new() { ["name"] = "Ada", ["language"] = "zz" });

        Assert.True(result.IsError);
        Assert.Contains("Unsupported language", Text(result), StringComparison.Ordinal);

        // The session must survive a tool error.
        var after = await _fixture.CallAsync("echo", new() { ["message"] = "still alive" });
        Assert.Equal("still alive", Text(after));
    }

    [Fact]
    public async Task CallTool_MissingRequiredArgument_IsReportedAsError()
    {
        var result = await _fixture.CallAsync("say_hello", new() { ["name"] = "   " });

        Assert.True(result.IsError);
        Assert.Contains("required", Text(result), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CallTool_Add_IsExact()
    {
        var result = await _fixture.CallAsync("add", new() { ["a"] = 0.1, ["b"] = 0.2 });

        // Formatting is what stops 0.1 + 0.2 rendering as 0.30000000000000004.
        Assert.Equal("0.3", Text(result));
    }

    [Fact]
    public async Task CallTool_GetServerTime_ReturnsStructuredContent()
    {
        var result = await _fixture.CallAsync("get_server_time", new() { ["timeZone"] = "UTC" });

        Assert.NotNull(result.StructuredContent);

        var structured = result.StructuredContent!.Value;
        Assert.Equal("UTC", structured.GetProperty("timeZone").GetString());
        Assert.Equal("+00:00", structured.GetProperty("utcOffset").GetString());
        Assert.True(DateTimeOffset.TryParse(
            structured.GetProperty("utc").GetString(), out _));

        // The pre-rendered field the summariser is told to copy verbatim.
        Assert.False(string.IsNullOrWhiteSpace(structured.GetProperty("human").GetString()));
    }

    [Fact]
    public async Task CallTool_UnknownTool_Fails()
    {
        // Either a protocol error or an error result is acceptable; a hang or a crash is not.
        try
        {
            var result = await _fixture.CallAsync("no_such_tool", []);
            Assert.True(result.IsError);
        }
        catch (McpException)
        {
            // The server rejected the call outright, which is equally correct.
        }

        // Whatever happened, the session must still be usable.
        var after = await _fixture.CallAsync("echo", new() { ["message"] = "ok" });
        Assert.Equal("ok", Text(after));
    }

    [Fact]
    public async Task ListPrompts_ExposesTemplates()
    {
        var prompts = await _fixture.Client.ListPromptsAsync(
            cancellationToken: TestContext.Current.CancellationToken);

        var names = prompts.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal);
        Assert.Equal(["friendly_greeting", "summarize_capabilities"], names);
    }

    [Fact]
    public async Task GetPrompt_RendersArguments()
    {
        var prompt = await _fixture.Client.GetPromptAsync(
            "friendly_greeting",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = "Ada" },
            cancellationToken: TestContext.Current.CancellationToken);

        var rendered = string.Join(" ", prompt.Messages
            .SelectMany(m => new[] { m.Content })
            .OfType<TextContentBlock>()
            .Select(c => c.Text));

        Assert.Contains("Ada", rendered, StringComparison.Ordinal);
        Assert.Contains("say_hello", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadResource_ReturnsServerInfo()
    {
        var resource = await _fixture.Client.ReadResourceAsync(
            "hello://server/info", cancellationToken: TestContext.Current.CancellationToken);

        var text = resource.Contents.OfType<TextResourceContents>().First().Text;
        using var document = JsonDocument.Parse(text);

        Assert.Equal("hello-mcp-server", document.RootElement.GetProperty("name").GetString());
        Assert.True(document.RootElement.GetProperty("supportedLanguages").GetArrayLength() >= 5);
    }

    [Fact]
    public async Task ReadResource_TemplatedUri_Resolves()
    {
        var resource = await _fixture.Client.ReadResourceAsync(
            "hello://greetings/ja", cancellationToken: TestContext.Current.CancellationToken);

        var text = resource.Contents.OfType<TextResourceContents>().First().Text;
        Assert.Contains("Konnichiwa", text, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // The offline router is exercised against the real discovered tools, which
    // is the only way to know its tool names actually match the server's.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("hello Kuldeep", "say_hello")]
    [InlineData("greet Ada", "say_hello")]
    [InlineData("what time is it", "get_server_time")]
    [InlineData("what is today's date", "get_server_time")]
    [InlineData("add 2 and 3", "add")]
    [InlineData("echo hello world", "echo")]
    public void OfflineRouter_MapsPhrasesToRealTools(string message, string expectedTool)
    {
        var router = new OfflineToolRouter([.. _fixture.Tools]);

        var route = router.Route(message);

        Assert.NotNull(route);
        Assert.Equal(expectedTool, route!.Value.Tool.Name);
    }

    [Fact]
    public void OfflineRouter_ExtractsArguments()
    {
        var router = new OfflineToolRouter([.. _fixture.Tools]);

        var greet = router.Route("hello Kuldeep");
        Assert.Equal("Kuldeep", greet!.Value.Arguments["name"]);

        var sum = router.Route("add 17.5 and 24.25");
        Assert.Equal(17.5d, sum!.Value.Arguments["a"]);
        Assert.Equal(24.25d, sum.Value.Arguments["b"]);
    }

    [Theory]
    [InlineData("who wrote Hamlet")]
    [InlineData("explain quantum entanglement")]
    [InlineData("")]
    public void OfflineRouter_DeclinesWhenNothingMatches(string message) =>
        Assert.Null(new OfflineToolRouter([.. _fixture.Tools]).Route(message));

    [Fact]
    public void OfflineRouter_TreatsGreetingFillerAsNotAName()
    {
        // "hello there" is a greeting at the app, not a request to greet someone called There.
        var router = new OfflineToolRouter([.. _fixture.Tools]);

        Assert.Null(router.Route("hello there"));
    }

    [Fact]
    public async Task Agent_OfflineStrategy_CompletesATurnEndToEnd()
    {
        var agent = new McpChatAgent(
            _fixture.Client, [.. _fixture.Tools], chat: null, ToolStrategy.Offline,
            temperature: 0f, maxOutputTokens: 128);

        var turn = await agent.AskAsync("hello Kuldeep", TestContext.Current.CancellationToken);

        var call = Assert.Single(turn.ToolCalls);
        Assert.Equal("say_hello", call.Tool);
        Assert.False(call.IsError);
        Assert.StartsWith("Hello, Kuldeep!", turn.Reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_OfflineStrategy_ExplainsItselfWhenNothingMatches()
    {
        var agent = new McpChatAgent(
            _fixture.Client, [.. _fixture.Tools], chat: null, ToolStrategy.Offline,
            temperature: 0f, maxOutputTokens: 128);

        var turn = await agent.AskAsync("who wrote Hamlet", TestContext.Current.CancellationToken);

        Assert.Empty(turn.ToolCalls);
        Assert.Contains("/tools", turn.Reply, StringComparison.Ordinal);
    }

    private static string Text(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)).Trim();
}
