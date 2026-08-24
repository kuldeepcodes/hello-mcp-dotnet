using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace HelloMcp.Server.Tools;

/// <summary>
/// Structured payload returned by <see cref="UtilityTools.GetServerTime"/>.
/// </summary>
/// <param name="Utc">Current time in UTC, ISO 8601.</param>
/// <param name="Local">Current time in the requested zone, ISO 8601.</param>
/// <param name="TimeZone">The resolved IANA or Windows time zone identifier.</param>
/// <param name="UtcOffset">Offset from UTC, formatted as +HH:mm.</param>
/// <param name="Human">
/// The local time already written out for a person to read.
/// <para>
/// Small language models are unreliable at converting anything. Given only an ISO
/// timestamp they routinely misreport the hour - phi3 read 15:34 and answered
/// "2:32 PM" on every attempt. Handing the model a finished sentence to copy removes
/// the opportunity to get it wrong.
/// </para>
/// </param>
public sealed record ServerTime(
    [property: JsonPropertyName("utc")] string Utc,
    [property: JsonPropertyName("local")] string Local,
    [property: JsonPropertyName("timeZone")] string TimeZone,
    [property: JsonPropertyName("utcOffset")] string UtcOffset,
    [property: JsonPropertyName("human")] string Human);

/// <summary>
/// Small deterministic tools that make the chat demo meaningful: an LLM cannot
/// know the server's clock, and it is unreliable at arithmetic, so both are
/// genuinely better answered by a tool call.
/// </summary>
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
        return GreetingTools.Invariant(sum);
    }

    /// <summary>
    /// Resolves a zone id, accepting both Windows and IANA names on any platform.
    /// </summary>
    public static TimeZoneInfo ResolveTimeZone(string? timeZone)
    {
        if (string.IsNullOrWhiteSpace(timeZone))
        {
            return TimeZoneInfo.Local;
        }

        var id = timeZone.Trim();

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // .NET 8+ can map between the Windows and IANA naming schemes, so try the other one
            // before giving up. This is what makes the tool behave the same on Windows and Linux.
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windowsId) &&
                TryFind(windowsId, out var byWindows))
            {
                return byWindows;
            }

            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var ianaId) &&
                TryFind(ianaId, out var byIana))
            {
                return byIana;
            }

            throw new McpException(
                $"Unknown time zone '{id}'. Use an IANA id such as 'Asia/Kolkata' or a Windows id " +
                "such as 'India Standard Time'.");
        }

        static bool TryFind(string id, out TimeZoneInfo zone)
        {
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                return true;
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                zone = TimeZoneInfo.Utc;
                return false;
            }
        }
    }

    private static string FormatOffset(TimeSpan offset) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{(offset < TimeSpan.Zero ? '-' : '+')}{Math.Abs(offset.Hours):00}:{Math.Abs(offset.Minutes):00}");
}
