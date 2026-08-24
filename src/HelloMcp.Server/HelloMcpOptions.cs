namespace HelloMcp.Server;

/// <summary>
/// Which MCP transport the server should listen on.
/// </summary>
public enum McpTransport
{
    /// <summary>Newline-delimited JSON-RPC over stdin/stdout. The default for local MCP clients.</summary>
    Stdio,

    /// <summary>Streamable HTTP, for remote or multi-client hosting.</summary>
    Http,
}

/// <summary>
/// Strongly typed server configuration, bound from appsettings, environment
/// variables (<c>HELLOMCP_*</c>) and command line arguments.
/// </summary>
public sealed class HelloMcpOptions
{
    public const string SectionName = "HelloMcp";

    /// <summary>Transport to serve on.</summary>
    public McpTransport Transport { get; set; } = McpTransport.Stdio;

    /// <summary>Port used when <see cref="Transport"/> is <see cref="McpTransport.Http"/>.</summary>
    public int HttpPort { get; set; } = 5099;

    /// <summary>Instructions advertised to clients during initialization.</summary>
    public string Instructions { get; set; } =
        "A hello-world MCP server. Call say_hello to greet someone, echo to test the connection, "
        + "get_server_time for the current date and time, and add to sum two numbers exactly.";

    /// <summary>
    /// Validates the bound configuration, returning an error message when invalid.
    /// </summary>
    public string? Validate()
    {
        if (Transport == McpTransport.Http && HttpPort is < 1 or > 65535)
        {
            return $"HttpPort must be between 1 and 65535 but was {HttpPort}.";
        }

        return string.IsNullOrWhiteSpace(Instructions)
            ? "Instructions must not be empty."
            : null;
    }
}
