using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace HelloMcp.Tests;

/// <summary>
/// Starts one server process for the whole test class and tears it down afterwards.
/// </summary>
/// <remarks>
/// Sharing a single session keeps the suite fast and, more usefully, means the tests
/// exercise a long-lived session rather than a fresh process per call — which is how a
/// real MCP client behaves.
/// </remarks>
public sealed class McpServerFixture : IAsyncLifetime
{
    private readonly List<string> _serverDiagnostics = [];
    private McpClient? _client;
    private IList<McpClientTool>? _tools;

    /// <summary>The connected client.</summary>
    public McpClient Client =>
        _client ?? throw new InvalidOperationException("The fixture has not been initialized.");

    /// <summary>Tools discovered during initialization.</summary>
    public IList<McpClientTool> Tools =>
        _tools ?? throw new InvalidOperationException("The fixture has not been initialized.");

    /// <summary>Everything the server wrote to stderr, for diagnosing failures.</summary>
    public IReadOnlyList<string> ServerDiagnostics => _serverDiagnostics;

    /// <summary>Finds a tool by name, failing loudly when it is missing.</summary>
    public McpClientTool Tool(string name) =>
        Tools.FirstOrDefault(t => t.Name == name)
        ?? throw new InvalidOperationException(
            $"Tool '{name}' was not advertised. Available: {string.Join(", ", Tools.Select(t => t.Name))}");

    /// <summary>Calls a tool with the supplied arguments.</summary>
    public async Task<CallToolResult> CallAsync(string name, Dictionary<string, object?> arguments) =>
        await Client.CallToolAsync(name, arguments, cancellationToken: TestContext.Current.CancellationToken);

    public async ValueTask InitializeAsync()
    {
        var (command, arguments) = ResolveServerLaunch();

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = command,
            Arguments = arguments,
            Name = "hello-mcp-server-under-test",
            ShutdownTimeout = TimeSpan.FromSeconds(10),
            StandardErrorLines = line =>
            {
                lock (_serverDiagnostics)
                {
                    _serverDiagnostics.Add(line);
                }
            },
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        try
        {
            _client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "HelloMcp.Tests", Version = "1.0.0" },
                },
                cancellationToken: timeout.Token);

            _tools = await _client.ListToolsAsync(cancellationToken: timeout.Token);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not start the MCP server using '{command} {string.Join(' ', arguments)}'. " +
                $"Server stderr:\n{string.Join('\n', _serverDiagnostics)}",
                ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }
    }

    /// <summary>
    /// Locates the server build output. A project reference copies it next to the test
    /// assembly, which is the normal case; the source-tree fallback keeps things working
    /// if that ever stops being true.
    /// </summary>
    private static (string Command, List<string> Arguments) ResolveServerLaunch()
    {
        var baseDir = AppContext.BaseDirectory;

        var sideBySideDll = Path.Combine(baseDir, "hello-mcp-server.dll");
        if (File.Exists(sideBySideDll))
        {
            return ("dotnet", ["exec", sideBySideDll]);
        }

        var exeName = OperatingSystem.IsWindows() ? "hello-mcp-server.exe" : "hello-mcp-server";
        var sideBySideExe = Path.Combine(baseDir, exeName);
        if (File.Exists(sideBySideExe))
        {
            return (sideBySideExe, []);
        }

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var project = Path.Combine(dir.FullName, "src", "HelloMcp.Server", "HelloMcp.Server.csproj");
            if (File.Exists(project))
            {
                return ("dotnet", ["run", "--no-build", "--project", project]);
            }
        }

        throw new InvalidOperationException(
            $"Could not locate the server build output starting from '{baseDir}'.");
    }
}

/// <summary>Serializes the integration tests so they share one server process.</summary>
[CollectionDefinition(nameof(McpServerFixture))]
public sealed class McpServerCollection : ICollectionFixture<McpServerFixture>;
