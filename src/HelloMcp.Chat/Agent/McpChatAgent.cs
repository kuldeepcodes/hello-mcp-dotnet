using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace HelloMcp.Chat.Agent;

/// <summary>How the agent decides which MCP tool to invoke.</summary>
public enum ToolStrategy
{
    /// <summary>The model emits real tool calls; the SDK runs the call loop.</summary>
    NativeToolCalling,

    /// <summary>The model picks a tool through a JSON prompt contract.</summary>
    PromptPlanner,

    /// <summary>No model; fixed keyword routing.</summary>
    Offline,
}

/// <summary>The outcome of one conversational turn.</summary>
public sealed record AgentTurn(string Reply, IReadOnlyList<ToolInvocation> ToolCalls);

/// <summary>
/// Bridges the console UI, the MCP server and whichever LLM is available.
/// </summary>
public sealed class McpChatAgent
{
    private const string SystemPrompt =
        "You are a helpful assistant connected to a Model Context Protocol server. "
        + "Prefer calling a tool over guessing: you cannot know the server's clock, and the "
        + "add tool is exact. Keep answers short and friendly.";

    private readonly McpClient _mcp;
    private readonly IReadOnlyList<McpClientTool> _tools;
    private readonly IChatClient? _chat;
    private readonly PromptToolPlanner? _planner;
    private readonly OfflineToolRouter _offline;
    private readonly List<ChatMessage> _history = [];
    private readonly float _temperature;
    private readonly int _maxOutputTokens;

    public McpChatAgent(
        McpClient mcp,
        IReadOnlyList<McpClientTool> tools,
        IChatClient? chat,
        ToolStrategy strategy,
        float temperature,
        int maxOutputTokens)
    {
        _mcp = mcp ?? throw new ArgumentNullException(nameof(mcp));
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _chat = chat;
        Strategy = strategy;
        _temperature = temperature;
        _maxOutputTokens = maxOutputTokens;
        _offline = new OfflineToolRouter(tools);

        if (strategy == ToolStrategy.PromptPlanner && chat is not null)
        {
            _planner = new PromptToolPlanner(chat, tools, temperature, maxOutputTokens);
        }

        _history.Add(new ChatMessage(ChatRole.System, SystemPrompt));
    }

    /// <summary>The strategy chosen for this session.</summary>
    public ToolStrategy Strategy { get; }

    /// <summary>Tools discovered on the connected server.</summary>
    public IReadOnlyList<McpClientTool> Tools => _tools;

    /// <summary>Clears conversational history, keeping the system prompt.</summary>
    public void Reset()
    {
        _history.RemoveRange(1, _history.Count - 1);
    }

    /// <summary>Runs one turn of the conversation.</summary>
    public async Task<AgentTurn> AskAsync(string userMessage, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);

        return Strategy switch
        {
            ToolStrategy.NativeToolCalling => await NativeAsync(userMessage, cancellationToken)
                .ConfigureAwait(false),
            ToolStrategy.PromptPlanner => await PlannerAsync(userMessage, cancellationToken)
                .ConfigureAwait(false),
            _ => await OfflineAsync(userMessage, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// Native path: hand the tools to the model and let
    /// <see cref="FunctionInvokingChatClient"/> drive the call loop.
    /// </summary>
    private async Task<AgentTurn> NativeAsync(string userMessage, CancellationToken cancellationToken)
    {
        var chat = _chat ?? throw new InvalidOperationException("Native tool calling requires a chat client.");

        _history.Add(new ChatMessage(ChatRole.User, userMessage));

        var options = new ChatOptions
        {
            Temperature = _temperature,
            MaxOutputTokens = _maxOutputTokens,
            Tools = [.. _tools],
        };

        var response = await chat.GetResponseAsync(_history, options, cancellationToken)
            .ConfigureAwait(false);

        var invocations = new List<ToolInvocation>();
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var message in response.Messages)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent call:
                        callNames[call.CallId] = call.Name;
                        break;

                    case FunctionResultContent result:
                        invocations.Add(new ToolInvocation(
                            callNames.GetValueOrDefault(result.CallId, "(unknown)"),
                            Arguments: string.Empty,
                            Result: result.Result?.ToString() ?? string.Empty,
                            IsError: result.Exception is not null));
                        break;
                }
            }
        }

        _history.AddRange(response.Messages);

        var reply = response.Text?.Trim();
        return new AgentTurn(
            string.IsNullOrWhiteSpace(reply) ? "(the model returned an empty response)" : reply,
            invocations);
    }

    /// <summary>
    /// Planner path: one call to choose a tool, then one to phrase the answer.
    /// </summary>
    private async Task<AgentTurn> PlannerAsync(string userMessage, CancellationToken cancellationToken)
    {
        var planner = _planner ?? throw new InvalidOperationException("The planner strategy requires a chat client.");

        var plan = await planner.PlanAsync(userMessage, cancellationToken).ConfigureAwait(false);

        if (plan is null)
        {
            _history.Add(new ChatMessage(ChatRole.User, userMessage));
            var answer = await planner.ChatAsync(_history, cancellationToken).ConfigureAwait(false);
            _history.Add(new ChatMessage(ChatRole.Assistant, answer));
            return new AgentTurn(answer, []);
        }

        var invocation = await InvokeAsync(plan.Value.Tool, plan.Value.Arguments, cancellationToken)
            .ConfigureAwait(false);

        var reply = invocation.IsError
            ? $"The {invocation.Tool} tool reported a problem: {invocation.Result}"
            : await planner.SummarizeAsync(userMessage, invocation, cancellationToken).ConfigureAwait(false);

        _history.Add(new ChatMessage(ChatRole.User, userMessage));
        _history.Add(new ChatMessage(ChatRole.Assistant, reply));

        return new AgentTurn(reply, [invocation]);
    }

    /// <summary>Offline path: fixed routing, no model involved.</summary>
    private async Task<AgentTurn> OfflineAsync(string userMessage, CancellationToken cancellationToken)
    {
        var route = _offline.Route(userMessage);
        if (route is null)
        {
            return new AgentTurn(OfflineToolRouter.Suggestion(), []);
        }

        var invocation = await InvokeAsync(route.Value.Tool, route.Value.Arguments, cancellationToken)
            .ConfigureAwait(false);

        return new AgentTurn(invocation.Result, [invocation]);
    }

    /// <summary>
    /// Calls a tool on the MCP server and flattens the result into display text.
    /// </summary>
    internal static async Task<ToolInvocation> InvokeAsync(
        McpClientTool tool,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        var rendered = arguments.Count == 0
            ? "{}"
            : JsonSerializer.Serialize(arguments);

        try
        {
            var result = await tool.CallAsync(arguments, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return new ToolInvocation(tool.Name, rendered, Flatten(result), result.IsError == true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ToolInvocation(tool.Name, rendered, ex.Message, IsError: true);
        }
    }

    /// <summary>Turns a tool result into a single readable string.</summary>
    private static string Flatten(CallToolResult result)
    {
        var sb = new StringBuilder();

        foreach (var block in result.Content)
        {
            if (block is TextContentBlock text)
            {
                sb.AppendLine(text.Text);
            }
        }

        if (sb.Length == 0 && result.StructuredContent is { } structured)
        {
            sb.Append(structured.GetRawText());
        }

        return sb.ToString().TrimEnd();
    }
}
