using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace HelloMcp.Server.Tools;

/// <summary>
/// The "hello world" surface of the server: greeting and echo tools.
/// </summary>
/// <remarks>
/// Tools are discovered by reflection through <see cref="McpServerToolTypeAttribute"/>.
/// Each method's parameters become the tool's JSON input schema, and the
/// <see cref="DescriptionAttribute"/> text is what an LLM actually reads when deciding
/// whether to call the tool — so the wording is part of the public contract.
/// </remarks>
[McpServerToolType]
public sealed class GreetingTools
{
    private readonly ILogger<GreetingTools> _logger;

    /// <summary>
    /// Greetings for the languages we support, keyed by ISO 639-1 code.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Greetings =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = "Hello",
            ["es"] = "Hola",
            ["fr"] = "Bonjour",
            ["de"] = "Hallo",
            ["it"] = "Ciao",
            ["pt"] = "Olá",
            ["hi"] = "Namaste",
            ["ja"] = "Konnichiwa",
            ["zh"] = "Nǐ hǎo",
            ["ar"] = "Marhaba",
        };

    /// <summary>The language codes this server can greet in.</summary>
    public static IReadOnlyCollection<string> SupportedLanguages => (IReadOnlyCollection<string>)Greetings.Keys;

    public GreetingTools(ILogger<GreetingTools> logger) => _logger = logger;

    /// <summary>Maximum accepted length for free-text input, to bound memory and log size.</summary>
    internal const int MaxInputLength = 512;

    [McpServerTool(Name = "say_hello", Title = "Say hello", ReadOnly = true, OpenWorld = false)]
    [Description("Greets a person by name. Use this whenever the user asks to greet, welcome, "
               + "or say hello to someone. Supports several languages via an ISO 639-1 code.")]
    public string SayHello(
        [Description("The name of the person to greet, for example \"Kuldeep\".")]
        string name,
        [Description("Optional ISO 639-1 language code such as en, es, fr, de, hi or ja. Defaults to en.")]
        string? language = null)
    {
        var cleanName = Validate(name, nameof(name));
        var code = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim();

        if (!Greetings.TryGetValue(code, out var greeting))
        {
            // A tool error is part of the protocol, so make it actionable rather than a bare throw.
            throw new McpException(
                $"Unsupported language '{code}'. Supported codes: {string.Join(", ", Greetings.Keys.Order())}.");
        }

        Log.ToolInvokedWithLanguage(_logger, "say_hello", code);
        return $"{greeting}, {cleanName}! Welcome to the Model Context Protocol.";
    }

    [McpServerTool(Name = "echo", Title = "Echo a message", ReadOnly = true, OpenWorld = false)]
    [Description("Echoes a message back verbatim. Useful for verifying that the connection "
               + "between the client and this MCP server is healthy.")]
    public string Echo(
        [Description("The exact text to echo back.")] string message)
    {
        var clean = Validate(message, nameof(message));
        Log.ToolInvokedWithLength(_logger, "echo", clean.Length);
        return clean;
    }

    /// <summary>
    /// Rejects empty and oversized input before it reaches business logic.
    /// </summary>
    private static string Validate(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new McpException($"The '{parameterName}' argument is required and cannot be empty.");
        }

        var trimmed = value.Trim();
        return trimmed.Length > MaxInputLength
            ? throw new McpException(
                $"The '{parameterName}' argument is too long ({trimmed.Length} characters); " +
                $"the maximum is {MaxInputLength}.")
            : trimmed;
    }

    /// <summary>
    /// Exposed for tests so the greeting table has a single source of truth.
    /// </summary>
    internal static string GreetingFor(string languageCode) =>
        Greetings.TryGetValue(languageCode, out var g)
            ? g
            : throw new KeyNotFoundException(languageCode);

    /// <summary>
    /// Formats a number the same way regardless of the server's locale.
    /// </summary>
    internal static string Invariant(double value) =>
        value.ToString("0.############", CultureInfo.InvariantCulture);
}
