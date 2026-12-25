using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Grading;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Drivers;

public sealed class OpenAiApiAgentDriver : IAgentDriver
{
    private const string DefaultBaseUrl = "https://api.openai.com/v1";

    public string Name => "openai";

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
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("OPENAI_API_KEY environment variable is required for --driver openai.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(options.EffectiveTimeout);

        await using var bridge = await McpToolBridge.CreateAsync(arm, options.ServerDllPath, workspace.RootDirectory, timeoutCts.Token).ConfigureAwait(false);
        using var http = new HttpClient { Timeout = options.EffectiveTimeout };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var baseUrl = string.IsNullOrWhiteSpace(options.ApiBaseUrl) ? DefaultBaseUrl : options.ApiBaseUrl.TrimEnd('/');
        var endpoint = $"{baseUrl}/chat/completions";

        var systemPrompt = BuildSystemPrompt(bridge.ServerInstructions);
        var messages = new List<object>
        {
            new { role = "system", content = systemPrompt },
            new { role = "user", content = workspace.RenderPrompt(task.PromptTemplate) }
        };

        var toolCalls = new List<ToolCallRecord>();
        var loadedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastFailedTool = (string?)null;
        var seq = 0;

        long uncachedInput = 0;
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
                var tools = bridge.GetAvailableTools()
                    .Select(spec => new
                    {
                        type = "function",
                        function = new
                        {
                            name = spec.Name,
                            description = spec.Description,
                            parameters = spec.InputSchema
                        }
                    })
                    .ToArray();

                var requestBody = new
                {
                    model = options.Model,
                    temperature = 0,
                    tools,
                    messages
                };

                var jsonPayload = JsonSerializer.Serialize(requestBody);
                using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                using var response = await http.PostAsync(endpoint, content, timeoutCts.Token).ConfigureAwait(false);
                var responseText = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    executionError = $"OpenAI API HTTP {(int)response.StatusCode}: {responseText}";
                    break;
                }

                using var doc = JsonDocument.Parse(responseText);
                var root = doc.RootElement;

                if (root.TryGetProperty("usage", out var usage))
                {
                    var promptTokens = ReadInt64(usage, "prompt_tokens");
                    var cached = usage.TryGetProperty("prompt_tokens_details", out var details)
                        ? ReadInt64(details, "cached_tokens")
                        : 0;
                    uncachedInput += Math.Max(0, promptTokens - cached);
                    cacheRead += cached;
                    outputTokens += ReadInt64(usage, "completion_tokens");
                }

                var message = root.GetProperty("choices")[0].GetProperty("message");
                if (message.TryGetProperty("content", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                {
                    var txt = textProp.GetString();
                    if (!string.IsNullOrWhiteSpace(txt))
                        finalAnswer = txt;
                }

                if (!message.TryGetProperty("tool_calls", out var callsProp)
                    || callsProp.ValueKind != JsonValueKind.Array
                    || callsProp.GetArrayLength() == 0)
                {
                    break;
                }

                messages.Add(message.Clone());

                foreach (var tc in callsProp.EnumerateArray())
                {
                    var callId = tc.GetProperty("id").GetString() ?? string.Empty;
                    var fn = tc.GetProperty("function");
                    var toolName = fn.GetProperty("name").GetString() ?? string.Empty;
                    var argsStr = fn.TryGetProperty("arguments", out var ap) ? ap.GetString() ?? "{}" : "{}";

                    using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsStr) ? "{}" : argsStr);
                    var argsElem = argsDoc.RootElement;

                    if (toolName.Equals("load_tools", StringComparison.OrdinalIgnoreCase))
                        CaptureLoadedGroups(argsElem, loadedGroups);

                    var (toolOutput, isError, wasMcp, elapsedMs) = await bridge.InvokeAsync(toolName, argsElem, timeoutCts.Token).ConfigureAwait(false);
                    var metrics = options.TokenCounter.Measure(toolOutput);
                    var isRetry = string.Equals(lastFailedTool, toolName, StringComparison.OrdinalIgnoreCase);

                    toolCalls.Add(new ToolCallRecord(
                        Sequence: ++seq,
                        ToolName: toolName,
                        ArgumentsSummary: argsStr.Length > 160 ? argsStr[..160] + "..." : argsStr,
                        WasMcpTool: wasMcp,
                        IsError: isError,
                        IsRetry: isRetry,
                        ResponseChars: toolOutput.Length,
                        ResponseCl100kTokens: metrics.Cl100kTokens,
                        ResponseO200kTokens: metrics.O200kTokens,
                        ElapsedMs: Math.Round(elapsedMs, 1)));

                    lastFailedTool = isError ? toolName : null;
                    messages.Add(new
                    {
                        role = "tool",
                        tool_call_id = callId,
                        content = toolOutput
                    });
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || timeoutCts.IsCancellationRequested)
        {
            executionError = ex.Message;
        }

        sw.Stop();

        var grading = RubricGrader.Grade(task, finalAnswer);
        var (upfrontCl100k, upfrontO200k) = options.UpfrontSchemaFor(arm);
        var effectiveInput = options.Pricing.EffectiveBilledInputTokens(uncachedInput, cacheWriteTokens: 0, cacheRead);
        var cost = options.Pricing.EstimateCostUsd(uncachedInput, cacheWriteTokens: 0, cacheRead, outputTokens);

        var tokens = new TokenUsageBreakdown(
            UncachedInputTokens: uncachedInput,
            CacheCreationInputTokens: 0,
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
