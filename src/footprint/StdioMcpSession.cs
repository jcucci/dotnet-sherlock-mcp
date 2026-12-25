using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Sherlock.MCP.Footprint;

public sealed class StdioMcpSession : IAsyncDisposable
{
    public const string ProtocolVersion = "2025-11-25";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Process _process;
    private readonly string _stateDirectory;
    private readonly StringBuilder _stderr = new();
    private readonly Task _stderrPump;
    private readonly List<string> _notifications = [];
    private int _nextId;
    private bool _disposed;

    private StdioMcpSession(
        Process process,
        string stateDirectory,
        Task stderrPump,
        string initializeRawResultJson,
        double startupToInitializeMs)
    {
        _process = process;
        _stateDirectory = stateDirectory;
        _stderrPump = stderrPump;
        InitializeRawResultJson = initializeRawResultJson;
        StartupToInitializeMs = startupToInitializeMs;
    }

    public string InitializeRawResultJson { get; }

    public double StartupToInitializeMs { get; }

    public IReadOnlyList<string> Notifications => _notifications;

    public static async Task<StdioMcpSession> StartAsync(
        string serverDllPath,
        IReadOnlyList<string>? serverArguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(serverDllPath))
            throw new FileNotFoundException($"Sherlock MCP server assembly not found at '{serverDllPath}'.", serverDllPath);

        var stateDir = Path.Combine(Path.GetTempPath(), "sherlock-footprint-state", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDir);

        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };

        startInfo.ArgumentList.Add(serverDllPath);
        if (serverArguments is not null)
        {
            foreach (var arg in serverArguments)
                startInfo.ArgumentList.Add(arg);
        }

        startInfo.Environment["SHERLOCK_STATE_DIR"] = stateDir;
        startInfo.Environment["SHERLOCK_SOURCE_FETCH"] = "off";
        startInfo.Environment["SHERLOCK_PROJECT_EVALUATION"] = "off";

        var process = new Process { StartInfo = startInfo };
        var stderr = new StringBuilder();
        var stopwatch = Stopwatch.StartNew();

        if (!process.Start())
            throw new InvalidOperationException("Failed to start Sherlock.MCP.Server process.");

        var stderrPump = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    lock (stderr)
                    {
                        if (stderr.Length < 16_384)
                            stderr.AppendLine(line);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }, CancellationToken.None);

        var session = new StdioMcpSession(process, stateDir, stderrPump, string.Empty, 0);
        try
        {
            var initParams = new
            {
                protocolVersion = ProtocolVersion,
                capabilities = new { },
                clientInfo = new { name = "sherlock-footprint-harness", version = "1.0.0" }
            };

            var (initRawJson, _) = await session.SendRequestCoreAsync("initialize", initParams, stderr, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            await session.SendNotificationAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);

            return new StdioMcpSession(process, stateDir, stderrPump, initRawJson, stopwatch.Elapsed.TotalMilliseconds)
            {
                _nextId = session._nextId
            };
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<string> ListToolsRawAsync(CancellationToken cancellationToken = default)
    {
        var (raw, _) = await SendRequestCoreAsync("tools/list", new { }, _stderr, cancellationToken).ConfigureAwait(false);
        return raw;
    }

    public async Task<string> ListPromptsRawAsync(CancellationToken cancellationToken = default)
    {
        var (raw, _) = await SendRequestCoreAsync("prompts/list", new { }, _stderr, cancellationToken).ConfigureAwait(false);
        return raw;
    }

    public async Task<string> ListResourceTemplatesRawAsync(CancellationToken cancellationToken = default)
    {
        var (raw, _) = await SendRequestCoreAsync("resources/templates/list", new { }, _stderr, cancellationToken).ConfigureAwait(false);
        return raw;
    }

    public async Task<RawToolCallResult> CallToolAsync(
        string name,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
    {
        var notificationsBefore = _notifications.Count;
        var stopwatch = Stopwatch.StartNew();
        var (raw, _) = await SendRequestCoreAsync(
            "tools/call",
            new { name, arguments },
            _stderr,
            cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var isError = root.TryGetProperty("isError", out var isErrorProp) && isErrorProp.ValueKind == JsonValueKind.True;

        var textBuilder = new StringBuilder();
        var resourceLinks = 0;
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                if (type == "text" && block.TryGetProperty("text", out var textProp))
                    textBuilder.Append(textProp.GetString());
                else if (type == "resource_link")
                    resourceLinks++;
            }
        }

        string? structuredJson = root.TryGetProperty("structuredContent", out var structuredProp)
            && structuredProp.ValueKind != JsonValueKind.Null
            && structuredProp.ValueKind != JsonValueKind.Undefined
            ? structuredProp.GetRawText()
            : null;

        var receivedNotifications = _notifications.Skip(notificationsBefore).ToArray();
        return new RawToolCallResult(
            RawResultJson: raw,
            TextContent: textBuilder.ToString(),
            StructuredContentJson: structuredJson,
            ResourceLinkCount: resourceLinks,
            IsError: isError,
            ElapsedMs: stopwatch.Elapsed.TotalMilliseconds,
            NotificationsDuringCall: receivedNotifications);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            _process.StandardInput.Close();
        }
        catch
        {
        }

        try
        {
            if (!_process.HasExited)
            {
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await _process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
        }
        catch
        {
        }

        try
        {
            await _stderrPump.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }

        _process.Dispose();

        try
        {
            if (Directory.Exists(_stateDirectory))
                Directory.Delete(_stateDirectory, recursive: true);
        }
        catch
        {
        }
    }

    private async Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        var payload = parameters is null
            ? JsonSerializer.Serialize(new { jsonrpc = "2.0", method }, SerializerOptions)
            : JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters }, SerializerOptions);

        await _process.StandardInput.WriteLineAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
        await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string RawResultJson, int Id)> SendRequestCoreAsync(
        string method,
        object? parameters,
        StringBuilder stderr,
        CancellationToken cancellationToken)
    {
        var id = ++_nextId;
        var request = JsonSerializer.Serialize(
            new { jsonrpc = "2.0", id, method, @params = parameters },
            SerializerOptions);

        await _process.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken).ConfigureAwait(false);
        await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);

        while (true)
        {
            var line = await _process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                string stderrText;
                lock (stderr) stderrText = stderr.ToString();
                throw new InvalidOperationException(
                    $"Sherlock.MCP.Server exited unexpectedly while awaiting response to '{method}' (id={id}). Stderr:\n{stderrText}");
            }

            if (string.IsNullOrWhiteSpace(line))
                continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (!root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number)
            {
                if (root.TryGetProperty("method", out var notifMethod) && notifMethod.GetString() is { } m)
                    _notifications.Add(m);
                continue;
            }

            if (idProp.GetInt32() != id)
                continue;

            if (root.TryGetProperty("error", out var errorProp))
                throw new InvalidOperationException($"JSON-RPC error from '{method}': {errorProp.GetRawText()}");

            if (!root.TryGetProperty("result", out var resultProp))
                throw new InvalidOperationException($"JSON-RPC response to '{method}' had no result: {line}");

            return (resultProp.GetRawText(), id);
        }
    }

    public sealed record RawToolCallResult(
        string RawResultJson,
        string TextContent,
        string? StructuredContentJson,
        int ResourceLinkCount,
        bool IsError,
        double ElapsedMs,
        IReadOnlyList<string> NotificationsDuringCall);
}
