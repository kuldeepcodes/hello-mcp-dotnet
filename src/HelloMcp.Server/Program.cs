using HelloMcp.Server;
using HelloMcp.Server.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) ||
    args.Contains("-h", StringComparer.OrdinalIgnoreCase))
{
    // Usage text is the one thing that legitimately belongs on stdout, and only
    // because we exit immediately without ever starting a protocol session.
    Console.WriteLine(
        """
        hello-mcp-server - a hello-world Model Context Protocol server

        Usage:
          hello-mcp-server                  Serve over stdio (default; for local MCP clients)
          hello-mcp-server --http           Serve over streamable HTTP
          hello-mcp-server --http --port N  Serve over HTTP on port N (default 5099)

        Environment:
          HELLOMCP_HelloMcp__HttpPort=5099  Any option can be set with the HELLOMCP_ prefix
          Logging__LogLevel__Default=Debug  Standard .NET logging configuration

        In stdio mode all diagnostics go to stderr, because stdout carries the JSON-RPC stream.
        """);
    return 0;
}

var useHttp = args.Contains("--http", StringComparer.OrdinalIgnoreCase);
var passthrough = args
    .Where(a => !string.Equals(a, "--http", StringComparison.OrdinalIgnoreCase))
    .ToArray();

// Bind configuration once, before choosing a host, because the transport decides
// which kind of host we are allowed to build.
var bootstrap = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables(prefix: "HELLOMCP_")
    .AddCommandLine(passthrough, ServerConfiguration.SwitchMappings)
    .Build();

var options = new HelloMcpOptions();
bootstrap.GetSection(HelloMcpOptions.SectionName).Bind(options);

if (useHttp)
{
    options.Transport = McpTransport.Http;
}

if (options.Validate() is { } validationError)
{
    await Console.Error.WriteLineAsync($"Configuration error: {validationError}").ConfigureAwait(false);
    return 1;
}

return options.Transport == McpTransport.Http
    ? await RunHttpAsync(passthrough, options).ConfigureAwait(false)
    : await RunStdioAsync(passthrough, options).ConfigureAwait(false);

// ---------------------------------------------------------------------------
// stdio: a plain generic host. Deliberately NOT a web host — an stdio server must
// never open a socket, and WebApplication would otherwise bind Kestrel's default
// port, which fails as soon as a second instance starts.
// ---------------------------------------------------------------------------
static async Task<int> RunStdioAsync(string[] args, HelloMcpOptions options)
{
    var builder = Host.CreateApplicationBuilder(args);

    ServerConfiguration.AddSources(builder.Configuration, args);
    ServerConfiguration.ConfigureLogging(builder.Logging, builder.Services);
    ServerConfiguration.AddMcp(builder.Services, options).WithStdioServerTransport();

    var host = builder.Build();
    var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HelloMcp.Server");
    Log.StdioStarting(logger);

    return await RunAsync(host, logger).ConfigureAwait(false);
}

// ---------------------------------------------------------------------------
// HTTP: a web host, which is exactly what streamable HTTP needs.
// ---------------------------------------------------------------------------
static async Task<int> RunHttpAsync(string[] args, HelloMcpOptions options)
{
    var builder = WebApplication.CreateBuilder(args);

    ServerConfiguration.AddSources(builder.Configuration, args);
    ServerConfiguration.ConfigureLogging(builder.Logging, builder.Services);
    ServerConfiguration.AddMcp(builder.Services, options).WithHttpTransport();

    builder.WebHost.UseUrls($"http://0.0.0.0:{options.HttpPort}");

    var app = builder.Build();
    app.MapMcp();

    // A liveness probe is the minimum a hosted service should expose.
    app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HelloMcp.Server");
    Log.HttpListening(logger, options.HttpPort);

    return await RunAsync(app, logger).ConfigureAwait(false);
}

static async Task<int> RunAsync(IHost host, ILogger logger)
{
    try
    {
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }
    catch (OperationCanceledException)
    {
        // Normal shutdown: the host cancels its lifetime token on SIGINT/SIGTERM.
        Log.Stopped(logger);
        return 0;
    }
    catch (Exception ex)
    {
        Log.Crashed(logger, ex);
        return 1;
    }
}

namespace HelloMcp.Server
{
    /// <summary>
    /// Shared wiring for both hosts, so stdio and HTTP cannot drift apart.
    /// </summary>
    internal static class ServerConfiguration
    {
        /// <summary>Command line aliases for configuration keys.</summary>
        public static Dictionary<string, string> SwitchMappings { get; } =
            new(StringComparer.Ordinal)
            {
                ["--port"] = $"{HelloMcpOptions.SectionName}:HttpPort",
            };

        public static void AddSources(IConfigurationBuilder configuration, string[] args) =>
            configuration
                .AddEnvironmentVariables(prefix: "HELLOMCP_")
                .AddCommandLine(args, SwitchMappings);

        /// <summary>
        /// Sends every log record to stderr.
        /// </summary>
        /// <remarks>
        /// In stdio mode stdout is the JSON-RPC channel: one stray log line there corrupts
        /// the stream and the client drops the connection. This is the single most important
        /// detail in an stdio MCP server, and it costs nothing to do the same over HTTP.
        /// </remarks>
        public static void ConfigureLogging(ILoggingBuilder logging, IServiceCollection services)
        {
            logging.ClearProviders();
            logging.AddSimpleConsole(o =>
            {
                o.SingleLine = true;
                o.TimestampFormat = "HH:mm:ss ";
                o.UseUtcTimestamp = true;
            });
            logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
            logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);

            services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
                o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        }

        public static IMcpServerBuilder AddMcp(IServiceCollection services, HelloMcpOptions options)
        {
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(options);

            return services
                .AddMcpServer(o =>
                {
                    o.ServerInfo = new Implementation
                    {
                        Name = "hello-mcp-server",
                        Version = typeof(GreetingTools).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
                    };
                    o.ServerInstructions = options.Instructions;
                })
                .WithTools<GreetingTools>()
                .WithTools<UtilityTools>()
                .WithPromptsFromAssembly()
                .WithResourcesFromAssembly();
        }
    }
}
