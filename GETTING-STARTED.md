# Getting started: build an MCP server in .NET from scratch

This guide builds the whole project in this repository from an empty directory. Every package is
explained, every file is shown, and every step ends with something you can actually run.

By the end you will have:

- an **MCP server** exposing four tools, two prompts and two resources
- a **console chat client** that drives those tools with a small local LLM
- **66 tests**, including real protocol round-trips over a real pipe
- a working `.vscode/mcp.json` so a real MCP client can use your server

**Time:** about an hour if you read as you go.

> Already have the code and just want to understand it? **[docs/how-it-works.md](docs/how-it-works.md)**
> explains the finished server in plain language. This guide is for building it yourself.

---

## Contents

1. [Before you start](#1-before-you-start)
2. [What you are actually building](#2-what-you-are-actually-building)
3. [Create the solution](#3-create-the-solution)
4. [Add the packages](#4-add-the-packages)
5. [The two settings that decide whether this works at all](#5-the-two-settings-that-decide-whether-this-works-at-all)
6. [Write your first tool](#6-write-your-first-tool)
7. [Run the server and talk to it by hand](#7-run-the-server-and-talk-to-it-by-hand)
8. [Add the remaining tools](#8-add-the-remaining-tools)
9. [Add prompts and resources](#9-add-prompts-and-resources)
10. [Serve over HTTP as well](#10-serve-over-http-as-well)
11. [Build the chat client](#11-build-the-chat-client)
12. [Handle models that cannot call tools](#12-handle-models-that-cannot-call-tools)
13. [Test it properly](#13-test-it-properly)
14. [Connect a real MCP client](#14-connect-a-real-mcp-client)
15. [Add CI](#15-add-ci)
16. [Troubleshooting](#16-troubleshooting)

---

## 1. Before you start

You need the **.NET 10 SDK**. Check:

```bash
dotnet --version
```

If you see `10.` or higher you are ready. Otherwise install it from
[dotnet.microsoft.com](https://dotnet.microsoft.com/download).

**Optional but recommended:** [Ollama](https://ollama.com) with a small model, so the chat client
has something to talk to.

```bash
ollama pull phi3
```

Everything here works without a model — the chat client falls back to keyword routing — but
conversation is more fun than keyword routing.

---

## 2. What you are actually building

An LLM can only produce text. The Model Context Protocol is how you let it *act*.

Three pieces:

| Piece | What it is |
| --- | --- |
| **Server** | Publishes **tools**: a name, a description, and a JSON schema for the arguments |
| **Client** | Connects to the server, gets the tool list, hands it to a model |
| **Transport** | How they talk. **stdio** (pipes to a child process) or **streamable HTTP** |

The messages are **JSON-RPC 2.0**. A `tools/list` request returns the catalogue; a `tools/call`
request runs one. That is genuinely the whole protocol, at the level you need to care about.

The key insight: **the model never calls your tool.** It emits a request to call it. The *client*
performs the call and feeds the result back. Your server just answers JSON-RPC.

---

## 3. Create the solution

```bash
mkdir hello-mcp-dotnet
cd hello-mcp-dotnet

dotnet new sln -n HelloMcp
dotnet new console -o src/HelloMcp.Server
dotnet new console -o src/HelloMcp.Chat
dotnet new xunit -o tests/HelloMcp.Tests

dotnet sln add src/HelloMcp.Server src/HelloMcp.Chat tests/HelloMcp.Tests
dotnet add tests/HelloMcp.Tests reference src/HelloMcp.Server src/HelloMcp.Chat
```

Add **`Directory.Build.props`** at the root, so every project shares the same settings:

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <LangVersion>latest</LangVersion>

    <!-- A warning you are allowed to ignore is a warning you will ignore. -->
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>
    <AnalysisLevel>latest-recommended</AnalysisLevel>
  </PropertyGroup>
</Project>
```

`TreatWarningsAsErrors` is worth turning on now rather than later. It is far easier to keep a
project clean than to clean one up.

---

## 4. Add the packages

Use **central package management** so versions live in one file. Create
**`Directory.Packages.props`**:

```xml
<Project>

  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
  </PropertyGroup>

  <ItemGroup>
    <!-- Official Model Context Protocol C# SDK -->
    <PackageVersion Include="ModelContextProtocol" Version="2.2.0" />
    <PackageVersion Include="ModelContextProtocol.AspNetCore" Version="2.2.0" />

    <!-- Hosting, configuration and AI abstractions -->
    <PackageVersion Include="Microsoft.Extensions.Hosting" Version="10.0.11" />
    <PackageVersion Include="Microsoft.Extensions.Http" Version="10.0.11" />
    <PackageVersion Include="Microsoft.Extensions.AI" Version="10.9.0" />

    <!-- xunit.v3 hosts its own Microsoft.Testing.Platform runner, so no VSTest
         adapter or Microsoft.NET.Test.Sdk reference is required. -->
    <PackageVersion Include="xunit.v3" Version="4.0.0" />
  </ItemGroup>

</Project>
```

Now reference them **without versions**:

```bash
dotnet add src/HelloMcp.Server package ModelContextProtocol
dotnet add src/HelloMcp.Server package ModelContextProtocol.AspNetCore
dotnet add src/HelloMcp.Chat package ModelContextProtocol
dotnet add src/HelloMcp.Chat package Microsoft.Extensions.AI
dotnet add src/HelloMcp.Chat package Microsoft.Extensions.Hosting
dotnet add src/HelloMcp.Chat package Microsoft.Extensions.Http
```

What each one buys you:

| Package | Why |
| --- | --- |
| `ModelContextProtocol` | The protocol, the `[McpServerTool]` attributes, and the stdio transport |
| `ModelContextProtocol.AspNetCore` | The streamable HTTP transport and `MapMcp()` |
| `Microsoft.Extensions.AI` | `IChatClient` — one interface over Ollama, OpenAI, Azure and the rest |
| `Microsoft.Extensions.Hosting` | Dependency injection, configuration and logging |
| `Microsoft.Extensions.Http` | `IHttpClientFactory`, so handlers are pooled correctly |

Finally, the server project needs the **Web SDK** for HTTP mode. Edit
`src/HelloMcp.Server/HelloMcp.Server.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>hello-mcp-server</AssemblyName>
    <RootNamespace>HelloMcp.Server</RootNamespace>
    <!-- Tool, prompt and resource attributes are discovered by reflection at startup. -->
    <IsTrimmable>false</IsTrimmable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="ModelContextProtocol" />
    <PackageReference Include="ModelContextProtocol.AspNetCore" />
  </ItemGroup>

</Project>
```

`IsTrimmable=false` is deliberate. The SDK finds your tools by scanning attributes; trimming can
remove types nothing appears to reference, and your tool list silently empties.

---

## 5. The two settings that decide whether this works at all

Do these now, before writing any tools. Both failures are silent and both waste an afternoon.

### 5a. Keep every log line off stdout

**In stdio mode, stdout is the JSON-RPC channel.** The client parses each line as a protocol
message. One `Console.WriteLine`, one INFO log — and the stream is corrupt. The client
disconnects, usually with no error you can act on.

.NET's console logger writes to stdout by default. One property changes that:

```csharp
logging.ClearProviders();
logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
    o.UseUtcTimestamp = true;
});

// Everything, at every level, goes to stderr.
services.Configure<ConsoleLoggerOptions>(
    o => o.LogToStandardErrorThreshold = LogLevel.Trace);
```

`LogToStandardErrorThreshold = LogLevel.Trace` is the load-bearing line. The default sends
anything below `Error` to stdout.

### 5b. Do not open a socket in stdio mode

This one is subtle. The natural way to write a modern .NET service is:

```csharp
var builder = WebApplication.CreateBuilder(args);
```

But `WebApplication` **binds Kestrel** — even if you never map an endpoint. Your stdio server now
holds port 5000. Launch a second copy, as an MCP client legitimately might, and it dies with
"address already in use".

Use a **generic host** for stdio and a **web host** only for HTTP:

```csharp
// stdio: no socket, ever.
var builder = Host.CreateApplicationBuilder(args);

// HTTP: a web host is exactly right here.
var builder = WebApplication.CreateBuilder(args);
```

Here is the entry point that does both. Replace **`src/HelloMcp.Server/Program.cs`**:

```csharp
using HelloMcp.Server;
using HelloMcp.Server.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

var useHttp = args.Contains("--http", StringComparer.OrdinalIgnoreCase);
var passthrough = args
    .Where(a => !string.Equals(a, "--http", StringComparison.OrdinalIgnoreCase))
    .ToArray();

return useHttp
    ? await RunHttpAsync(passthrough).ConfigureAwait(false)
    : await RunStdioAsync(passthrough).ConfigureAwait(false);

// stdio: a plain generic host. Deliberately NOT a web host - an stdio server must
// never open a socket.
static async Task<int> RunStdioAsync(string[] args)
{
    var builder = Host.CreateApplicationBuilder(args);

    ServerConfiguration.ConfigureLogging(builder.Logging, builder.Services);
    ServerConfiguration.AddMcp(builder.Services).WithStdioServerTransport();

    await builder.Build().RunAsync().ConfigureAwait(false);
    return 0;
}

// HTTP: a web host, which is exactly what streamable HTTP needs.
static async Task<int> RunHttpAsync(string[] args)
{
    var builder = WebApplication.CreateBuilder(args);

    ServerConfiguration.ConfigureLogging(builder.Logging, builder.Services);
    ServerConfiguration.AddMcp(builder.Services).WithHttpTransport();
    builder.WebHost.UseUrls("http://0.0.0.0:5099");

    var app = builder.Build();
    app.MapMcp();
    app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

    await app.RunAsync().ConfigureAwait(false);
    return 0;
}

namespace HelloMcp.Server
{
    /// <summary>Shared wiring, so stdio and HTTP cannot drift apart.</summary>
    internal static class ServerConfiguration
    {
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

            // THE most important line in an stdio MCP server.
            services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
                o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        }

        public static IMcpServerBuilder AddMcp(IServiceCollection services)
        {
            services.AddSingleton(TimeProvider.System);

            return services
                .AddMcpServer(o =>
                {
                    o.ServerInfo = new Implementation
                    {
                        Name = "hello-mcp-server",
                        Version = "1.0.0",
                    };
                    o.ServerInstructions =
                        "A hello-world MCP server. Call say_hello to greet someone, echo to "
                      + "test the connection, get_server_time for the current date and time, "
                      + "and add to sum two numbers exactly.";
                })
                .WithTools<GreetingTools>()
                .WithPromptsFromAssembly()
                .WithResourcesFromAssembly();
        }
    }
}
```

`ServerInstructions` is worth filling in properly. Clients show it to the model as a system-level
hint, and a good one measurably improves tool selection.

---

## 6. Write your first tool

A tool is a **method with an attribute**. The SDK reads the signature and generates the JSON
schema clients see.

Create **`src/HelloMcp.Server/Tools/GreetingTools.cs`**:

```csharp
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace HelloMcp.Server.Tools;

[McpServerToolType]
public sealed class GreetingTools
{
    internal const int MaxInputLength = 512;

    private static readonly IReadOnlyDictionary<string, string> Greetings =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = "Hello",
            ["es"] = "Hola",
            ["fr"] = "Bonjour",
            ["de"] = "Hallo",
            ["hi"] = "Namaste",
        };

    /// <summary>The language codes this server can greet in.</summary>
    public static IReadOnlyCollection<string> SupportedLanguages =>
        (IReadOnlyCollection<string>)Greetings.Keys;

    private readonly ILogger<GreetingTools> _logger;

    public GreetingTools(ILogger<GreetingTools> logger) => _logger = logger;

    [McpServerTool(Name = "say_hello", Title = "Say hello", ReadOnly = true, OpenWorld = false)]
    [Description("Greets a person by name. Use this whenever the user asks to greet, welcome, "
               + "or say hello to someone. Supports several languages via an ISO 639-1 code.")]
    public string SayHello(
        [Description("The name of the person to greet, for example \"Kuldeep\".")]
        string name,
        [Description("Optional ISO 639-1 language code such as en, es, fr, de or hi. "
                   + "Defaults to en.")]
        string? language = null)
    {
        var cleanName = Validate(name, nameof(name));
        var code = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim();

        if (!Greetings.TryGetValue(code, out var greeting))
        {
            // A tool error is part of the protocol, so make it actionable.
            throw new McpException(
                $"Unsupported language '{code}'. Supported codes: "
                + $"{string.Join(", ", Greetings.Keys.Order())}.");
        }

        Log.ToolInvokedWithLanguage(_logger, "say_hello", code);
        return $"{greeting}, {cleanName}! Welcome to the Model Context Protocol.";
    }

    [McpServerTool(Name = "echo", Title = "Echo a message", ReadOnly = true, OpenWorld = false)]
    [Description("Echoes a message back verbatim. Useful for verifying that the connection "
               + "between the client and this MCP server is healthy.")]
    public string Echo([Description("The text to echo back.")] string message)
    {
        var clean = Validate(message, nameof(message));
        Log.ToolInvoked(_logger, "echo");
        return clean;
    }

    internal static string GreetingFor(string languageCode) =>
        Greetings.TryGetValue(languageCode?.Trim() ?? string.Empty, out var greeting)
            ? greeting
            : throw new McpException($"No greeting for '{languageCode}'.");

    private static string Validate(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new McpException($"The '{parameterName}' argument is required.");
        }

        var trimmed = value.Trim();
        if (trimmed.Length > MaxInputLength)
        {
            throw new McpException(
                $"The '{parameterName}' argument must be at most {MaxInputLength} characters.");
        }

        return trimmed;
    }
}
```

Note the dictionary uses `StringComparer.OrdinalIgnoreCase`, so `"FR"` and `"fr"` both work without
any explicit lower-casing.

Five things to take away:

**`[McpServerToolType]` on the class, `[McpServerTool]` on the method.** Miss the class-level
attribute and the SDK never looks inside — no tools, no warning.

**The `[Description]` is a prompt, not a comment.** It is the only thing the model sees when
deciding whether to call your tool. `"Greets a person by name"` alone is thin; `"Use this to
welcome someone, or say hello to someone"` gives the model phrasings to match against. Write
descriptions for the model, not for other developers.

**`ReadOnly` and `OpenWorld` are behavioural hints.** `ReadOnly = true` tells a client this tool
changes nothing, so it can run without confirmation. `OpenWorld = false` says it does not reach
outside the server. Clients use these to decide what to auto-approve.

**Throw `McpException`, with a message the model can use.** The SDK turns it into a proper MCP
error response with `isError: true`, which the model can read and retry against. `"Unsupported
language 'tlh'. Supported codes: de, en, es, fr, hi."` is a message a model can act on.

**Cap your input.** `MaxInputLength` stops a runaway model relaying a megabyte through your server.

Add **`src/HelloMcp.Server/Log.cs`** for the source-generated loggers used above:

```csharp
using Microsoft.Extensions.Logging;

namespace HelloMcp.Server;

/// <summary>
/// Source-generated log methods: no boxing, no string formatting unless the record is
/// actually emitted.
/// </summary>
internal static partial class Log
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Tool {Tool} invoked")]
    public static partial void ToolInvoked(ILogger logger, string tool);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information,
                   Message = "Tool {Tool} invoked (language={Language})")]
    public static partial void ToolInvokedWithLanguage(ILogger logger, string tool, string language);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information,
                   Message = "Tool {Tool} invoked (timeZone={TimeZone})")]
    public static partial void ToolInvokedWithTimeZone(ILogger logger, string tool, string timeZone);
}
```

---

## 7. Run the server and talk to it by hand

```bash
dotnet run --project src/HelloMcp.Server
```

It looks like it has hung. It has not: it is waiting for JSON-RPC on stdin. Paste this and press
Enter:

```json
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"manual","version":"1"}}}
```

You get back a single line of JSON describing the server. Now send:

```json
{"jsonrpc":"2.0","method":"notifications/initialized"}
{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
```

The reply is your tool catalogue. Check `inputSchema.properties` — it should name `name` and
`language`, taken straight from your method signature.

Call the tool:

```json
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"say_hello","arguments":{"name":"Kuldeep"}}}
```

```json
{"jsonrpc":"2.0","id":3,"result":{"content":[{"type":"text","text":"Hello, Kuldeep! Welcome to the Model Context Protocol."}],"isError":false}}
```

That is the entire protocol. Press `Ctrl+C` to stop.

**Check your stdout hygiene while you are here.** On Linux or macOS:

```bash
echo '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"m","version":"1"}}}' \
  | dotnet run --project src/HelloMcp.Server 2>/dev/null
```

Discarding stderr should leave *only* JSON. Any prose means a log line escaped to stdout — go back
to step 5a.

---

## 8. Add the remaining tools

Two more, chosen to show something an LLM genuinely cannot do well alone.

Create **`src/HelloMcp.Server/Tools/UtilityTools.cs`**:

```csharp
using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace HelloMcp.Server.Tools;

public sealed record ServerTime(
    [property: JsonPropertyName("utc")] string Utc,
    [property: JsonPropertyName("local")] string Local,
    [property: JsonPropertyName("timeZone")] string TimeZone,
    [property: JsonPropertyName("utcOffset")] string UtcOffset,
    [property: JsonPropertyName("human")] string Human);

[McpServerToolType]
public sealed class UtilityTools
{
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<UtilityTools> _logger;

    public UtilityTools(TimeProvider timeProvider, ILogger<UtilityTools> logger)
    {
        _timeProvider = timeProvider;
        _logger = logger;
    }

    [McpServerTool(Name = "get_server_time", Title = "Get server time",
                   ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns the current date and time on the machine hosting this MCP server. "
               + "Use this whenever the user asks what time or date it is; the answer cannot be "
               + "known without calling this tool.")]
    public ServerTime GetServerTime(
        [Description("Optional time zone id, for example \"UTC\", \"India Standard Time\" or "
                   + "\"Asia/Kolkata\". Defaults to the server's local zone.")]
        string? timeZone = null)
    {
        var utcNow = _timeProvider.GetUtcNow();
        var zone = ResolveTimeZone(timeZone);
        var local = TimeZoneInfo.ConvertTime(utcNow, zone);

        Log.ToolInvokedWithTimeZone(_logger, "get_server_time", zone.Id);

        return new ServerTime(
            Utc: utcNow.ToString("O", CultureInfo.InvariantCulture),
            Local: local.ToString("O", CultureInfo.InvariantCulture),
            TimeZone: zone.Id,
            UtcOffset: FormatOffset(local.Offset),
            Human: local.ToString("dddd, d MMMM yyyy 'at' h:mm tt", CultureInfo.InvariantCulture));
    }

    [McpServerTool(Name = "add", Title = "Add two numbers", ReadOnly = true, OpenWorld = false)]
    [Description("Adds two numbers and returns their sum. Prefer this over doing arithmetic "
               + "yourself, because it is exact.")]
    public string Add(
        [Description("The first addend.")] double a,
        [Description("The second addend.")] double b)
    {
        var sum = a + b;
        if (double.IsNaN(sum) || double.IsInfinity(sum))
        {
            throw new McpException("The result is not a finite number; check the inputs.");
        }

        Log.ToolInvoked(_logger, "add");
        return Format(sum);
    }

    public static string Format(double value) =>
        Math.Round((decimal)value, 10).ToString("0.##########", CultureInfo.InvariantCulture);

    private static string FormatOffset(TimeSpan offset) =>
        (offset < TimeSpan.Zero ? "-" : "+")
        + offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture);
}
```

Four deliberate decisions here, each learned the hard way.

**Inject `TimeProvider`.** `DateTimeOffset.UtcNow` is untestable. `TimeProvider` lets a test pin
the instant and assert an exact string. That is why `AddMcp` registers `TimeProvider.System`.

**Format numbers through `decimal`.** `(0.1 + 0.2).ToString()` gives `0.30000000000000004`, and
`2 + 3` gives `5`. Rounding through `decimal` with a `0.##########` format gives `0.3` and `5`,
which is what a person expects to read.

**`UseStructuredContent = true`** makes the SDK emit a real JSON object plus an output schema,
rather than a stringified blob. Clients that understand structured content can use it directly.

**Return a `human` field.** This is not obvious and it is the single most useful trick in this
guide. Small models are unreliable at converting anything. Given
`{"local":"2026-08-24T15:34:18+05:30"}`, phi3 reported **"2:32 PM"** — wrong hour, wrong minute —
every single time. Adding a pre-rendered `"human":"Monday, 24 August 2026 at 3:34 PM"` and telling
the summariser to copy it verbatim fixed it on every run.

**The general principle: do the formatting in your tool, not in the model.** Models are good at
choosing and phrasing. They are bad at arithmetic and conversion. Give them finished values.

Register the new class in `AddMcp`:

```csharp
    .WithTools<GreetingTools>()
    .WithTools<UtilityTools>()
```

---

## 9. Add prompts and resources

Tools get all the attention, but MCP has two more primitives.

**Prompts** are reusable templates the *server* owns, so you can improve the wording without
shipping a new client. Create **`src/HelloMcp.Server/Prompts/HelloPrompts.cs`**:

```csharp
using System.ComponentModel;
using ModelContextProtocol.Server;

namespace HelloMcp.Server.Prompts;

[McpServerPromptType]
public sealed class HelloPrompts
{
    [McpServerPrompt(Name = "friendly_greeting")]
    [Description("Asks the model to greet someone warmly using the server's greeting tool.")]
    public static string FriendlyGreeting(
        [Description("The name of the person to greet.")] string name,
        [Description("Optional ISO 639-1 language code, e.g. 'fr'.")] string? language = null)
    {
        var suffix = string.IsNullOrWhiteSpace(language)
            ? string.Empty
            : $" Greet them in the language with ISO 639-1 code '{language.Trim()}'.";

        return $"Use the say_hello tool to greet {name}, then add one short, warm sentence "
             + $"welcoming them to the Model Context Protocol.{suffix}";
    }
}
```

**Resources** are read-only data addressed by URI. Create
**`src/HelloMcp.Server/Resources/ServerResources.cs`**:

```csharp
using System.ComponentModel;
using ModelContextProtocol.Server;

namespace HelloMcp.Server.Resources;

[McpServerResourceType]
public sealed class ServerResources
{
    [McpServerResource(UriTemplate = "hello://server/info", Name = "server_info",
                       MimeType = "application/json")]
    [Description("Basic facts about this server.")]
    public static string ServerInfo() =>
        """{"name":"hello-mcp-server","version":"1.0.0","language":"C#"}""";

    [McpServerResource(UriTemplate = "hello://greetings/{language}", Name = "greeting_template",
                       MimeType = "text/plain")]
    [Description("The greeting word for a given ISO 639-1 language code.")]
    public static string GreetingTemplate(string language) =>
        Tools.GreetingTools.GreetingFor(language);
}
```

The second is a **templated** resource: `{language}` is filled from the requested URI, so
`hello://greetings/fr` returns `Bonjour`.

`WithPromptsFromAssembly()` and `WithResourcesFromAssembly()` in `AddMcp` already discover both.
Rebuild and check with `prompts/list` and `resources/list` the way you did in step 7.

---

## 10. Serve over HTTP as well

Already done, in step 5b. Try it:

```bash
dotnet run --project src/HelloMcp.Server -- --http
```

In another terminal:

```bash
curl http://localhost:5099/healthz
# {"status":"ok"}

curl -i -X POST http://localhost:5099/mcp \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"curl","version":"1"}}}'
```

**Streamable HTTP is stateful.** The response carries an `Mcp-Session-Id` header, and every
subsequent request must send it back. Without it you get `400 Bad Request` — which looks like a
malformed body and is not.

Responses may arrive as a plain JSON body or as a single Server-Sent Events `data:` frame. Both
are valid; a client must handle either.

**Which transport should you use?** stdio for anything local — the client spawns your process,
there is no port, no auth and no CORS. HTTP when the server is remote or shared.

---

## 11. Build the chat client

The server works. Now the other half: a client that gives a model access to those tools.

Four ingredients:

1. an **MCP client** that launches the server and lists its tools
2. an **`IChatClient`** that talks to Ollama
3. an **agent** that decides which tool to call
4. a **console loop**

### 11a. Connecting to the server

```csharp
using ModelContextProtocol.Client;

var transport = new StdioClientTransport(new StdioClientTransportOptions
{
    Command = command,
    Arguments = arguments,
    Name = "hello-mcp-server",
    ShutdownTimeout = TimeSpan.FromSeconds(5),

    // The server logs to stderr. Surfacing it turns a silent hang into a
    // diagnosable failure.
    StandardErrorLines = line => Console.Error.WriteLine(line),
});

await using var client = await McpClient.CreateAsync(transport);
var tools = await client.ListToolsAsync();
```

The interesting part is working out `command`. During development your server is a build output,
and **the client must find the same configuration it was built as**. Prefer, in order: an explicit
setting, a published binary sitting next to the client, the server's build output for *this app's*
configuration, and only then `dotnet run`:

```csharp
// The build configuration this assembly was compiled in.
private static string CurrentConfiguration() =>
    Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
        is { Length: > 0 } configuration
        ? configuration
        : "Debug";
```

That last fallback matters more than it looks. A bare `dotnet run` defaults to **Debug**, so a
Release-only build — which is what CI and most deployments produce — would fail to find a server
sitting right there. And if it silently resolves the wrong configuration, your edits appear to do
nothing at all, which is a genuinely baffling way to lose an hour.

For HTTP, the same client works with a different transport:

```csharp
new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri("http://localhost:5099/mcp"),
    Name = "hello-mcp-server",
});
```

### 11b. Talking to Ollama

`Microsoft.Extensions.AI` gives you one interface, `IChatClient`, over every provider. Ollama
exposes an OpenAI-compatible endpoint, so a thin client over `HttpClient` is enough — and it lets
you answer a question no wrapper exposes: *can this model accept tool definitions at all?*

### 11c. The console loop

```csharp
while (true)
{
    Console.Write("you> ");
    var line = Console.ReadLine();
    if (line is null) break;

    line = line.Trim();
    if (line.Length == 0) continue;

    if (line.StartsWith('/'))
    {
        if (HandleCommand(line, tools)) break;
        continue;
    }

    await TurnAsync(client, tools, chat, line);
}
```

Support `/tools`, `/reset`, `/help` and `/exit`. `/tools` in particular is the fastest way to see
whether your server is exposing what you think it is.

---

## 12. Handle models that cannot call tools

Here is the problem you will hit on your first run with a small local model:

```json
{"error":"registry.ollama.ai/library/phi3:latest does not support tools"}
```

HTTP 400. Most small models ship without a tool template, and Ollama refuses outright. If your app
only supports native tool calling, it does not work on the hardware most people have.

**Detect it** by sending a throwaway request with a tool attached and inspecting the failure:

```csharp
if (response.StatusCode == HttpStatusCode.BadRequest &&
    body.Contains("does not support tools", StringComparison.OrdinalIgnoreCase))
{
    return false;
}
```

**Then adapt.** Three strategies:

| Strategy | When | How |
| --- | --- | --- |
| Native tool calling | Model supports it | `ChatOptions.Tools`; the SDK handles the round trip |
| **Prompt planner** | Model does not | The catalogue goes in the *prompt*; the model replies with JSON |
| Offline routing | No model at all | Deterministic keyword rules |

### The prompt planner

Ask the model for a small JSON decision object:

```
You route user requests to tools. Reply with a single JSON object and nothing else.

Schema:
{"tool": "<tool name or null>", "arguments": {<arguments>}}

Available tools:
- say_hello: Greets a person by name...
  arguments schema: {"type":"object","properties":{"name":{"type":"string"}...}}

Rules:
- If a tool can answer the request, name it and supply its arguments.
- If no tool fits, reply exactly {"tool": null}.
- Never invent tool names or argument names.
- Output JSON only. No prose, no markdown fences.

Examples:
User: say hi to Ada    ->  {"tool": "say_hello", "arguments": {"name": "Ada"}}
User: what time is it  ->  {"tool": "get_server_time", "arguments": {}}
User: who wrote Hamlet ->  {"tool": null}
```

Include the **real JSON schema** for each tool. Without it the model invents argument names. The
examples matter too — especially the `null` one, which teaches the model that declining is a valid
answer. Without it, small models call a tool for everything.

### Salvaging the JSON

The model will not honour "JSON only". You get markdown fences, prose preambles, trailing
explanations. Rather than fail the turn, find the first **balanced** `{...}`:

```csharp
var depth = 0;
var inString = false;
var escaped = false;

for (var i = start; i < text.Length; i++)
{
    var c = text[i];

    if (escaped)              { escaped = false; continue; }
    if (c == '\\' && inString) { escaped = true;  continue; }
    if (c == '"')             { inString = !inString; continue; }
    if (inString)             { continue; }

    if (c == '{') depth++;
    else if (c == '}' && --depth == 0)
    {
        return text[start..(i + 1)];
    }
}
```

The string tracking is not optional. A naive brace counter breaks on
`{"message": "a } b"` — which a model will absolutely produce.

### Summarising the result

Once the tool has run, ask the model to phrase the answer. The rules here are load-bearing:

```
Rules:
- If the result has a 'human' field, use that text as your answer, word for word.
- Otherwise copy values exactly as given; never recompute, convert or reformat them.
- Respect what each field name means. A 'utc' field is UTC and a 'local' field is local
  time in the given 'timeZone'; do not present one as the other.
- Do not invent detail that is not in the result.
- Do not mention JSON, tools, or that a tool was called.
- Answer in one or two short sentences.
```

Every line there exists because a model got it wrong without it.

### Always ship an offline path

If no model is reachable, fall back to keyword rules. It keeps the app usable, and — more
importantly — it makes your MCP wiring testable in CI without a GPU:

```bash
dotnet run --project src/HelloMcp.Chat -- --provider none --ask "hello Kuldeep"
```

---

## 13. Test it properly

### Unit tests — fast, no processes

`TimeProvider` pays off here:

```csharp
[Fact]
public void GetServerTime_SuppliesHumanReadableLocalTime()
{
    var instant = new DateTimeOffset(2026, 3, 12, 9, 30, 0, TimeSpan.Zero);

    var result = CreateUtilityTools(new FixedTimeProvider(instant)).GetServerTime("Asia/Kolkata");

    Assert.Equal("Thursday, 12 March 2026 at 3:00 PM", result.Human);
}

[Theory]
[InlineData(2, 3, "5")]
[InlineData(0.1, 0.2, "0.3")]
[InlineData(17.5, 24.25, "41.75")]
public void Add_FormatsExactly(double a, double b, string expected) =>
    Assert.Equal(expected, CreateUtilityTools().Add(a, b));
```

### Integration tests — the real server, a real pipe

Spawn the built executable and speak raw JSON-RPC.

**Do not close stdin.** This is the trap:

```csharp
// WRONG: the server sees EOF and shuts down before it can reply.
await writer.WriteLineAsync(request);
writer.Close();
var response = await reader.ReadLineAsync();   // null
```

A real client holds the pipe open. So must your test — write, flush, read, and only close in
teardown.

**Test stdout purity.** Record every line the server writes, then assert all of them are JSON-RPC:

```csharp
[Fact]
public async Task Stdout_ContainsOnlyJsonRpc()
{
    await CallAsync("say_hello", new() { ["name"] = "Ada" });
    await CallAsync("get_server_time", new());

    foreach (var line in CapturedStdout)
    {
        Assert.StartsWith("{", line, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(line);
        Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
    }
}
```

Verify the test can actually fail: add `Console.WriteLine("hi")` to `Program.cs` and re-run. Every
stdio test should break. A guard you have never seen fail is not a guard.

Run everything:

```bash
dotnet run --project tests/HelloMcp.Tests
```

> **Known quirk.** On .NET 10 with the xunit.v3 layout used here, `dotnet test` reports
> "Zero tests ran". The `Microsoft.Testing.Platform` runner in `global.json` is invoked directly by
> `dotnet run --project tests/HelloMcp.Tests`, which works correctly. Use that.

---

## 14. Connect a real MCP client

For **VS Code**, create `.vscode/mcp.json`:

```json
{
  "servers": {
    "hello-mcp": {
      "type": "stdio",
      "command": "dotnet",
      "args": [
        "run",
        "--project",
        "${workspaceFolder}/src/HelloMcp.Server",
        "--no-build"
      ]
    }
  }
}
```

For **Claude Desktop**, the same block goes under `mcpServers` in `claude_desktop_config.json`
(`%APPDATA%\Claude\` on Windows, `~/Library/Application Support/Claude/` on macOS). Use an
**absolute path** there, and prefer pointing at the published executable rather than `dotnet run`,
because the build output on stdout would corrupt the protocol stream on a cold build.

Restart the client after editing, then ask it *"what time is it on the MCP server?"* and watch it
call your tool.

---

## 15. Add CI

`.github/workflows/ci.yml`:

```yaml
name: ci

on:
  push:
    branches: [main]
  pull_request:
    branches: [main]

jobs:
  build:
    name: build & test (${{ matrix.os }})
    runs-on: ${{ matrix.os }}
    strategy:
      fail-fast: false
      matrix:
        os: [ubuntu-latest, windows-latest]

    steps:
      - uses: actions/checkout@v4

      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'

      - run: dotnet restore

      # Warnings are errors in this repo, so this step also enforces analyzer rules.
      - run: dotnet build --no-restore -c Release

      # xunit.v3 test apps are self-executing under Microsoft.Testing.Platform, and
      # running the app directly is the supported path on the .NET 10 SDK.
      - name: Test
        run: dotnet run --project tests/HelloMcp.Tests -c Release --no-build -- --output Detailed

      - name: Verify the chat app runs without a model
        run: dotnet run --project src/HelloMcp.Chat -c Release --no-build -- --provider none --ask "hello CI"

      - name: Verify the server's --help does not start a session
        run: dotnet run --project src/HelloMcp.Server -c Release --no-build -- --help
```

Build on **both** Linux and Windows. Path handling, line endings and process launching differ, and
this project touches all three.

Those last two steps matter more than they look. The first proves the chat client can still reach
the server and call a tool with no model available — the exact situation in CI. The second proves
`--help` exits without starting a protocol session, which is the one time writing to stdout is
safe.

---

## 16. Troubleshooting

**The client connects, then immediately disconnects.**
Something wrote to stdout. Run the server with stderr discarded and check that only JSON appears
(step 7). Re-read step 5a.

**"Address already in use" when a client starts the server.**
stdio mode is opening a socket. Use `Host.CreateApplicationBuilder`, not
`WebApplication.CreateBuilder`. See step 5b.

**`tools/list` returns an empty array.**
Either `[McpServerToolType]` is missing from the class, the class was never registered with
`.WithTools<T>()`, or trimming removed it. See steps 6 and 4.

**HTTP mode returns 400 after a successful `initialize`.**
You are not sending the `Mcp-Session-Id` header back. See step 10.

**`does not support tools` from Ollama.**
Expected for small models. Use the prompt planner (step 12), or pull a tool-capable model such as
`qwen2.5:1.5b`.

**The model reports the wrong time.**
It is reformatting a timestamp and getting it wrong. Return a pre-rendered `human` field and tell
the summariser to copy it verbatim. See step 8.

**Your edits appear to have no effect in the chat client.**
It is launching a stale binary from the other build configuration. See `McpConnection.ResolveServerCommand`
and step 11a.

**`dotnet test` says "Zero tests ran".**
Known quirk of this xunit.v3 layout on .NET 10. Use
`dotnet run --project tests/HelloMcp.Tests`.

**A test reads `null` instead of a response.**
Your test closed stdin, so the server shut down. Hold the pipe open. See step 13.

---

## Where to go next

- Read **[docs/how-it-works.md](docs/how-it-works.md)** for a plain-language tour of the finished server
- Add a tool that calls a real API — a weather service, your issue tracker, a database
- Add [elicitation](https://modelcontextprotocol.io/specification), so a tool can ask the user a
  follow-up question mid-call
- Try the same exercise in another language:
  [Java](https://github.com/kuldeepcodes/hello-mcp-java) ·
  [Python](https://github.com/kuldeepcodes/hello-mcp-python)
- Read the [MCP specification](https://modelcontextprotocol.io/specification) — it is short

The complete, working source for everything above is in this repository.
