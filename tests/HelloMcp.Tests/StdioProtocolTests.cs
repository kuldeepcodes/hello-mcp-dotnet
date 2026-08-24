using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace HelloMcp.Tests;

/// <summary>
/// Drives the server with raw JSON-RPC over a pipe that stays open, and asserts the
/// single most important property of an stdio MCP server: <b>stdout carries nothing
/// but protocol messages</b>.
/// </summary>
/// <remarks>
/// One stray <c>Console.WriteLine</c>, or a console logger left on its default of
/// stdout, corrupts the stream and the client drops the connection — usually with no
/// useful error. This test exists so that regression cannot ship silently.
/// </remarks>
public sealed class StdioProtocolTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task Stdout_ContainsOnlyJsonRpc_AndDiagnosticsGoToStderr()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (command, arguments) = ResolveServerLaunch();

        var startInfo = new ProcessStartInfo(command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start '{command}'.");

        var stdoutLines = new List<string>();
        var stderr = new StringBuilder();

        var readStdout = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            {
                lock (stdoutLines)
                {
                    stdoutLines.Add(line);
                }
            }
        }, cancellationToken);

        var readStderr = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(cancellationToken) is { } line)
            {
                lock (stderr)
                {
                    stderr.AppendLine(line);
                }
            }
        }, cancellationToken);

        try
        {
            // The pipe is deliberately kept open between writes: a real client owns the
            // session for its lifetime, and closing stdin immediately would end it before
            // the server had a chance to reply.
            await SendAsync(process,
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"stdio-test","version":"1.0.0"}}}""",
                cancellationToken);

            await WaitForResponsesAsync(stdoutLines, count: 1, cancellationToken);

            await SendAsync(process, """{"jsonrpc":"2.0","method":"notifications/initialized"}""", cancellationToken);
            await SendAsync(process, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""", cancellationToken);

            await WaitForResponsesAsync(stdoutLines, count: 2, cancellationToken);

            await SendAsync(process,
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"say_hello","arguments":{"name":"CI"}}}""",
                cancellationToken);

            await WaitForResponsesAsync(stdoutLines, count: 3, cancellationToken);
        }
        finally
        {
            process.StandardInput.Close();

            try
            {
                await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            catch (TimeoutException)
            {
                process.Kill(entireProcessTree: true);
            }

            await Task.WhenAll(readStdout, readStderr).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        string[] captured;
        lock (stdoutLines)
        {
            captured = [.. stdoutLines];
        }

        var diagnostics = stderr.ToString();

        Assert.True(captured.Length >= 3,
            $"Expected at least 3 protocol messages on stdout but saw {captured.Length}.\n" +
            $"stdout:\n{string.Join('\n', captured)}\nstderr:\n{diagnostics}");

        // The assertion that matters: nothing but JSON on stdout.
        foreach (var line in captured.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var isJson = true;
            try
            {
                using var _ = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                isJson = false;
            }

            Assert.True(isJson,
                $"stdout carried a non-JSON line, which corrupts the JSON-RPC stream: {line}");
        }

        var joined = string.Join('\n', captured);
        Assert.Contains("hello-mcp-server", joined, StringComparison.Ordinal);
        Assert.Contains("say_hello", joined, StringComparison.Ordinal);
        Assert.Contains("Hello, CI!", joined, StringComparison.Ordinal);

        // ...and the diagnostics really did go somewhere, just not to stdout.
        Assert.Contains("hello-mcp-server", diagnostics, StringComparison.Ordinal);
    }

    private static async Task SendAsync(Process process, string json, CancellationToken cancellationToken)
    {
        await process.StandardInput.WriteAsync((json + "\n").AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
    }

    /// <summary>Waits until at least <paramref name="count"/> lines have arrived on stdout.</summary>
    private static async Task WaitForResponsesAsync(List<string> lines, int count, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + Timeout;

        while (DateTime.UtcNow < deadline)
        {
            lock (lines)
            {
                if (lines.Count >= count)
                {
                    return;
                }
            }

            await Task.Delay(100, cancellationToken);
        }

        lock (lines)
        {
            throw new TimeoutException(
                $"Timed out waiting for {count} messages; got {lines.Count}: {string.Join(" | ", lines)}");
        }
    }

    private static (string Command, List<string> Arguments) ResolveServerLaunch()
    {
        var baseDir = AppContext.BaseDirectory;

        var dll = Path.Combine(baseDir, "hello-mcp-server.dll");
        if (File.Exists(dll))
        {
            return ("dotnet", ["exec", dll]);
        }

        var exeName = OperatingSystem.IsWindows() ? "hello-mcp-server.exe" : "hello-mcp-server";
        var exe = Path.Combine(baseDir, exeName);

        return File.Exists(exe)
            ? (exe, [])
            : throw new InvalidOperationException(
                $"Could not locate the server build output in '{baseDir}'.");
    }
}
