using HelloMcp.Chat.Agent;

namespace HelloMcp.Tests;

/// <summary>
/// Tests for the JSON salvage logic that makes prompt-based tool selection survive
/// the untidy output of small local models.
/// </summary>
public sealed class JsonExtractorTests
{
    [Fact]
    public void ParsesPlainObject()
    {
        Assert.True(JsonExtractor.TryExtractObject("""{"tool":"say_hello"}""", out var obj));
        Assert.Equal("say_hello", obj!["tool"]!.GetValue<string>());
    }

    [Fact]
    public void ParsesObjectInsideMarkdownFence()
    {
        const string text = """
            ```json
            {"tool": "add", "arguments": {"a": 1, "b": 2}}
            ```
            """;

        Assert.True(JsonExtractor.TryExtractObject(text, out var obj));
        Assert.Equal("add", obj!["tool"]!.GetValue<string>());
    }

    [Fact]
    public void ParsesObjectSurroundedByProse()
    {
        const string text = "Sure! Here is the decision:\n{\"tool\": \"echo\"}\nHope that helps.";

        Assert.True(JsonExtractor.TryExtractObject(text, out var obj));
        Assert.Equal("echo", obj!["tool"]!.GetValue<string>());
    }

    [Fact]
    public void HandlesNestedObjects()
    {
        const string text = """{"tool":"add","arguments":{"a":{"x":1},"b":2}}""";

        Assert.True(JsonExtractor.TryExtractObject(text, out var obj));
        Assert.NotNull(obj!["arguments"]);
    }

    [Fact]
    public void IgnoresBracesInsideStrings()
    {
        const string text = """{"tool":"echo","arguments":{"message":"a } brace"}}""";

        Assert.True(JsonExtractor.TryExtractObject(text, out var obj));
        Assert.Equal("a } brace", obj!["arguments"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public void SkipsUnbalancedPrefixAndFindsRealObject()
    {
        const string text = """not json { broken  then {"tool":"echo"}""";

        Assert.True(JsonExtractor.TryExtractObject(text, out var obj));
        Assert.Equal("echo", obj!["tool"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no json at all")]
    [InlineData("[1,2,3]")]
    public void ReturnsFalseWhenThereIsNoObject(string? text)
    {
        Assert.False(JsonExtractor.TryExtractObject(text, out var obj));
        Assert.Null(obj);
    }
}
