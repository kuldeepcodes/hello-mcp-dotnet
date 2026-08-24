using System.Text.Json;
using System.Text.Json.Nodes;

namespace HelloMcp.Chat.Agent;

/// <summary>
/// Pulls a JSON object out of free-form model output.
/// </summary>
/// <remarks>
/// Small instruct models rarely honour "reply with JSON only". They wrap the object in
/// markdown fences, prefix it with prose, or append an explanation. Rather than fail the
/// turn, we locate the first balanced <c>{...}</c> block and parse that.
/// </remarks>
public static class JsonExtractor
{
    /// <summary>
    /// Attempts to extract and parse the first JSON object in <paramref name="text"/>.
    /// </summary>
    public static bool TryExtractObject(string? text, out JsonObject? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var candidate = StripCodeFences(text);

        // Fast path: the whole payload is already an object.
        if (TryParse(candidate, out result))
        {
            return true;
        }

        // Otherwise scan for the first balanced object, ignoring braces inside strings.
        var start = candidate.IndexOf('{', StringComparison.Ordinal);
        while (start >= 0)
        {
            var depth = 0;
            var inString = false;
            var escaped = false;

            for (var i = start; i < candidate.Length; i++)
            {
                var c = candidate[i];

                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\' && inString)
                {
                    escaped = true;
                    continue;
                }

                if (c == '"')
                {
                    inString = !inString;
                    continue;
                }

                if (inString)
                {
                    continue;
                }

                if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth != 0)
                    {
                        continue;
                    }

                    if (TryParse(candidate[start..(i + 1)], out result))
                    {
                        return true;
                    }

                    break;
                }
            }

            start = candidate.IndexOf('{', start + 1);
        }

        return false;
    }

    private static bool TryParse(string text, out JsonObject? result)
    {
        result = null;
        try
        {
            result = JsonNode.Parse(text) as JsonObject;
            return result is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Removes a surrounding markdown code fence, with or without a language tag.</summary>
    private static string StripCodeFences(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewline = trimmed.IndexOf('\n', StringComparison.Ordinal);
        if (firstNewline < 0)
        {
            return trimmed;
        }

        var body = trimmed[(firstNewline + 1)..];
        var closing = body.LastIndexOf("```", StringComparison.Ordinal);
        return (closing >= 0 ? body[..closing] : body).Trim();
    }
}
