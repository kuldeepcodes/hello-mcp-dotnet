using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace HelloMcp.Chat.Agent;

/// <summary>
/// A single tool invocation performed during a turn, recorded so the UI can show its work.
/// </summary>
public sealed record ToolInvocation(string Tool, string Arguments, string Result, bool IsError);

/// <summary>
/// Chooses and invokes MCP tools using a model that has no native tool-calling support.
/// </summary>
/// <remarks>
/// <para>
/// Most small local models — phi3, many 1–3B builds — ship without a tool template, so
/// Ollama rejects requests carrying a <c>tools</c> array outright. Rather than refuse to
/// run on the hardware people actually have, this planner does tool selection in the prompt:
/// it shows the model the tool catalogue and asks for a small JSON decision object.
/// </para>
/// <para>
/// It is less reliable than native tool calling and deliberately conservative: anything it
/// cannot parse becomes "no tool", and the model simply answers in prose.
/// </para>
/// </remarks>
public sealed class PromptToolPlanner
{
    private readonly IChatClient _chat;
    private readonly IReadOnlyList<McpClientTool> _tools;
    private readonly float _temperature;
    private readonly int _maxOutputTokens;

    public PromptToolPlanner(
        IChatClient chat, IReadOnlyList<McpClientTool> tools, float temperature, int maxOutputTokens)
    {
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _temperature = temperature;
        _maxOutputTokens = maxOutputTokens;
    }

    /// <summary>
    /// Asks the model which tool to call, if any.
    /// </summary>
    /// <returns>
    /// The chosen tool and its arguments, or <see langword="null"/> when the model
    /// declined, named an unknown tool, or produced something unparseable.
    /// </returns>
    public async Task<(McpClientTool Tool, Dictionary<string, object?> Arguments)?> PlanAsync(
        string userMessage, CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, BuildCatalogPrompt()),
            new(ChatRole.User, userMessage),
        };

        var options = new ChatOptions
        {
            Temperature = _temperature,
            MaxOutputTokens = _maxOutputTokens,
            // Ask for JSON mode where the backend supports it; harmless where it does not.
            ResponseFormat = ChatResponseFormat.Json,
        };

        var response = await _chat.GetResponseAsync(messages, options, cancellationToken)
            .ConfigureAwait(false);

        if (!JsonExtractor.TryExtractObject(response.Text, out var plan) || plan is null)
        {
            return null;
        }

        var toolName = plan["tool"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(toolName) ||
            string.Equals(toolName, "none", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toolName, "null", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var tool = _tools.FirstOrDefault(
            t => string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase));

        if (tool is null)
        {
            return null;
        }

        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (plan["arguments"] is JsonObject argObject)
        {
            foreach (var (key, value) in argObject)
            {
                if (value is null)
                {
                    continue;
                }

                arguments[key] = value is JsonValue v && v.TryGetValue<string>(out var s)
                    ? s
                    : value.ToJsonString().Trim('"');
            }
        }

        return (tool, arguments);
    }

    /// <summary>
    /// Turns a raw tool result into a natural-language reply.
    /// </summary>
    public async Task<string> SummarizeAsync(
        string userMessage, ToolInvocation invocation, CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System,
                "You are a concise assistant. A tool has already run and returned the result "
                + "below. Answer the user's question using only that result.\n"
                + "Rules:\n"
                + "- If the result has a 'human' field, use that text as your answer, word "
                + "for word.\n"
                + "- Otherwise copy values exactly as given; never recompute, convert or "
                + "reformat them.\n"
                + "- Respect what each field name means. A 'utc' field is UTC and a 'local' "
                + "field is local time in the given 'timeZone'; do not present one as the "
                + "other.\n"
                + "- Do not invent detail that is not in the result.\n"
                + "- Do not mention JSON, tools, or that a tool was called.\n"
                + "- Answer in one or two short sentences."),
            new(ChatRole.User,
                $"Question: {userMessage}\n\nTool `{invocation.Tool}` returned:\n{invocation.Result}"),
        };

        var options = new ChatOptions
        {
            Temperature = _temperature,
            MaxOutputTokens = _maxOutputTokens,
        };

        var response = await _chat.GetResponseAsync(messages, options, cancellationToken)
            .ConfigureAwait(false);

        var text = response.Text?.Trim();

        // If the model returns nothing useful, the raw tool result is a better answer than silence.
        return string.IsNullOrWhiteSpace(text) ? invocation.Result : text;
    }

    /// <summary>Answers without any tool, for ordinary conversation.</summary>
    public async Task<string> ChatAsync(
        IEnumerable<ChatMessage> history, CancellationToken cancellationToken)
    {
        var options = new ChatOptions
        {
            Temperature = _temperature,
            MaxOutputTokens = _maxOutputTokens,
        };

        var response = await _chat.GetResponseAsync(history, options, cancellationToken)
            .ConfigureAwait(false);

        return response.Text?.Trim() is { Length: > 0 } text
            ? text
            : "(the model returned an empty response)";
    }

    /// <summary>
    /// Builds the tool catalogue prompt, including each tool's real JSON schema so the
    /// model uses the correct argument names.
    /// </summary>
    public string BuildCatalogPrompt()
    {
        var sb = new StringBuilder();
        sb.AppendLine("You route user requests to tools. Reply with a single JSON object and nothing else.");
        sb.AppendLine();
        sb.AppendLine("Schema:");
        sb.AppendLine("""{"tool": "<tool name or null>", "arguments": {<arguments>}}""");
        sb.AppendLine();
        sb.AppendLine("Available tools:");

        foreach (var tool in _tools)
        {
            sb.Append(CultureInfo.InvariantCulture, $"- {tool.Name}: {tool.Description}");
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"  arguments schema: {Compact(tool.JsonSchema)}");
            sb.AppendLine();
        }

        sb.AppendLine();
        sb.AppendLine("Rules:");
        sb.AppendLine("- If a tool can answer the request, name it and supply its arguments.");
        sb.AppendLine("- If no tool fits, reply exactly {\"tool\": null}.");
        sb.AppendLine("- Never invent tool names or argument names.");
        sb.AppendLine("- Output JSON only. No prose, no markdown fences.");
        sb.AppendLine();
        sb.AppendLine("Examples:");
        sb.AppendLine("""User: say hi to Ada   ->   {"tool": "say_hello", "arguments": {"name": "Ada"}}""");
        sb.AppendLine("""User: what time is it -> {"tool": "get_server_time", "arguments": {}}""");
        sb.AppendLine("""User: what is 2 plus 3 -> {"tool": "add", "arguments": {"a": 2, "b": 3}}""");
        sb.AppendLine("""User: who wrote Hamlet -> {"tool": null}""");

        return sb.ToString();
    }

    private static string Compact(JsonElement schema)
    {
        try
        {
            return JsonSerializer.Serialize(schema);
        }
        catch (NotSupportedException)
        {
            return "{}";
        }
    }
}
