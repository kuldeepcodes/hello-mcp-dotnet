using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace HelloMcp.Chat.Llm;

/// <summary>
/// A minimal <see cref="IChatClient"/> over the Ollama HTTP API.
/// </summary>
/// <remarks>
/// <para>
/// This is deliberately hand-written rather than taken from a wrapper package: the app needs
/// to know whether the selected model supports native tool calling, and to degrade gracefully
/// when it does not. Many small models (phi3 among them) have no tool template at all, and
/// Ollama answers such requests with HTTP 400 "does not support tools".
/// </para>
/// <para>
/// Only the subset of the API this app needs is implemented — chat, streaming chat, and
/// tool calls. It is not a general-purpose Ollama SDK.
/// </para>
/// </remarks>
public sealed class OllamaChatClient : IChatClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly string _model;
    private readonly bool _ownsHttpClient;

    public OllamaChatClient(HttpClient httpClient, string model, bool ownsHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        _http = httpClient;
        _model = model;
        _ownsHttpClient = ownsHttpClient;
        Metadata = new ChatClientMetadata("ollama", httpClient.BaseAddress, model);
    }

    /// <summary>Provider metadata surfaced through <see cref="GetService"/>.</summary>
    public ChatClientMetadata Metadata { get; }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var payload = BuildRequest(messages, options, stream: false);

        using var response = await _http
            .PostAsJsonAsync("api/chat", payload, JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        var body = await response.Content
            .ReadFromJsonAsync<JsonNode>(JsonOptions, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Ollama returned an empty response body.");

        return ToChatResponse(body);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var payload = BuildRequest(messages, options, stream: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(payload, options: JsonOptions),
        };

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        // Ollama streams newline-delimited JSON objects, one per token batch.
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            if (node is null)
            {
                continue;
            }

            var contents = ExtractContents(node["message"]);
            if (contents.Count > 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, contents) { ModelId = _model };
            }

            if (node["done"]?.GetValue<bool>() == true)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is not null)
        {
            return null;
        }

        return serviceType == typeof(ChatClientMetadata) ? Metadata
             : serviceType.IsInstanceOfType(this) ? this
             : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }

    /// <summary>
    /// Asks Ollama whether <paramref name="model"/> can accept tool definitions.
    /// </summary>
    /// <remarks>
    /// There is no capability endpoint, so this sends a throwaway request carrying a tool and
    /// inspects the failure. A model without a tool template fails fast with HTTP 400 and a
    /// body containing "does not support tools", which is cheap to detect.
    /// </remarks>
    public static async Task<bool> SupportsToolsAsync(
        HttpClient http, string model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);

        var probe = new
        {
            model,
            messages = new[] { new { role = "user", content = "ping" } },
            stream = false,
            // Keep the probe as cheap as possible; we only care about the rejection.
            options = new { num_predict = 1 },
            tools = new object[]
            {
                new
                {
                    type = "function",
                    function = new
                    {
                        name = "noop",
                        description = "No-op used only to detect tool support.",
                        parameters = new { type = "object", properties = new { } },
                    },
                },
            },
        };

        try
        {
            using var response = await http
                .PostAsJsonAsync("api/chat", probe, JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return !body.Contains("does not support tools", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>Lists the models the daemon currently has pulled.</summary>
    public static async Task<IReadOnlyList<string>> ListModelsAsync(
        HttpClient http, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);

        try
        {
            var node = await http
                .GetFromJsonAsync<JsonNode>("api/tags", JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (node?["models"] is not JsonArray models)
            {
                return [];
            }

            return [.. models
                .Select(m => m?["name"]?.GetValue<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return [];
        }
    }

    private Dictionary<string, object?> BuildRequest(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var request = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = options?.ModelId ?? _model,
            ["messages"] = messages.Select(ToOllamaMessage).ToArray(),
            ["stream"] = stream,
            ["options"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["temperature"] = options?.Temperature ?? 0.1f,
                ["num_predict"] = options?.MaxOutputTokens ?? 512,
            },
        };

        if (options?.ResponseFormat is ChatResponseFormatJson)
        {
            request["format"] = "json";
        }

        var functions = options?.Tools?.OfType<AIFunctionDeclaration>().ToArray() ?? [];
        if (functions.Length > 0)
        {
            request["tools"] = functions.Select(ToOllamaTool).ToArray();
        }

        return request;
    }

    private static object ToOllamaTool(AIFunctionDeclaration function) => new
    {
        type = "function",
        function = new
        {
            name = function.Name,
            description = function.Description,
            parameters = JsonSerializer.Deserialize<JsonNode>(function.JsonSchema, JsonOptions),
        },
    };

    private static object ToOllamaMessage(ChatMessage message)
    {
        // A message carrying tool results maps to Ollama's "tool" role, one entry per result.
        var results = message.Contents.OfType<FunctionResultContent>().ToArray();
        if (results.Length > 0)
        {
            return new
            {
                role = "tool",
                content = string.Join("\n", results.Select(r => r.Result?.ToString() ?? string.Empty)),
            };
        }

        var calls = message.Contents.OfType<FunctionCallContent>().ToArray();
        if (calls.Length > 0)
        {
            return new
            {
                role = "assistant",
                content = message.Text ?? string.Empty,
                tool_calls = calls.Select(c => new
                {
                    function = new { name = c.Name, arguments = c.Arguments },
                }).ToArray(),
            };
        }

        return new { role = MapRole(message.Role), content = message.Text ?? string.Empty };
    }

    private static string MapRole(ChatRole role) =>
        role == ChatRole.System ? "system"
        : role == ChatRole.Assistant ? "assistant"
        : role == ChatRole.Tool ? "tool"
        : "user";

    private ChatResponse ToChatResponse(JsonNode body)
    {
        var contents = ExtractContents(body["message"]);
        if (contents.Count == 0)
        {
            contents.Add(new TextContent(string.Empty));
        }

        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = body["model"]?.GetValue<string>() ?? _model,
            FinishReason = contents.OfType<FunctionCallContent>().Any()
                ? ChatFinishReason.ToolCalls
                : ChatFinishReason.Stop,
        };

        var input = body["prompt_eval_count"]?.GetValue<int>();
        var output = body["eval_count"]?.GetValue<int>();
        if (input is not null || output is not null)
        {
            response.Usage = new UsageDetails
            {
                InputTokenCount = input,
                OutputTokenCount = output,
                TotalTokenCount = (input ?? 0) + (output ?? 0),
            };
        }

        return response;
    }

    private static List<AIContent> ExtractContents(JsonNode? message)
    {
        var contents = new List<AIContent>();
        if (message is null)
        {
            return contents;
        }

        if (message["content"]?.GetValue<string>() is { Length: > 0 } text)
        {
            contents.Add(new TextContent(text));
        }

        if (message["tool_calls"] is not JsonArray toolCalls)
        {
            return contents;
        }

        foreach (var call in toolCalls)
        {
            var fn = call?["function"];
            var name = fn?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            contents.Add(new FunctionCallContent(
                callId: call?["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"),
                name: name,
                arguments: ParseArguments(fn?["arguments"])));
        }

        return contents;
    }

    /// <summary>
    /// Reads tool-call arguments, accepting both a JSON object (Ollama) and a
    /// JSON-encoded string (OpenAI-style servers proxied through Ollama).
    /// </summary>
    private static Dictionary<string, object?> ParseArguments(JsonNode? node)
    {
        var empty = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (node is null)
        {
            return empty;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var raw))
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return empty;
            }

            try
            {
                node = JsonNode.Parse(raw);
            }
            catch (JsonException)
            {
                return empty;
            }
        }

        if (node is not JsonObject obj)
        {
            return empty;
        }

        foreach (var (key, child) in obj)
        {
            empty[key] = Unwrap(child);
        }

        return empty;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Argument values come from a model and must never crash the caller.")]
    private static object? Unwrap(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        try
        {
            return node is JsonValue v
                ? v.TryGetValue<string>(out var s) ? s
                : v.TryGetValue<bool>(out var b) ? b
                : v.TryGetValue<double>(out var d) ? d
                : node.ToJsonString()
                : node.ToJsonString();
        }
        catch (Exception)
        {
            return node.ToJsonString();
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new HttpRequestException(
            $"Ollama request failed with {(int)response.StatusCode} {response.ReasonPhrase}: {body}",
            inner: null,
            statusCode: response.StatusCode);
    }
}
