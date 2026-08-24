# hello-mcp-dotnet

[![ci](https://github.com/kuldeepcodes/hello-mcp-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/kuldeepcodes/hello-mcp-dotnet/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/download)
[![licence: MIT](https://img.shields.io/badge/licence-MIT-green.svg)](LICENSE)

A **hello-world [Model Context Protocol](https://modelcontextprotocol.io) server in .NET**, plus a
console chat app that talks to it using a **small local LLM**.

It is deliberately small, but it is not a toy: it uses the official MCP C# SDK, is covered by 66
automated tests including real protocol round-trips, builds with warnings-as-errors, and handles
the things that actually break MCP servers in production.

> New to MCP? **[docs/how-it-works.md](docs/how-it-works.md)** explains the server in plain
> language — what a tool actually is, and the two details that bite everyone the first time.
>
> **Want to build it yourself?** **[GETTING-STARTED.md](GETTING-STARTED.md)** rebuilds this entire
> project from an empty directory, one step at a time.

```
$ dotnet run --project src/HelloMcp.Chat

  hello-mcp-chat v1.0.0
  a Model Context Protocol client for .NET

Starting the MCP server ...
Connected to hello-mcp-server v1.0.0 (4 tools)
Model: Ollama · phi3:latest · prompt-based tool selection

you> what is the current UTC time?
  [tool] get_server_time -> {"utc":"2026-08-24T06:54:39Z","local":"2026-08-24T12:24:39+05:30", ... }
bot> The current UTC time is 2026-08-24T06:54:39Z.

you> add 17.5 and 24.25
  [tool] add {"a":"17.5","b":"24.25"} -> 41.75
bot> The sum of 17.5 and 24.25 is 41.75.

you> who wrote Hamlet?
bot> William Shakespeare
```

Note the third turn: the model correctly decided **not** to call a tool.

---

## Contents

| Project | What it is |
| --- | --- |
| `src/HelloMcp.Server` | The MCP server. Tools, prompts and resources over **stdio** or **streamable HTTP**. |
| `src/HelloMcp.Chat` | A console chat client. Connects to the server, discovers its tools, and drives them with an LLM. |
| `tests/HelloMcp.Tests` | Unit tests plus integration tests that launch the real server and speak real JSON-RPC to it. |

---

## Quick start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). Nothing else is mandatory.

```bash
git clone https://github.com/kuldeepcodes/hello-mcp-dotnet.git
cd hello-mcp-dotnet
dotnet build

# Chat. Works with no model installed, using deterministic routing.
dotnet run --project src/HelloMcp.Chat -- --provider none --ask "hello world"
```

### With a local model (recommended)

[Ollama](https://ollama.com) gives you a local model with no API key and no cost:

```bash
ollama pull qwen2.5:1.5b            # ~1 GB, and it supports native tool calling
dotnet run --project src/HelloMcp.Chat -- --model qwen2.5:1.5b
```

Already have something else pulled? Point at it — `phi3`, `llama3.2`, `gemma2`, anything:

```bash
dotnet run --project src/HelloMcp.Chat -- --model phi3
```

### With a hosted model

Any OpenAI-compatible endpoint works — OpenAI, Azure OpenAI, GitHub Models, LM Studio, vLLM:

```bash
export OPENAI_API_KEY=sk-...
dotnet run --project src/HelloMcp.Chat -- --provider openai
```

---

## The server

### Tools

| Tool | Description |
| --- | --- |
| `say_hello` | Greets someone by name, in one of 10 languages. |
| `echo` | Returns a message verbatim — a connection health check. |
| `get_server_time` | Current date and time, with time zone support. Returns **structured content**. |
| `add` | Adds two numbers exactly. |

It also exposes two **prompts** (`friendly_greeting`, `summarize_capabilities`) and two
**resources** (`hello://server/info`, and the templated `hello://greetings/{language}`).

### Running it

```bash
dotnet run --project src/HelloMcp.Server              # stdio (default)
dotnet run --project src/HelloMcp.Server -- --http    # HTTP on :5099
dotnet run --project src/HelloMcp.Server -- --help
```

In HTTP mode the MCP endpoint is `/` and there is a liveness probe at `/healthz`.

### Using it from an MCP client

A [`.vscode/mcp.json`](.vscode/mcp.json) is included, so VS Code will offer the server
automatically. For Claude Desktop or any other stdio client:

```json
{
  "mcpServers": {
    "hello-mcp": {
      "command": "dotnet",
      "args": ["run", "--project", "/absolute/path/to/src/HelloMcp.Server", "--no-build"]
    }
  }
}
```

---

## Three things this gets right that hello-world MCP servers usually get wrong

**1. stdout is sacred.** In stdio mode, stdout *is* the JSON-RPC channel. A single stray
`Console.WriteLine` — or a default console logger — corrupts the stream and the client silently
drops the connection. Every log record here is forced to stderr:

```csharp
services.Configure<ConsoleLoggerOptions>(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
```

There is a test that asserts stdout contains nothing but valid JSON.

**2. An stdio server must not open a socket.** Building the server on `WebApplication` seems
harmless, but it binds Kestrel's default port even when you only wanted stdio — so the second
instance crashes with `address already in use`. The integration tests caught exactly this. The
server now uses a plain generic host for stdio and a web host only for HTTP.

**3. Tool errors are protocol results, not crashes.** Bad input returns an MCP error result and
the session stays alive. Tests assert the session still works after a failed call.

---

## Working with a model that cannot call tools

Most small local models — `phi3`, and many 1–3B builds — ship without a tool template, so Ollama
rejects any request carrying a `tools` array:

```
{"error":"registry.ollama.ai/library/phi3:latest does not support tools"}
```

Rather than require hardware or a model you may not have, the chat app probes what is available
and picks one of three strategies:

| Strategy | When | How tools get chosen |
| --- | --- | --- |
| **Native tool calling** | The model supports it (hosted models, `qwen2.5`, `llama3.2`) | The model emits real tool calls; `FunctionInvokingChatClient` runs the loop. |
| **Prompt planner** | The model has no tool template (`phi3`) | The model is shown the tool catalogue and asked for a small JSON decision object, which is then executed. |
| **Offline routing** | No model reachable at all | Fixed keyword rules. Not clever, but it keeps the MCP wiring usable and testable. |

The selected strategy and the reason for it are printed at startup, so the behaviour is never a
mystery. The planner is deliberately conservative: anything it cannot parse becomes "no tool",
and the model just answers in prose.

Small models also produce untidy JSON — markdown fences, prose either side, braces inside
strings. `JsonExtractor` salvages the first balanced object rather than failing the turn.

---

## Configuration

Settings come from `appsettings.json`, then `HELLOMCP_`-prefixed environment variables, then the
command line — standard .NET precedence. Everything is validated at startup.

```bash
HELLOMCP_HelloMcp__HttpPort=8080 dotnet run --project src/HelloMcp.Server -- --http
HELLOMCP_Chat__OllamaModel=llama3.2 dotnet run --project src/HelloMcp.Chat
```

API keys are read from `OPENAI_API_KEY` (or `HELLOMCP_Chat__OpenAiApiKey`) and are never written
to configuration files.

### Chat commands

`/tools` · `/prompts` · `/reset` · `/help` · `/exit`

---

## Tests

```bash
dotnet run --project tests/HelloMcp.Tests
```

65 tests: tool behaviour against an injected clock, JSON salvage, and — most usefully —
integration tests that spawn the real server as a child process and drive it through the real
MCP client over stdio, covering the handshake, tool schemas, structured content, prompts,
templated resources, and error handling. One test drives the server with raw JSON-RPC and
asserts that stdout carries nothing but protocol messages.

> `dotnet test` currently reports "Zero tests ran" on the .NET 10 SDK for this project layout.
> xunit.v3 test apps are self-executing under Microsoft.Testing.Platform, so
> `dotnet run --project tests/HelloMcp.Tests` is the reliable command, and it is what CI uses.

---

## Docker

```bash
docker build -t hello-mcp-server .
docker run --rm -p 5099:5099 hello-mcp-server
curl http://localhost:5099/healthz
```

The image runs as an unprivileged user and serves the HTTP transport, since stdio needs the
client to own the process's stdin and stdout.

---

## Design notes

- **The Ollama and OpenAI clients are hand-written** implementations of `IChatClient` (~250 lines
  each) rather than a wrapper package. The app needs to detect tool support and degrade when it is
  missing, which no wrapper exposes. They implement only what this app uses.
- **`McpClientTool` derives from `AIFunction`**, so discovered MCP tools drop straight into
  `ChatOptions.Tools` with no adapter.
- **Logging uses `[LoggerMessage]`** source generation — allocation-free, and argument evaluation
  is skipped entirely when the level is disabled.
- **Central package management** via `Directory.Packages.props`; every version is pinned in one
  place.
- **Warnings are errors**, with `latest-recommended` analysis. The analyzers were left switched on
  rather than suppressed.

## Limitations

- The prompt planner is less accurate than native tool calling. A 3B model will occasionally pick
  the wrong tool or mangle an argument. Use a tool-capable model when accuracy matters.
- Streaming for the OpenAI-compatible client falls back to a single non-streaming call; SSE
  streaming with partial tool-call deltas was not worth the complexity here.
- There is no authentication on the HTTP transport. The SDK supports OAuth; wiring it up is out of
  scope for a hello-world.

## Built with

| | |
| --- | --- |
| [ModelContextProtocol](https://github.com/modelcontextprotocol/csharp-sdk) 2.2.0 | Official MCP C# SDK |
| [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/) 10.9.0 | `IChatClient` abstractions and the tool-calling loop |
| [xunit.v3](https://xunit.net) 4.0.0 | Tests, on Microsoft.Testing.Platform |

## The same project in other languages

This is one of three parallel implementations, same tools, same behaviour, same lessons:

- **hello-mcp-dotnet** — C# / .NET 10 *(you are here)*
- **[hello-mcp-java](https://github.com/kuldeepcodes/hello-mcp-java)** — Java 17 / Spring Boot
- **[hello-mcp-python](https://github.com/kuldeepcodes/hello-mcp-python)** — Python 3.14+

## Licence

MIT — see [LICENSE](LICENSE).
