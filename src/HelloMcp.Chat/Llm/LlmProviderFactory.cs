using HelloMcp.Chat.Agent;
using Microsoft.Extensions.AI;

namespace HelloMcp.Chat.Llm;

/// <summary>
/// The chat backend chosen for this session, with a human-readable explanation
/// of why it was chosen.
/// </summary>
/// <param name="Client">The chat client, or <see langword="null"/> when running offline.</param>
/// <param name="Strategy">How tools will be selected.</param>
/// <param name="Description">One line describing the provider and model.</param>
/// <param name="Notice">Optional explanation of a fallback, shown to the user.</param>
public sealed record LlmSelection(
    IChatClient? Client,
    ToolStrategy Strategy,
    string Description,
    string? Notice);

/// <summary>
/// Picks an LLM backend and works out how tool calling has to be done with it.
/// </summary>
public static class LlmProviderFactory
{
    /// <summary>
    /// Resolves a chat backend according to configuration, probing what is reachable.
    /// </summary>
    /// <remarks>
    /// The order matters: an explicitly configured provider is honoured, and
    /// <see cref="LlmProviderKind.Auto"/> prefers a local Ollama because it needs no key,
    /// then an OpenAI-compatible endpoint if a key is present, then offline.
    /// </remarks>
    public static async Task<LlmSelection> CreateAsync(
        ChatSettings settings,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(httpClientFactory);

        var apiKey = settings.OpenAiApiKey
            ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");

        switch (settings.Provider)
        {
            case LlmProviderKind.None:
                return Offline("Offline mode was requested explicitly.");

            case LlmProviderKind.OpenAiCompatible:
                return CreateOpenAi(settings, httpClientFactory, apiKey);

            case LlmProviderKind.Ollama:
                return await CreateOllamaAsync(settings, httpClientFactory, cancellationToken)
                    .ConfigureAwait(false);

            default:
                var ollama = await TryCreateOllamaAsync(settings, httpClientFactory, cancellationToken)
                    .ConfigureAwait(false);
                if (ollama is not null)
                {
                    return ollama;
                }

                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    return CreateOpenAi(settings, httpClientFactory, apiKey);
                }

                return Offline(
                    $"No LLM reachable: Ollama is not answering at {settings.OllamaEndpoint} and no "
                    + "API key is set. Falling back to deterministic keyword routing.");
        }
    }

    private static LlmSelection Offline(string notice) =>
        new(null, ToolStrategy.Offline, "offline (no model)", notice);

    private static LlmSelection CreateOpenAi(
        ChatSettings settings, IHttpClientFactory factory, string? apiKey)
    {
        var http = factory.CreateClient("openai");
        http.BaseAddress = new Uri(EnsureTrailingSlash(settings.OpenAiEndpoint));
        http.Timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds);

        var client = new OpenAiCompatibleChatClient(http, settings.OpenAiModel, apiKey);

        // Hosted models effectively always support native tool calling.
        return new LlmSelection(
            client,
            ToolStrategy.NativeToolCalling,
            $"OpenAI-compatible · {settings.OpenAiModel} · {settings.OpenAiEndpoint}",
            string.IsNullOrWhiteSpace(apiKey)
                ? "No API key was found; requests will fail unless the endpoint is unauthenticated."
                : null);
    }

    private static async Task<LlmSelection> CreateOllamaAsync(
        ChatSettings settings, IHttpClientFactory factory, CancellationToken cancellationToken)
    {
        var selection = await TryCreateOllamaAsync(settings, factory, cancellationToken)
            .ConfigureAwait(false);

        return selection ?? Offline(
            $"Ollama was requested but is not answering at {settings.OllamaEndpoint}. "
            + "Start it with `ollama serve`, or pull a model with "
            + $"`ollama pull {settings.OllamaModel}`.");
    }

    private static async Task<LlmSelection?> TryCreateOllamaAsync(
        ChatSettings settings, IHttpClientFactory factory, CancellationToken cancellationToken)
    {
        var http = factory.CreateClient("ollama");
        http.BaseAddress = new Uri(EnsureTrailingSlash(settings.OllamaEndpoint));
        http.Timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds);

        var models = await OllamaChatClient.ListModelsAsync(http, cancellationToken).ConfigureAwait(false);
        if (models.Count == 0)
        {
            return null;
        }

        // Accept "phi3" as a match for a pulled "phi3:latest".
        var model = models.FirstOrDefault(m =>
            m.Equals(settings.OllamaModel, StringComparison.OrdinalIgnoreCase) ||
            m.StartsWith(settings.OllamaModel + ":", StringComparison.OrdinalIgnoreCase))
            ?? models[0];

        var notice = model.Equals(settings.OllamaModel, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"Model '{settings.OllamaModel}' is not pulled; using '{model}' instead.";

        var supportsTools = await OllamaChatClient
            .SupportsToolsAsync(http, model, cancellationToken)
            .ConfigureAwait(false);

        var client = new OllamaChatClient(http, model);

        if (supportsTools)
        {
            return new LlmSelection(
                client,
                ToolStrategy.NativeToolCalling,
                $"Ollama · {model} · native tool calling",
                notice);
        }

        var toolNotice =
            $"'{model}' has no tool template, so Ollama rejects native tool calls. "
            + "Using prompt-based tool selection instead; pull a tool-capable model such as "
            + "`ollama pull qwen2.5:1.5b` for better accuracy.";

        return new LlmSelection(
            client,
            ToolStrategy.PromptPlanner,
            $"Ollama · {model} · prompt-based tool selection",
            notice is null ? toolNotice : $"{notice} {toolNotice}");
    }

    private static string EnsureTrailingSlash(string uri) =>
        uri.EndsWith('/') ? uri : uri + "/";
}
