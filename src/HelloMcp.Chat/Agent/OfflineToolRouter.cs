using System.Globalization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;

namespace HelloMcp.Chat.Agent;

/// <summary>
/// Deterministic tool routing used when no LLM is reachable.
/// </summary>
/// <remarks>
/// This is not an attempt at natural-language understanding. Its job is to keep the app
/// genuinely usable — and its MCP wiring genuinely testable — on a machine with no model
/// installed and no API key. Every rule here is intentionally boring and predictable.
/// </remarks>
public sealed partial class OfflineToolRouter
{
    private readonly IReadOnlyList<McpClientTool> _tools;

    public OfflineToolRouter(IReadOnlyList<McpClientTool> tools) =>
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));

    [GeneratedRegex(@"(-?\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex NumberRegex { get; }

    [GeneratedRegex(@"\b(?:hello|hi|hey|greet|greetings|welcome)\b(?:\s+(?:to|there))?\s+(?<name>[\p{L}][\p{L}'\-]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GreetRegex { get; }

    [GeneratedRegex(@"\becho\b\s*:?\s*(?<msg>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EchoRegex { get; }

    /// <summary>
    /// Maps a user message to a tool call, or <see langword="null"/> when nothing matches.
    /// </summary>
    public (McpClientTool Tool, Dictionary<string, object?> Arguments)? Route(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var text = message.Trim();

        if (EchoRegex.Match(text) is { Success: true } echo && Find("echo") is { } echoTool)
        {
            return (echoTool, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["message"] = echo.Groups["msg"].Value.Trim(),
            });
        }

        if (GreetRegex.Match(text) is { Success: true } greet && Find("say_hello") is { } helloTool)
        {
            var name = greet.Groups["name"].Value;

            // "hello there" / "hi again" are greetings at the app, not a person's name.
            if (!IsFiller(name))
            {
                return (helloTool, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = Capitalize(name),
                });
            }
        }

        if (ContainsAny(text, "time", "date", "clock", "today") && Find("get_server_time") is { } timeTool)
        {
            return (timeTool, new Dictionary<string, object?>(StringComparer.Ordinal));
        }

        if (ContainsAny(text, "add", "plus", "sum", "+") && Find("add") is { } addTool)
        {
            var numbers = NumberRegex.Matches(text)
                .Select(m => double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    ? d
                    : (double?)null)
                .Where(d => d.HasValue)
                .Select(d => d!.Value)
                .Take(2)
                .ToArray();

            if (numbers.Length == 2)
            {
                return (addTool, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["a"] = numbers[0],
                    ["b"] = numbers[1],
                });
            }
        }

        return null;
    }

    /// <summary>Help text shown when the router cannot map a message to a tool.</summary>
    public static string Suggestion() =>
        "No model is configured, so I can only route a few fixed phrasings. Try:\n"
        + "  hello Kuldeep\n"
        + "  what time is it\n"
        + "  add 2 and 3\n"
        + "  echo hello world\n"
        + "Type /tools to list everything the server exposes, or configure a model "
        + "(see the README) for real conversation.";

    private McpClientTool? Find(string name) =>
        _tools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static bool IsFiller(string word) =>
        word.Equals("there", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("again", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("everyone", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("all", StringComparison.OrdinalIgnoreCase);

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];
}
