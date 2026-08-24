using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace HelloMcp.Chat.Llm;

/// <summary>
/// A minimal <see cref="IChatClient"/> for any OpenAI-compatible
/// <c>/chat/completions</c> endpoint — OpenAI itself, Azure OpenAI, GitHub Models,
/// LM Studio, vLLM and friends.
/// </summary>
/// <remarks>
/// Included so the sample is not locked to a local daemon. Native tool calling is used
/// when the endpoint supports it, which is the normal case for hosted models.
/// </remarks>
public sealed class OpenAiCompatibleChatClient : IChatClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly string _model;
    private readonly bool _ownsHttpClient;

    public OpenAiCompatibleChatClient(
        HttpClient httpClient, string model, string? apiKey, bool ownsHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        _http = httpClient;
        _model = model;
        _ownsHttpClient = ownsHttpClient;

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        Metadata = new ChatClientMetadata("openai-compatible", httpClient.BaseAddress, model);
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
            .PostAsJsonAsync("chat/completions", payload, JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        var body = await response.Content
            .ReadFromJsonAsync<JsonNode>(JsonOptions, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The endpoint returned an empty response body.");

        var choice = body["choices"]?[0];
        var contents = ExtractContents(choice?["message"]);
        if (contents.Count == 0)
        {
            contents.Add(new TextContent(string.Empty));
        }

        var result = new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = body["model"]?.GetValue<string>() ?? _model,
            ResponseId = body["id"]?.GetValue<string>(),
            FinishReason = choice?["finish_reason"]?.GetValue<string>() switch
            {
                "tool_calls" => ChatFinishReason.ToolCalls,
                "length" => ChatFinishReason.Length,
                "content_filter" => ChatFinishReason.ContentFilter,
                _ => ChatFinishReason.Stop,
            },
        };

        if (body["usage"] is { } usage)
        {
            result.Usage = new UsageDetails
            {
                InputTokenCount = usage["prompt_tokens"]?.GetValue<int>(),
                OutputTokenCount = usage["completion_tokens"]?.GetValue<int>(),
                TotalTokenCount = usage["total_tokens"]?.GetValue<int>(),
            };
        }

        return result;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Server-sent-event streaming adds real complexity (partial tool-call deltas) for
        // little benefit here, so fall back to a single non-streaming call.
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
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

    private Dictionary<string, object?> BuildRequest(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var request = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = options?.ModelId ?? _model,
            ["messages"] = messages.Select(ToOpenAiMessage).ToArray(),
            ["stream"] = stream,
            ["temperature"] = options?.Temperature ?? 0.1f,
            ["max_tokens"] = options?.MaxOutputTokens ?? 512,
        };

        if (options?.ResponseFormat is ChatResponseFormatJson)
        {
            request["response_format"] = new { type = "json_object" };
        }

        var functions = options?.Tools?.OfType<AIFunctionDeclaration>().ToArray() ?? [];
        if (functions.Length > 0)
        {
            request["tools"] = functions.Select(f => new
            {
                type = "function",
                function = new
                {
                    name = f.Name,
                    description = f.Description,
                    parameters = JsonSerializer.Deserialize<JsonNode>(f.JsonSchema, JsonOptions),
                },
            }).ToArray();
        }

        return request;
    }

    private static object ToOpenAiMessage(ChatMessage message)
    {
        var results = message.Contents.OfType<FunctionResultContent>().ToArray();
        if (results.Length > 0)
        {
            var first = results[0];
            return new
            {
                role = "tool",
                tool_call_id = first.CallId,
                content = first.Result?.ToString() ?? string.Empty,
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
                    id = c.CallId,
                    type = "function",
                    function = new
                    {
                        name = c.Name,
                        arguments = JsonSerializer.Serialize(c.Arguments, JsonOptions),
                    },
                }).ToArray(),
            };
        }

        return new
        {
            role = message.Role == ChatRole.System ? "system"
                 : message.Role == ChatRole.Assistant ? "assistant"
                 : "user",
            content = message.Text ?? string.Empty,
        };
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

        if (message["tool_calls"] is not JsonArray calls)
        {
            return contents;
        }

        foreach (var call in calls)
        {
            var fn = call?["function"];
            var name = fn?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
            var raw = fn?["arguments"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    if (JsonNode.Parse(raw) is JsonObject obj)
                    {
                        foreach (var (key, child) in obj)
                        {
                            arguments[key] = child?.ToJsonString().Trim('"');
                        }
                    }
                }
                catch (JsonException)
                {
                    // A malformed argument blob is a model error, not a crash.
                }
            }

            contents.Add(new FunctionCallContent(
                call?["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"), name, arguments));
        }

        return contents;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new HttpRequestException(
            $"Chat completion request failed with {(int)response.StatusCode} {response.ReasonPhrase}: {body}",
            inner: null,
            statusCode: response.StatusCode);
    }
}
