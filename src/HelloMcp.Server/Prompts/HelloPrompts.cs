using System.ComponentModel;
using ModelContextProtocol.Server;

namespace HelloMcp.Server.Prompts;

/// <summary>
/// Reusable prompt templates the server offers to clients.
/// </summary>
/// <remarks>
/// Prompts are a first-class MCP primitive: the server owns the wording, so it can be
/// improved without shipping a new client.
/// </remarks>
[McpServerPromptType]
public sealed class HelloPrompts
{
    [McpServerPrompt(Name = "friendly_greeting", Title = "Friendly greeting")]
    [Description("Asks the model to greet someone warmly using the server's greeting tool.")]
    public static string FriendlyGreeting(
        [Description("The name of the person to greet.")] string name,
        [Description("Optional ISO 639-1 language code, for example 'fr'.")] string? language = null)
    {
        var suffix = string.IsNullOrWhiteSpace(language)
            ? string.Empty
            : $" Greet them in the language with ISO 639-1 code '{language.Trim()}'.";

        return $"Use the say_hello tool to greet {name}, then add one short, warm sentence " +
               $"welcoming them to the Model Context Protocol.{suffix}";
    }

    [McpServerPrompt(Name = "summarize_capabilities", Title = "Summarize server capabilities")]
    [Description("Asks the model to explain, in plain language, what this MCP server can do.")]
    public static string SummarizeCapabilities() =>
        "List the tools you can call on the connected MCP server. For each one, give the name " +
        "and a single plain-language sentence describing when it should be used. Keep it brief.";
}
