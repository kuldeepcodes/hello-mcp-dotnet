namespace HelloMcp.Chat;

/// <summary>Which LLM backend to talk to.</summary>
public enum LlmProviderKind
{
    /// <summary>Pick whichever provider is actually reachable, preferring a local Ollama.</summary>
    Auto,

    /// <summary>A local <see href="https://ollama.com">Ollama</see> daemon.</summary>
    Ollama,

    /// <summary>Any OpenAI-compatible <c>/v1/chat/completions</c> endpoint.</summary>
    OpenAiCompatible,

    /// <summary>No model at all; use the deterministic offline router.</summary>
    None,
}

/// <summary>How the app connects to the MCP server.</summary>
public enum McpConnectionKind
{
    /// <summary>Launch the server as a child process and speak stdio to it.</summary>
    Stdio,

    /// <summary>Connect to an already-running server over streamable HTTP.</summary>
    Http,
}

/// <summary>
/// Configuration for the chat client, bound from appsettings, <c>HELLOMCP_</c>
/// environment variables and command line arguments.
/// </summary>
public sealed class ChatSettings
{
    public const string SectionName = "Chat";

    /// <summary>Which LLM backend to use.</summary>
    public LlmProviderKind Provider { get; set; } = LlmProviderKind.Auto;

    /// <summary>Base address of the Ollama daemon.</summary>
    public string OllamaEndpoint { get; set; } = "http://localhost:11434";

    /// <summary>Model to use with Ollama. Any small instruct model works.</summary>
    public string OllamaModel { get; set; } = "phi3";

    /// <summary>Base address of an OpenAI-compatible API, without the <c>/chat/completions</c> suffix.</summary>
    public string OpenAiEndpoint { get; set; } = "https://api.openai.com/v1";

    /// <summary>Model id for the OpenAI-compatible endpoint.</summary>
    public string OpenAiModel { get; set; } = "gpt-4o-mini";

    /// <summary>
    /// API key for the OpenAI-compatible endpoint. Supply it through the
    /// <c>HELLOMCP_Chat__OpenAiApiKey</c> or <c>OPENAI_API_KEY</c> environment variable,
    /// never by committing it to configuration.
    /// </summary>
    public string? OpenAiApiKey { get; set; }

    /// <summary>How to reach the MCP server.</summary>
    public McpConnectionKind Connection { get; set; } = McpConnectionKind.Stdio;

    /// <summary>Command used to launch the server in stdio mode.</summary>
    public string ServerCommand { get; set; } = "dotnet";

    /// <summary>Arguments for <see cref="ServerCommand"/>. Empty means "resolve automatically".</summary>
    public IList<string> ServerArguments { get; } = [];

    /// <summary>MCP endpoint used when <see cref="Connection"/> is <see cref="McpConnectionKind.Http"/>.</summary>
    public string ServerHttpEndpoint { get; set; } = "http://localhost:5099";

    /// <summary>Sampling temperature. Low values keep tool selection stable.</summary>
    public float Temperature { get; set; } = 0.1f;

    /// <summary>Upper bound on generated tokens per reply.</summary>
    public int MaxOutputTokens { get; set; } = 512;

    /// <summary>How long to wait for the model before giving up. Small local models can be slow.</summary>
    public int RequestTimeoutSeconds { get; set; } = 180;

    /// <summary>
    /// Validates the bound configuration, returning an error message when invalid.
    /// </summary>
    public string? Validate()
    {
        if (!Uri.TryCreate(OllamaEndpoint, UriKind.Absolute, out _))
        {
            return $"OllamaEndpoint '{OllamaEndpoint}' is not a valid absolute URI.";
        }

        if (!Uri.TryCreate(OpenAiEndpoint, UriKind.Absolute, out _))
        {
            return $"OpenAiEndpoint '{OpenAiEndpoint}' is not a valid absolute URI.";
        }

        if (Connection == McpConnectionKind.Http &&
            !Uri.TryCreate(ServerHttpEndpoint, UriKind.Absolute, out _))
        {
            return $"ServerHttpEndpoint '{ServerHttpEndpoint}' is not a valid absolute URI.";
        }

        if (Temperature is < 0f or > 2f)
        {
            return $"Temperature must be between 0 and 2 but was {Temperature}.";
        }

        return MaxOutputTokens < 16
            ? $"MaxOutputTokens must be at least 16 but was {MaxOutputTokens}."
            : null;
    }
}
