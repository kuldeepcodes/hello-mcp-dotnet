using Microsoft.Extensions.Logging;

namespace HelloMcp.Server;

/// <summary>
/// Source-generated log messages.
/// </summary>
/// <remarks>
/// <c>[LoggerMessage]</c> compiles each call into a strongly typed, allocation-free
/// delegate and skips argument evaluation entirely when the level is disabled. It is
/// what the CA1848 analyzer asks for, and on a hot tool-call path it matters.
/// </remarks>
internal static partial class Log
{
    [LoggerMessage(
        EventId = 1000,
        Level = LogLevel.Information,
        Message = "Tool {Tool} invoked (language={Language})")]
    public static partial void ToolInvokedWithLanguage(ILogger logger, string tool, string language);

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Information,
        Message = "Tool {Tool} invoked ({Length} characters)")]
    public static partial void ToolInvokedWithLength(ILogger logger, string tool, int length);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Information,
        Message = "Tool {Tool} invoked (timeZone={TimeZone})")]
    public static partial void ToolInvokedWithTimeZone(ILogger logger, string tool, string timeZone);

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Information,
        Message = "Tool {Tool} invoked")]
    public static partial void ToolInvoked(ILogger logger, string tool);

    [LoggerMessage(
        EventId = 2000,
        Level = LogLevel.Information,
        Message = "hello-mcp-server listening on http://0.0.0.0:{Port} (MCP endpoint /, health /healthz)")]
    public static partial void HttpListening(ILogger logger, int port);

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Information,
        Message = "hello-mcp-server starting on stdio; diagnostics go to stderr")]
    public static partial void StdioStarting(ILogger logger);

    [LoggerMessage(
        EventId = 2002,
        Level = LogLevel.Information,
        Message = "hello-mcp-server stopped")]
    public static partial void Stopped(ILogger logger);

    [LoggerMessage(
        EventId = 2003,
        Level = LogLevel.Critical,
        Message = "hello-mcp-server terminated unexpectedly")]
    public static partial void Crashed(ILogger logger, Exception exception);
}
