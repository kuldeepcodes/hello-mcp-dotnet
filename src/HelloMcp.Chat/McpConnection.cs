using System.Reflection;
using ModelContextProtocol.Client;

namespace HelloMcp.Chat;

/// <summary>
/// Builds the MCP client transport described by <see cref="ChatSettings"/>.
/// </summary>
public static class McpConnection
{
    /// <summary>
    /// Creates a transport, launching the server as a child process in stdio mode.
    /// </summary>
    public static IClientTransport Create(ChatSettings settings, Action<string>? serverDiagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Connection == McpConnectionKind.Http)
        {
            return new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(settings.ServerHttpEndpoint),
                Name = "hello-mcp-server",
            });
        }

        var (command, arguments) = ResolveServerCommand(settings);

        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = command,
            Arguments = arguments,
            Name = "hello-mcp-server",
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            // The server logs to stderr; surface it so failures are diagnosable
            // instead of appearing as a silent hang.
            StandardErrorLines = serverDiagnostics,
        });
    }

    /// <summary>
    /// Works out how to launch the server: explicit configuration wins, otherwise
    /// prefer a published executable sitting next to this app, and fall back to
    /// <c>dotnet run</c> against the source tree during development.
    /// </summary>
    internal static (string Command, List<string> Arguments) ResolveServerCommand(ChatSettings settings)
    {
        if (settings.ServerArguments.Count > 0)
        {
            return (settings.ServerCommand, [.. settings.ServerArguments]);
        }

        var baseDir = AppContext.BaseDirectory;
        var exeName = OperatingSystem.IsWindows() ? "hello-mcp-server.exe" : "hello-mcp-server";

        var sideBySide = Path.Combine(baseDir, exeName);
        if (File.Exists(sideBySide))
        {
            return (sideBySide, []);
        }

        var serverProject = FindServerProject(baseDir);
        return serverProject is not null
            ? ("dotnet", ["run", "--no-build", "--project", serverProject])
            : (settings.ServerCommand, []);
    }

    /// <summary>
    /// Walks up from the current assembly looking for the server project, so the chat app
    /// works from a normal <c>dotnet run</c> without any configuration.
    /// </summary>
    private static string? FindServerProject(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);

        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(
                dir.FullName, "src", "HelloMcp.Server", "HelloMcp.Server.csproj");

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Version string for the banner.</summary>
    public static string AppVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
}
