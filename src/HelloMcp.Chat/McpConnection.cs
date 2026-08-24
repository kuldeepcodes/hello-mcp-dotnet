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
    /// Works out how to launch the server.
    /// </summary>
    /// <remarks>
    /// Order of preference: explicit configuration, then a published binary sitting next
    /// to this app, then the server's build output for the <em>same configuration this app
    /// was built in</em>, and only then <c>dotnet run</c>. That last detail matters: a bare
    /// <c>dotnet run</c> defaults to Debug, so a Release-only build — which is what CI and
    /// most deployments produce — would fail to find a server sitting right there.
    /// </remarks>
    internal static (string Command, List<string> Arguments) ResolveServerCommand(ChatSettings settings)
    {
        if (settings.ServerArguments.Count > 0)
        {
            return (settings.ServerCommand, [.. settings.ServerArguments]);
        }

        var baseDir = AppContext.BaseDirectory;
        var exeName = OperatingSystem.IsWindows() ? "hello-mcp-server.exe" : "hello-mcp-server";

        // 1. Published side by side.
        var sideBySide = Path.Combine(baseDir, exeName);
        if (File.Exists(sideBySide))
        {
            return (sideBySide, []);
        }

        var repoRoot = FindRepositoryRoot(baseDir);
        if (repoRoot is null)
        {
            return (settings.ServerCommand, []);
        }

        var serverProject = Path.Combine(repoRoot, "src", "HelloMcp.Server", "HelloMcp.Server.csproj");
        var serverBin = Path.Combine(repoRoot, "src", "HelloMcp.Server", "bin");
        var configuration = CurrentConfiguration();
        var framework = Path.GetFileName(baseDir.TrimEnd(Path.DirectorySeparatorChar));

        // 2. Same configuration as this app, then the other one.
        foreach (var candidateConfiguration in new[] { configuration, Other(configuration) })
        {
            var candidate = Path.Combine(serverBin, candidateConfiguration, framework, exeName);
            if (File.Exists(candidate))
            {
                return (candidate, []);
            }

            var dll = Path.ChangeExtension(candidate, ".dll");
            if (File.Exists(dll))
            {
                return ("dotnet", ["exec", dll]);
            }
        }

        // 3. Last resort: build and run, pinned to this app's configuration.
        return ("dotnet", ["run", "--project", serverProject, "-c", configuration]);
    }

    /// <summary>The build configuration this assembly was compiled in.</summary>
    private static string CurrentConfiguration() =>
        Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
            is { Length: > 0 } configuration
            ? configuration
            : "Debug";

    private static string Other(string configuration) =>
        configuration.Equals("Release", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";

    /// <summary>
    /// Walks up from the running assembly looking for the repository root, so the chat app
    /// works from a plain <c>dotnet run</c> with no configuration at all.
    /// </summary>
    private static string? FindRepositoryRoot(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);

        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "HelloMcp.Server", "HelloMcp.Server.csproj")))
            {
                return dir.FullName;
            }
        }

        return null;
    }

    /// <summary>Version string for the banner.</summary>
    public static string AppVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
}
