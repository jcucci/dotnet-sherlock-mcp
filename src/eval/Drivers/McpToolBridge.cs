using System.Diagnostics;
using System.Text.Json;
using Sherlock.MCP.Eval.Models;
using Sherlock.MCP.Footprint;

namespace Sherlock.MCP.Eval.Drivers;

public sealed record UnifiedToolSpec(
    string Name,
    string Description,
    JsonElement InputSchema,
    bool IsMcpTool);

public sealed class McpToolBridge : IAsyncDisposable
{
    private readonly StdioMcpSession? _mcpSession;
    private readonly WorkspaceToolExecutor _workspaceTools;
    private readonly List<UnifiedToolSpec> _mcpTools = [];
    private readonly HashSet<string> _mcpToolNames = new(StringComparer.Ordinal);

    private McpToolBridge(StdioMcpSession? mcpSession, WorkspaceToolExecutor workspaceTools, string? serverInstructions)
    {
        _mcpSession = mcpSession;
        _workspaceTools = workspaceTools;
        ServerInstructions = serverInstructions;
    }

    public string? ServerInstructions { get; }

    public static async Task<McpToolBridge> CreateAsync(
        EvalArm arm,
        string serverDllPath,
        string workspaceRoot,
        CancellationToken cancellationToken)
    {
        var workspaceTools = new WorkspaceToolExecutor(workspaceRoot);
        if (arm == EvalArm.Baseline)
            return new McpToolBridge(null, workspaceTools, null);

        var profile = arm == EvalArm.SherlockCore ? "core" : "full";
        var session = await StdioMcpSession.StartAsync(serverDllPath, ["--profile", profile], cancellationToken).ConfigureAwait(false);
        string? instructions = null;
        try
        {
            using var initDoc = JsonDocument.Parse(session.InitializeRawResultJson);
            if (initDoc.RootElement.TryGetProperty("instructions", out var instProp) && instProp.ValueKind == JsonValueKind.String)
                instructions = instProp.GetString();

            var bridge = new McpToolBridge(session, workspaceTools, instructions);
            await bridge.RefreshMcpToolsAsync(cancellationToken).ConfigureAwait(false);
            return bridge;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public IReadOnlyList<UnifiedToolSpec> GetAvailableTools()
    {
        var all = new List<UnifiedToolSpec>(WorkspaceToolExecutor.BuiltInToolSpecs.Count + _mcpTools.Count);
        foreach (var local in WorkspaceToolExecutor.BuiltInToolSpecs)
        {
            using var doc = JsonDocument.Parse(local.InputSchemaJson);
            all.Add(new UnifiedToolSpec(local.Name, local.Description, doc.RootElement.Clone(), IsMcpTool: false));
        }

        all.AddRange(_mcpTools);
        return all;
    }

    public async Task RefreshMcpToolsAsync(CancellationToken cancellationToken)
    {
        if (_mcpSession is null)
            return;

        var rawList = await _mcpSession.ListToolsRawAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(rawList);
        _mcpTools.Clear();
        _mcpToolNames.Clear();

        if (!doc.RootElement.TryGetProperty("tools", out var toolsProp) || toolsProp.ValueKind != JsonValueKind.Array)
            return;

        foreach (var tool in toolsProp.EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString() ?? string.Empty;
            var description = tool.TryGetProperty("description", out var descProp) ? descProp.GetString() ?? string.Empty : string.Empty;
            JsonElement schema;
            if (tool.TryGetProperty("inputSchema", out var schemaProp))
            {
                schema = schemaProp.Clone();
            }
            else
            {
                using var fallbackDoc = JsonDocument.Parse("""{"type":"object","properties":{}}""");
                schema = fallbackDoc.RootElement.Clone();
            }

            _mcpTools.Add(new UnifiedToolSpec(name, description, schema, IsMcpTool: true));
            _mcpToolNames.Add(name);
        }
    }

    public async Task<(string Output, bool IsError, bool WasMcp, double ElapsedMs)> InvokeAsync(
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        if (_mcpSession is not null && _mcpToolNames.Contains(toolName))
        {
            var dict = JsonElementToDictionary(arguments);
            var res = await _mcpSession.CallToolAsync(toolName, dict, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (toolName.Equals("load_tools", StringComparison.OrdinalIgnoreCase) && !res.IsError)
                await RefreshMcpToolsAsync(cancellationToken).ConfigureAwait(false);

            return (res.TextContent, res.IsError, true, sw.Elapsed.TotalMilliseconds);
        }

        var (output, isError) = await _workspaceTools.ExecuteAsync(toolName, arguments, cancellationToken).ConfigureAwait(false);
        sw.Stop();
        return (output, isError, false, sw.Elapsed.TotalMilliseconds);
    }

    public async ValueTask DisposeAsync()
    {
        if (_mcpSession is not null)
            await _mcpSession.DisposeAsync().ConfigureAwait(false);
    }

    private static Dictionary<string, object?> JsonElementToDictionary(JsonElement element)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
            return result;

        foreach (var prop in element.EnumerateObject())
            result[prop.Name] = ConvertValue(prop.Value);

        return result;
    }

    private static object? ConvertValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number when value.TryGetInt64(out var l) => l,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array => value.EnumerateArray().Select(ConvertValue).ToArray(),
        JsonValueKind.Object => JsonElementToDictionary(value),
        _ => value.GetRawText()
    };
}
