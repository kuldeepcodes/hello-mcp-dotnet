using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using HelloMcp.Server.Tools;
using ModelContextProtocol.Server;

namespace HelloMcp.Server.Resources;

/// <summary>
/// Read-only resources the server exposes. Resources are for context a client may want
/// to read directly, as opposed to actions it wants to invoke.
/// </summary>
[McpServerResourceType]
public sealed class ServerResources
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Tool names advertised in the info resource. Static to satisfy CA1861.</summary>
    private static readonly string[] ToolNames = ["say_hello", "echo", "get_server_time", "add"];

    [McpServerResource(
        UriTemplate = "hello://server/info",
        Name = "server_info",
        Title = "Server information",
        MimeType = "application/json")]
    [Description("Version, runtime and capability information about this MCP server.")]
    public static string ServerInfo()
    {
        var asm = Assembly.GetExecutingAssembly().GetName();

        return JsonSerializer.Serialize(
            new
            {
                name = asm.Name,
                version = asm.Version?.ToString() ?? "unknown",
                runtime = Environment.Version.ToString(),
                os = Environment.OSVersion.ToString(),
                supportedLanguages = GreetingTools.SupportedLanguages.Order(),
                tools = ToolNames,
            },
            Indented);
    }

    [McpServerResource(
        UriTemplate = "hello://greetings/{language}",
        Name = "greeting_template",
        Title = "Greeting for a language",
        MimeType = "text/plain")]
    [Description("The raw greeting word for a given ISO 639-1 language code, for example 'fr'.")]
    public static string GreetingTemplate(string language)
    {
        try
        {
            return GreetingTools.GreetingFor(language);
        }
        catch (KeyNotFoundException)
        {
            return $"No greeting is configured for '{language}'. " +
                   $"Supported codes: {string.Join(", ", GreetingTools.SupportedLanguages.Order())}.";
        }
    }
}
