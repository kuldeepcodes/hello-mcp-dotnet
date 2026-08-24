# How it works

A plain-language walkthrough of the server. If you have never written an MCP server before,
start here.

## The big idea

MCP lets an AI model **use your code**. Think of it as a USB port: your server plugs in and
says *"here are the things I can do"*, and any MCP client — VS Code, Claude Desktop, the chat
app in this repo — can use them without knowing anything about C#.

Underneath it is just **JSON-RPC**: plain JSON messages travelling back and forth.

```
client → {"method":"tools/list"}                        "what can you do?"
server → {"tools":[{"name":"say_hello", ...}]}          "here is my menu"
client → {"method":"tools/call","name":"say_hello", …}  "do this one"
server → {"content":[{"text":"Hello, Kuldeep!"}]}       "done"
```

You never write that JSON by hand. The SDK does it.

## 1. A tool is just a method

This is the part that surprises people: there is no plumbing. Write an ordinary C# method and
add two attributes.

```csharp
[McpServerToolType]                             // "look inside this class for tools"
public sealed class GreetingTools
{
    [McpServerTool(Name = "say_hello")]         // "this method is a tool"
    [Description("Greets a person by name...")] // the AI reads THIS to decide
    public string SayHello(
        [Description("The name of the person to greet.")] string name,
        [Description("Optional ISO 639-1 code such as en, fr, hi.")] string? language = null)
    {
        // ordinary C# from here on
    }
}
```

At startup the SDK scans for those attributes and **generates the JSON schema from your method
signature**. `string name` becomes a required string; `string? language = null` becomes
optional. Rename a parameter and the schema follows automatically.

> **The `[Description]` text is not a comment.** It is sent to the model, and it is the only
> thing the model uses to decide whether to call your tool. A vague description means the wrong
> tool gets called. Treat the wording as part of your public API.

## 2. Errors are answers, not crashes

```csharp
if (!Greetings.TryGetValue(code, out var greeting))
{
    throw new McpException(
        $"Unsupported language '{code}'. Supported codes: {string.Join(", ", ...)}.");
}
```

`McpException` is turned into a proper protocol error result. The conversation continues, and
because the message lists the valid codes the model can correct itself and retry. An ordinary
unhandled exception would tear down the session instead.

There is a test asserting the session still works after a failed tool call.

## 3. Two ways to talk

```csharp
return options.Transport == McpTransport.Http
    ? await RunHttpAsync(passthrough, options)
    : await RunStdioAsync(passthrough, options);
```

| Transport | How it works | Use it for |
| --- | --- | --- |
| **stdio** (default) | The client launches your server as a child process and talks over its stdin/stdout pipes. | Local tools. Private, no network, no ports. |
| **HTTP** | A normal web server speaking streamable HTTP. | Remote or shared servers. |

Tools are registered identically either way:

```csharp
services.AddMcpServer(...)
    .WithTools<GreetingTools>()
    .WithTools<UtilityTools>()
    .WithPromptsFromAssembly()
    .WithResourcesFromAssembly();
```

## 4. The two details that actually bite

Both of these are invisible until something breaks, and both cost real debugging time while
building this repo.

### Never write to stdout in stdio mode

In stdio mode **stdout *is* the JSON-RPC channel**. A single stray `Console.WriteLine`, or a
console logger left on its default, lands in the middle of the JSON stream. The client sees
corrupt data and silently disconnects — usually with no useful error anywhere.

So every log record is forced to stderr:

```csharp
services.Configure<ConsoleLoggerOptions>(
    o => o.LogToStandardErrorThreshold = LogLevel.Trace);
```

`StdioProtocolTests` drives the server with raw JSON-RPC and asserts that **every** line on
stdout parses as JSON, so this cannot regress unnoticed.

### An stdio server must not open a socket

The first version of this server was built entirely on `WebApplication`. That looks harmless,
but a web host starts Kestrel on a default port even when you only asked for stdio — so the
moment a second instance started, it died with `address already in use`. The integration tests
caught it.

The fix is to pick the host to match the transport:

- stdio → `Host.CreateApplicationBuilder` (a plain generic host, no web server)
- HTTP → `WebApplication.CreateBuilder`

## 5. Beyond tools

Tools are actions. MCP has two other primitives, and this server demonstrates both:

- **Prompts** (`HelloPrompts.cs`) — reusable prompt templates the *server* owns, so the wording
  can be improved without shipping a new client.
- **Resources** (`ServerResources.cs`) — read-only context a client can fetch, including
  templated URIs such as `hello://greetings/{language}`.

## Mental model

```
Your C# method                        ← you write this
        ↓  [McpServerTool] + [Description]
SDK reflects and builds a JSON schema  ← automatic
        ↓  JSON-RPC over stdio or HTTP
MCP client (VS Code, Claude, this repo's chat app)
        ↓
The model reads your descriptions and decides what to call
```

You write ordinary methods. The attributes and the SDK do the rest.

## Where to look next

| File | What it shows |
| --- | --- |
| `src/HelloMcp.Server/Tools/GreetingTools.cs` | The simplest possible tools, plus input validation. |
| `src/HelloMcp.Server/Tools/UtilityTools.cs` | Structured output, an injected `TimeProvider`, cross-platform time zones. |
| `src/HelloMcp.Server/Program.cs` | Transport selection, and the stderr logging rule. |
| `tests/HelloMcp.Tests/StdioProtocolTests.cs` | Proof that stdout stays clean. |
| `src/HelloMcp.Chat/Agent/McpChatAgent.cs` | The client side: discovering tools and getting a model to pick one. |
