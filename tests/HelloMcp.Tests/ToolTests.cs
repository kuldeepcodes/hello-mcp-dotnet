using HelloMcp.Server.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace HelloMcp.Tests;

/// <summary>
/// Unit tests for the tool implementations, independent of the MCP transport.
/// </summary>
public sealed class ToolTests
{
    private static GreetingTools CreateGreetingTools() =>
        new(NullLogger<GreetingTools>.Instance);

    private static UtilityTools CreateUtilityTools(TimeProvider? time = null) =>
        new(time ?? TimeProvider.System, NullLogger<UtilityTools>.Instance);

    [Fact]
    public void SayHello_DefaultsToEnglish()
    {
        var result = CreateGreetingTools().SayHello("Kuldeep");

        Assert.StartsWith("Hello, Kuldeep!", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fr", "Bonjour")]
    [InlineData("es", "Hola")]
    [InlineData("hi", "Namaste")]
    [InlineData("ja", "Konnichiwa")]
    public void SayHello_HonoursLanguage(string code, string expected)
    {
        var result = CreateGreetingTools().SayHello("Ada", code);

        Assert.StartsWith($"{expected}, Ada!", result, StringComparison.Ordinal);
    }

    [Fact]
    public void SayHello_LanguageCodeIsCaseInsensitive()
    {
        var result = CreateGreetingTools().SayHello("Ada", "FR");

        Assert.StartsWith("Bonjour, Ada!", result, StringComparison.Ordinal);
    }

    [Fact]
    public void SayHello_TrimsSurroundingWhitespace()
    {
        var result = CreateGreetingTools().SayHello("  Ada  ");

        Assert.StartsWith("Hello, Ada!", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void SayHello_RejectsEmptyName(string name)
    {
        var ex = Assert.Throws<McpException>(() => CreateGreetingTools().SayHello(name));

        Assert.Contains("required", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SayHello_RejectsOversizedName()
    {
        var ex = Assert.Throws<McpException>(
            () => CreateGreetingTools().SayHello(new string('a', 5000)));

        Assert.Contains("too long", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SayHello_RejectsUnknownLanguageWithGuidance()
    {
        var ex = Assert.Throws<McpException>(() => CreateGreetingTools().SayHello("Ada", "zz"));

        Assert.Contains("Unsupported language", ex.Message, StringComparison.Ordinal);
        // The message must tell the caller what it *can* use.
        Assert.Contains("fr", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Echo_ReturnsInputVerbatim()
    {
        const string message = "the quick brown fox";

        Assert.Equal(message, CreateGreetingTools().Echo(message));
    }

    [Fact]
    public void Echo_RejectsEmptyMessage() =>
        Assert.Throws<McpException>(() => CreateGreetingTools().Echo("  "));

    [Theory]
    [InlineData(2, 3, "5")]
    [InlineData(2.5, 4.25, "6.75")]
    [InlineData(-1.5, 1.5, "0")]
    [InlineData(0.1, 0.2, "0.3")]
    public void Add_FormatsResultInvariantly(double a, double b, string expected) =>
        Assert.Equal(expected, CreateUtilityTools().Add(a, b));

    [Fact]
    public void Add_RejectsNonFiniteResult() =>
        Assert.Throws<McpException>(() => CreateUtilityTools().Add(double.MaxValue, double.MaxValue));

    [Fact]
    public void GetServerTime_UsesInjectedClock()
    {
        var instant = new DateTimeOffset(2026, 3, 12, 9, 30, 0, TimeSpan.Zero);
        var fake = new FixedTimeProvider(instant);

        var result = CreateUtilityTools(fake).GetServerTime("UTC");

        Assert.Equal("UTC", result.TimeZone);
        Assert.Equal("+00:00", result.UtcOffset);
        Assert.StartsWith("2026-03-12T09:30:00", result.Utc, StringComparison.Ordinal);
    }

    [Fact]
    public void GetServerTime_AppliesOffsetForNamedZone()
    {
        var instant = new DateTimeOffset(2026, 3, 12, 9, 30, 0, TimeSpan.Zero);

        var result = CreateUtilityTools(new FixedTimeProvider(instant)).GetServerTime("Asia/Kolkata");

        Assert.Equal("+05:30", result.UtcOffset);
        Assert.StartsWith("2026-03-12T15:00:00", result.Local, StringComparison.Ordinal);
    }

    [Fact]
    public void GetServerTime_SuppliesHumanReadableLocalTime()
    {
        // This field exists so a small model never has to turn 15:00 into 3:00 PM itself,
        // a conversion phi3 was observed getting wrong on every attempt.
        var instant = new DateTimeOffset(2026, 3, 12, 9, 30, 0, TimeSpan.Zero);

        var result = CreateUtilityTools(new FixedTimeProvider(instant)).GetServerTime("Asia/Kolkata");

        Assert.Equal("Thursday, 12 March 2026 at 3:00 PM", result.Human);
    }

    [Fact]
    public void GetServerTime_RejectsUnknownZoneWithGuidance()
    {
        var ex = Assert.Throws<McpException>(
            () => CreateUtilityTools().GetServerTime("Mars/Olympus_Mons"));

        Assert.Contains("Unknown time zone", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UTC")]
    [InlineData("Asia/Kolkata")]          // IANA
    [InlineData("India Standard Time")]   // Windows
    public void ResolveTimeZone_AcceptsBothNamingSchemes(string id) =>
        Assert.NotNull(UtilityTools.ResolveTimeZone(id));

    [Fact]
    public void ResolveTimeZone_DefaultsToLocal() =>
        Assert.Equal(TimeZoneInfo.Local.Id, UtilityTools.ResolveTimeZone(null).Id);

    /// <summary>A deterministic clock so time-dependent assertions are stable.</summary>
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
