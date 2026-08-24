using System.Globalization;
using HelloMcp.Chat;
using HelloMcp.Chat.Agent;
using HelloMcp.Chat.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

// ---------------------------------------------------------------------------
// Configuration: appsettings -> HELLOMCP_ environment variables -> command line.
// ---------------------------------------------------------------------------
if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) ||
    args.Contains("-h", StringComparer.OrdinalIgnoreCase))
{
    Console.WriteLine(
        """
        hello-mcp-chat - chat with an MCP server using a small local LLM

        Usage:
          hello-mcp-chat                       Launch the server over stdio and chat
          hello-mcp-chat --http                Connect to a server already running on HTTP
          hello-mcp-chat --provider ollama     Force a backend: ollama | openai | none
          hello-mcp-chat --model qwen2.5:1.5b  Override the Ollama model
          hello-mcp-chat --ask "hello Ada"     Run a single turn and exit (useful in CI)

        Environment:
          OPENAI_API_KEY                       Key for an OpenAI-compatible endpoint
          HELLOMCP_Chat__OllamaModel=phi3      Any setting can be set with the HELLOMCP_ prefix

        With no model available the app still runs, using deterministic keyword routing,
        so the MCP wiring can always be exercised.
        """);
    return 0;
}

var switchMappings = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["--provider"] = $"{ChatSettings.SectionName}:Provider",
    ["--model"] = $"{ChatSettings.SectionName}:OllamaModel",
    ["--endpoint"] = $"{ChatSettings.SectionName}:OllamaEndpoint",
    ["--server-endpoint"] = $"{ChatSettings.SectionName}:ServerHttpEndpoint",
};

var useHttp = args.Contains("--http", StringComparer.OrdinalIgnoreCase);

// --ask consumes the following token; strip both before binding configuration.
string? oneShot = null;
var configArgs = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (string.Equals(args[i], "--ask", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        oneShot = args[++i];
        continue;
    }

    if (string.Equals(args[i], "--http", StringComparison.OrdinalIgnoreCase))
    {
        continue;
    }

    configArgs.Add(args[i]);
}

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables(prefix: "HELLOMCP_")
    .AddCommandLine([.. configArgs], switchMappings)
    .Build();

var settings = new ChatSettings();
configuration.GetSection(ChatSettings.SectionName).Bind(settings);

if (useHttp)
{
    settings.Connection = McpConnectionKind.Http;
}

// Accept friendly aliases for --provider.
if (configuration[$"{ChatSettings.SectionName}:Provider"] is { Length: > 0 } rawProvider &&
    !Enum.TryParse(rawProvider, ignoreCase: true, out LlmProviderKind _))
{
    settings.Provider = rawProvider.ToUpperInvariant() switch
    {
        "OPENAI" or "OPENAI-COMPATIBLE" => LlmProviderKind.OpenAiCompatible,
        "OFF" or "NONE" or "OFFLINE" => LlmProviderKind.None,
        "OLLAMA" or "LOCAL" => LlmProviderKind.Ollama,
        _ => LlmProviderKind.Auto,
    };
}

if (settings.Validate() is { } configError)
{
    await Console.Error.WriteLineAsync($"Configuration error: {configError}").ConfigureAwait(false);
    return 1;
}

// Ctrl+C should end the session cleanly rather than kill the child server abruptly.
using var lifetime = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    lifetime.Cancel();
};

var services = new ServiceCollection();
services.AddHttpClient();
await using var provider = services.BuildServiceProvider();
var httpClientFactory = provider.GetRequiredService<IHttpClientFactory>();

Banner();

// ---------------------------------------------------------------------------
// Connect to the MCP server.
// ---------------------------------------------------------------------------
var serverErrors = new List<string>();
var transport = McpConnection.Create(settings, line =>
{
    if (!string.IsNullOrWhiteSpace(line))
    {
        serverErrors.Add(line);
    }
});

McpClient mcpClient;
IList<McpClientTool> tools;

try
{
    Write(ConsoleColor.DarkGray, settings.Connection == McpConnectionKind.Http
        ? $"Connecting to {settings.ServerHttpEndpoint} ...\n"
        : "Starting the MCP server ...\n");

    mcpClient = await McpClient.CreateAsync(
        transport,
        new McpClientOptions
        {
            ClientInfo = new ModelContextProtocol.Protocol.Implementation
            {
                Name = "hello-mcp-chat",
                Version = McpConnection.AppVersion,
            },
        },
        cancellationToken: lifetime.Token).ConfigureAwait(false);

    tools = await mcpClient.ListToolsAsync(cancellationToken: lifetime.Token).ConfigureAwait(false);
}
catch (OperationCanceledException)
{
    return 0;
}
catch (Exception ex)
{
    Write(ConsoleColor.Red, $"Could not connect to the MCP server: {ex.Message}\n");
    if (serverErrors.Count > 0)
    {
        Write(ConsoleColor.DarkGray, "Server output:\n  " + string.Join("\n  ", serverErrors.TakeLast(10)) + "\n");
    }

    return 1;
}

await using (mcpClient.ConfigureAwait(false))
{
    Write(ConsoleColor.Green, $"Connected to {mcpClient.ServerInfo.Name} v{mcpClient.ServerInfo.Version} ");
    Write(ConsoleColor.DarkGray, $"({tools.Count} tools)\n");

    // -----------------------------------------------------------------------
    // Pick an LLM backend.
    // -----------------------------------------------------------------------
    var selection = await LlmProviderFactory
        .CreateAsync(settings, httpClientFactory, lifetime.Token)
        .ConfigureAwait(false);

    Write(ConsoleColor.Green, "Model: ");
    Write(ConsoleColor.Gray, selection.Description + "\n");

    if (selection.Notice is { Length: > 0 } notice)
    {
        Write(ConsoleColor.Yellow, "Note:  " + notice + "\n");
    }

    var chatClient = selection.Client;

    // Only the native path benefits from the automatic tool-invocation loop.
    if (selection.Strategy == ToolStrategy.NativeToolCalling && chatClient is not null)
    {
        chatClient = new FunctionInvokingChatClient(chatClient)
        {
            MaximumIterationsPerRequest = 5,
            IncludeDetailedErrors = true,
        };
    }

    var agent = new McpChatAgent(
        mcpClient,
        [.. tools],
        chatClient,
        selection.Strategy,
        settings.Temperature,
        settings.MaxOutputTokens);

    Console.WriteLine();

    try
    {
        if (oneShot is not null)
        {
            return await RunTurnAsync(agent, oneShot, lifetime.Token).ConfigureAwait(false);
        }

        Write(ConsoleColor.DarkGray, "Type a message, or /help for commands.\n\n");
        return await RunInteractiveAsync(agent, tools, lifetime.Token).ConfigureAwait(false);
    }
    finally
    {
        (chatClient as IDisposable)?.Dispose();
    }
}

// ---------------------------------------------------------------------------
// Console loop
// ---------------------------------------------------------------------------
async Task<int> RunInteractiveAsync(
    McpChatAgent agent, IList<McpClientTool> discovered, CancellationToken token)
{
    while (!token.IsCancellationRequested)
    {
        Write(ConsoleColor.Cyan, "you> ");

        var line = await ReadLineAsync(token).ConfigureAwait(false);
        if (line is null)
        {
            break;
        }

        line = line.Trim();
        if (line.Length == 0)
        {
            continue;
        }

        if (line.StartsWith('/'))
        {
            if (HandleCommand(line, agent, discovered, out var exit))
            {
                if (exit)
                {
                    break;
                }

                continue;
            }
        }

        await RunTurnAsync(agent, line, token).ConfigureAwait(false);
    }

    Write(ConsoleColor.DarkGray, "\nBye.\n");
    return 0;
}

async Task<int> RunTurnAsync(McpChatAgent agent, string message, CancellationToken token)
{
    try
    {
        var turn = await agent.AskAsync(message, token).ConfigureAwait(false);

        foreach (var call in turn.ToolCalls)
        {
            Write(call.IsError ? ConsoleColor.Red : ConsoleColor.DarkYellow,
                $"  [tool] {call.Tool}{(call.Arguments is { Length: > 0 } and not "{}" ? " " + call.Arguments : "")}"
                + $" -> {Truncate(call.Result, 160)}\n");
        }

        Write(ConsoleColor.Green, "bot> ");
        Write(ConsoleColor.White, turn.Reply + "\n\n");
        return 0;
    }
    catch (OperationCanceledException)
    {
        return 0;
    }
    catch (Exception ex)
    {
        Write(ConsoleColor.Red, $"error: {ex.Message}\n\n");
        return 1;
    }
}

bool HandleCommand(
    string line, McpChatAgent agent, IList<McpClientTool> discovered, out bool exit)
{
    exit = false;
    var command = line.Split(' ', 2)[0].ToUpperInvariant();

    switch (command)
    {
        case "/EXIT":
        case "/QUIT":
            exit = true;
            return true;

        case "/HELP":
            Write(ConsoleColor.Gray,
                "  /tools    list the tools exposed by the server\n"
                + "  /prompts  list the server's prompt templates\n"
                + "  /reset    clear the conversation history\n"
                + "  /exit     quit\n\n");
            return true;

        case "/TOOLS":
            foreach (var tool in discovered)
            {
                Write(ConsoleColor.DarkYellow, $"  {tool.Name}");
                Write(ConsoleColor.Gray, $" - {Truncate(tool.Description ?? string.Empty, 100)}\n");
            }

            Console.WriteLine();
            return true;

        case "/PROMPTS":
            ListPromptsAsync().GetAwaiter().GetResult();
            return true;

        case "/RESET":
            agent.Reset();
            Write(ConsoleColor.DarkGray, "  history cleared\n\n");
            return true;

        default:
            Write(ConsoleColor.Red, $"  unknown command {command.ToLowerInvariant()}; try /help\n\n");
            return true;
    }

    async Task ListPromptsAsync()
    {
        try
        {
            var prompts = await mcpClient.ListPromptsAsync(cancellationToken: lifetime.Token)
                .ConfigureAwait(false);

            foreach (var prompt in prompts)
            {
                Write(ConsoleColor.DarkYellow, $"  {prompt.Name}");
                Write(ConsoleColor.Gray, $" - {Truncate(prompt.Description ?? string.Empty, 100)}\n");
            }

            Console.WriteLine();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write(ConsoleColor.Red, $"  could not list prompts: {ex.Message}\n\n");
        }
    }
}

static async Task<string?> ReadLineAsync(CancellationToken token)
{
    try
    {
        return await Task.Run(Console.ReadLine, token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        return null;
    }
}

static string Truncate(string value, int max)
{
    var single = value.ReplaceLineEndings(" ").Trim();
    return single.Length <= max ? single : single[..max] + "…";
}

static void Write(ConsoleColor color, string text)
{
    var previous = Console.ForegroundColor;
    Console.ForegroundColor = color;
    Console.Write(text);
    Console.ForegroundColor = previous;
}

static void Banner()
{
    Write(ConsoleColor.Magenta,
        string.Create(CultureInfo.InvariantCulture,
            $"\n  hello-mcp-chat v{McpConnection.AppVersion}\n"));
    Write(ConsoleColor.DarkGray, "  a Model Context Protocol client for .NET\n\n");
}
