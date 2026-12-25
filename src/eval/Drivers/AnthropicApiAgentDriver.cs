using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Grading;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Drivers;

public sealed class AnthropicApiAgentDriver : IAgentDriver
{
    private const string DefaultApiUrl = "https://api.anthropic.com/v1/messages";
    private const string AnthropicVersion = "2023-06-01";

    public string Name => "anthropic";

    public bool IsLiveLlm => true;

    public string BaselineToolsetNote =>
        "Sandboxed local workspace tools (list_files, read_file, grep_files, run_shell); no web access, no ilspycmd, no MCP servers.";

    public async Task<EvalRunResult> RunAsync(
        EvalTaskDefinition task,
        EvalWorkspace workspace,
        EvalArm arm,
        int runIndex,
        EvalDriverOptions options,
        CancellationToken cancellationToken)
    {
        var apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("ANTHROPIC_API_KEY environment variable is required for --driver anthropic.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(options.EffectiveTimeout);

        await using var bridge = await McpToolBridge.CreateAsync(arm, options.ServerDllPath, workspace.RootDirectory, timeoutCts.Token).ConfigureAwait(false);
        using var http = new HttpClient { Timeout = options.EffectiveTimeout };
        http.DefaultRequestHeaders.Add("x-api-key", apiKey);
        http.DefaultRequestHeaders.Add("anthropic-version", AnthropicVersion);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var endpoint = string.IsNullOrWhiteSpace(options.ApiBaseUrl)
            ? DefaultApiUrl
            : options.ApiBaseUrl.TrimEnd('/') + "/v1/messages";

        var systemPrompt = BuildSystemPrompt(bridge.ServerInstructions);
        var messages = new List<object>
        {
            new { role = "user", content = workspace.RenderPrompt(task.PromptTemplate) }
        };

        var toolCalls = new List<ToolCallRecord>();
        var loadedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastFailedTool = (string?)null;
        var seq = 0;

        long uncachedInput = 0;
        long cacheCreate = 0;
        long cacheRead = 0;
        long outputTokens = 0;
        var turns = 0;
        var finalAnswer = string.Empty;
        string? executionError = null;

        var sw = Stopwatch.StartNew();

        try
        {
            while (turns < options.MaxTurns)
            {
                turns++;
                var tools = BuildAnthropicTools(bridge.GetAvailableTools());
                var requestBody = new
                {
                    model = options.Model,
                    max_tokens = 4096,
                    temperature = 0,
                    system = new object[]
                    {
                        new { type = "text", text = systemPrompt, cache_control = new { type = "ephemeral" } }
                    },
                    tools,
                    messages
                };

                var jsonPayload = JsonSerializer.Serialize(requestBody);
                using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                using var response = await http.PostAsync(endpoint, content, timeoutCts.Token).ConfigureAwait(false);
                var responseText = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    executionError = $"Anthropic API HTTP {(int)response.StatusCode}: {responseText}";
                    break;
                }

                using var doc = JsonDocument.Parse(responseText);
                var root = doc.RootElement;

                if (root.TryGetProperty("usage", out var usage))
                {
                    uncachedInput += ReadInt64(usage, "input_tokens");
                    cacheCreate += ReadInt64(usage, "cache_creation_input_tokens");
                    cacheRead += ReadInt64(usage, "cache_read_input_tokens");
                    outputTokens += ReadInt64(usage, "output_tokens");
                }

                var contentBlocks = root.GetProperty("content");
                messages.Add(new { role = "assistant", content = contentBlocks.Clone() });

                var toolUses = new List<(string Id, string Name, JsonElement Input)>();
                foreach (var block in contentBlocks.EnumerateArray())
                {
                    var blockType = block.GetProperty("type").GetString();
                    if (blockType == "text")
                    {
                        var text = block.GetProperty("text").GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                            finalAnswer = text;
                    }
                    else if (blockType == "tool_use")
                    {
                        toolUses.Add((
                            block.GetProperty("id").GetString() ?? string.Empty,
                            block.GetProperty("name").GetString() ?? string.Empty,
                            block.GetProperty("input").Clone()));
                    }
                }

                if (toolUses.Count == 0)
                    break;

                var toolResultBlocks = new List<object>(toolUses.Count);
                foreach (var (id, toolName, input) in toolUses)
                {
                    if (toolName.Equals("load_tools", StringComparison.OrdinalIgnoreCase))
                        CaptureLoadedGroups(input, loadedGroups);

                    var (toolOutput, isError, wasMcp, elapsedMs) = await bridge.InvokeAsync(toolName, input, timeoutCts.Token).ConfigureAwait(false);
                    var metrics = options.TokenCounter.Measure(toolOutput);
                    var isRetry = string.Equals(lastFailedTool, toolName, StringComparison.OrdinalIgnoreCase);
                    var argsRaw = input.GetRawText();

                    toolCalls.Add(new ToolCallRecord(
                        Sequence: ++seq,
                        ToolName: toolName,
                        ArgumentsSummary: argsRaw.Length > 160 ? argsRaw[..160] + "..." : argsRaw,
                        WasMcpTool: wasMcp,
                        IsError: isError,
                        IsRetry: isRetry,
                        ResponseChars: toolOutput.Length,
                        ResponseCl100kTokens: metrics.Cl100kTokens,
                        ResponseO200kTokens: metrics.O200kTokens,
                        ElapsedMs: Math.Round(elapsedMs, 1)));

                    lastFailedTool = isError ? toolName : null;
                    toolResultBlocks.Add(new
                    {
                        type = "tool_result",
                        tool_use_id = id,
                        content = toolOutput,
                        is_error = isError
                    });
                }

                messages.Add(new { role = "user", content = toolResultBlocks });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || timeoutCts.IsCancellationRequested)
        {
            executionError = ex.Message;
        }

        sw.Stop();

        var grading = RubricGrader.Grade(task, finalAnswer);
        var (upfrontCl100k, upfrontO200k) = options.UpfrontSchemaFor(arm);
        var effectiveInput = options.Pricing.EffectiveBilledInputTokens(uncachedInput, cacheCreate, cacheRead);
        var cost = options.Pricing.EstimateCostUsd(uncachedInput, cacheCreate, cacheRead, outputTokens);

        var tokens = new TokenUsageBreakdown(
            UncachedInputTokens: uncachedInput,
            CacheCreationInputTokens: cacheCreate,
            CacheReadInputTokens: cacheRead,
            OutputTokens: outputTokens,
            UpfrontSchemaCl100kTokens: upfrontCl100k,
            UpfrontSchemaO200kTokens: upfrontO200k,
            EffectiveBilledInputTokens: Math.Round(effectiveInput, 1),
            EstimatedCostUsd: Math.Round(cost, 6),
            UsageIsMeasuredFromLlm: true,
            ToolPayloadCl100kTokens: toolCalls.Sum(t => (long)t.ResponseCl100kTokens),
            ToolPayloadO200kTokens: toolCalls.Sum(t => (long)t.ResponseO200kTokens));

        return new EvalRunResult(
            TaskId: task.Id,
            Category: task.Category,
            Arm: arm,
            RunIndex: runIndex,
            Driver: Name,
            Model: options.Model,
            CompletedSuccessfully: executionError is null,
            ExecutionError: executionError,
            Grading: grading,
            Tokens: tokens,
            Turns: turns,
            ToolCallCount: toolCalls.Count,
            FailedToolCallCount: toolCalls.Count(t => t.IsError),
            RetriedToolCallCount: toolCalls.Count(t => t.IsRetry),
            LoadToolsCallCount: toolCalls.Count(t => t.ToolName.Equals("load_tools", StringComparison.OrdinalIgnoreCase)),
            InvokeToolCallCount: toolCalls.Count(t => t.ToolName.Equals("invoke_tool", StringComparison.OrdinalIgnoreCase)),
            LoadedGroups: loadedGroups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToArray(),
            WallClockMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            ToolCalls: toolCalls,
            RawFinalAnswer: finalAnswer);
    }

    private static string BuildSystemPrompt(string? serverInstructions)
    {
        const string basePrompt =
            "You are a .NET engineering assistant under evaluation. Use the available tools to verify facts accurately before answering. "
            + "Never guess or fabricate API signatures, overloads, or implementation details. Return your final answer strictly in the requested JSON format.";

        return string.IsNullOrWhiteSpace(serverInstructions)
            ? basePrompt
            : $"{basePrompt}\n\n{serverInstructions}";
    }

    private static object[] BuildAnthropicTools(IReadOnlyList<UnifiedToolSpec> specs)
    {
        var result = new object[specs.Count];
        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            if (i == specs.Count - 1)
            {
                result[i] = new
                {
                    name = spec.Name,
                    description = spec.Description,
                    input_schema = spec.InputSchema,
                    cache_control = new { type = "ephemeral" }
                };
            }
            else
            {
                result[i] = new
                {
                    name = spec.Name,
                    description = spec.Description,
                    input_schema = spec.InputSchema
                };
            }
        }

        return result;
    }

    private static void CaptureLoadedGroups(JsonElement input, HashSet<string> loadedGroups)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return;

        if (input.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(g.GetString()))
            loadedGroups.Add(g.GetString()!);

        if (input.TryGetProperty("groups", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    loadedGroups.Add(item.GetString()!);
            }
        }
    }

    private static long ReadInt64(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var prop) && prop.TryGetInt64(out var val) ? val : 0;
}
