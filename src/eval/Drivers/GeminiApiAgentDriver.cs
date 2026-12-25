using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Grading;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Drivers;

public sealed class GeminiApiAgentDriver : IAgentDriver
{
    private const string DefaultBaseUrl = "https://generativelanguage.googleapis.com/v1beta";

    public string Name => "gemini";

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
        var apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY")
            ?? Environment.GetEnvironmentVariable("GOOGLE_AI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("GEMINI_API_KEY (or GOOGLE_AI_API_KEY) environment variable is required for --driver gemini.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(options.EffectiveTimeout);

        await using var bridge = await McpToolBridge.CreateAsync(arm, options.ServerDllPath, workspace.RootDirectory, timeoutCts.Token).ConfigureAwait(false);
        using var http = new HttpClient { Timeout = options.EffectiveTimeout };
        http.DefaultRequestHeaders.Add("x-goog-api-key", apiKey);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var baseUrl = string.IsNullOrWhiteSpace(options.ApiBaseUrl) ? DefaultBaseUrl : options.ApiBaseUrl.TrimEnd('/');
        var modelPath = options.Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? options.Model
            : $"models/{options.Model}";
        var endpoint = $"{baseUrl}/{modelPath}:generateContent";

        var systemPrompt = BuildSystemPrompt(bridge.ServerInstructions);
        var contents = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = workspace.RenderPrompt(task.PromptTemplate) }
                }
            }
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
        var rawEvents = new List<string>();

        var sw = Stopwatch.StartNew();

        try
        {
            while (turns < options.MaxTurns)
            {
                turns++;
                var functionDeclarations = BuildFunctionDeclarations(bridge.GetAvailableTools());
                var requestBody = new JsonObject
                {
                    ["systemInstruction"] = new JsonObject
                    {
                        ["parts"] = new JsonArray
                        {
                            new JsonObject { ["text"] = systemPrompt }
                        }
                    },
                    ["contents"] = contents.DeepClone(),
                    ["tools"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["functionDeclarations"] = functionDeclarations
                        }
                    },
                    ["generationConfig"] = new JsonObject
                    {
                        ["temperature"] = 0
                    }
                };

                var responseText = await PostWithRetryAsync(http, endpoint, requestBody.ToJsonString(), timeoutCts.Token).ConfigureAwait(false);
                rawEvents.Add(responseText);

                using var doc = JsonDocument.Parse(responseText);
                var root = doc.RootElement;

                if (root.TryGetProperty("error", out var errorProp))
                {
                    executionError = $"Gemini API error: {errorProp.GetRawText()}";
                    break;
                }

                if (root.TryGetProperty("usageMetadata", out var usage))
                {
                    var promptTokens = ReadInt64(usage, "promptTokenCount");
                    var cached = ReadInt64(usage, "cachedContentTokenCount");
                    var candidatesTokens = ReadInt64(usage, "candidatesTokenCount");
                    var thoughtsTokens = ReadInt64(usage, "thoughtsTokenCount");
                    uncachedInput += Math.Max(0, promptTokens - cached);
                    cacheRead += cached;
                    outputTokens += candidatesTokens + thoughtsTokens;
                }

                if (!root.TryGetProperty("candidates", out var candidates)
                    || candidates.ValueKind != JsonValueKind.Array
                    || candidates.GetArrayLength() == 0)
                {
                    executionError = "Gemini API returned no candidates.";
                    break;
                }

                var candidate = candidates[0];
                if (!candidate.TryGetProperty("content", out var modelContent)
                    || !modelContent.TryGetProperty("parts", out var parts)
                    || parts.ValueKind != JsonValueKind.Array)
                {
                    break;
                }

                var modelNode = JsonNode.Parse(modelContent.GetRawText());
                if (modelNode is JsonObject modelObj)
                {
                    modelObj["role"] = "model";
                    contents.Add(modelObj);
                }

                var functionCalls = new List<(string Name, JsonElement Args)>();
                var textBuilder = new StringBuilder();

                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                    {
                        var isThought = part.TryGetProperty("thought", out var thoughtProp) && thoughtProp.ValueKind == JsonValueKind.True;
                        if (!isThought)
                            textBuilder.Append(textProp.GetString());
                    }

                    if (part.TryGetProperty("functionCall", out var callProp) && callProp.ValueKind == JsonValueKind.Object)
                    {
                        var fnName = callProp.GetProperty("name").GetString() ?? string.Empty;
                        JsonElement fnArgs;
                        if (callProp.TryGetProperty("args", out var argsProp))
                        {
                            fnArgs = argsProp.Clone();
                        }
                        else
                        {
                            using var emptyDoc = JsonDocument.Parse("{}");
                            fnArgs = emptyDoc.RootElement.Clone();
                        }

                        functionCalls.Add((fnName, fnArgs));
                    }
                }

                if (textBuilder.Length > 0)
                    finalAnswer = textBuilder.ToString();

                if (functionCalls.Count == 0)
                    break;

                var responseParts = new JsonArray();
                foreach (var (toolName, argsElem) in functionCalls)
                {
                    if (toolName.Equals("load_tools", StringComparison.OrdinalIgnoreCase))
                        CaptureLoadedGroups(argsElem, loadedGroups);

                    var (toolOutput, isError, wasMcp, elapsedMs) = await bridge.InvokeAsync(toolName, argsElem, timeoutCts.Token).ConfigureAwait(false);
                    var metrics = options.TokenCounter.Measure(toolOutput);
                    var isRetry = string.Equals(lastFailedTool, toolName, StringComparison.OrdinalIgnoreCase);
                    var argsRaw = argsElem.GetRawText();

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

                    responseParts.Add(new JsonObject
                    {
                        ["functionResponse"] = new JsonObject
                        {
                            ["name"] = toolName,
                            ["response"] = new JsonObject
                            {
                                ["isError"] = isError,
                                ["content"] = toolOutput
                            }
                        }
                    });
                }

                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = responseParts
                });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || timeoutCts.IsCancellationRequested)
        {
            executionError = ex.Message;
        }

        sw.Stop();

        if (!string.IsNullOrWhiteSpace(options.RawLogsDirectory) && rawEvents.Count > 0)
        {
            Directory.CreateDirectory(options.RawLogsDirectory);
            var logPath = Path.Combine(options.RawLogsDirectory, $"{task.Id}_{arm.ToWireName()}_run{runIndex}.jsonl");
            await File.WriteAllTextAsync(logPath, string.Join('\n', rawEvents), cancellationToken).ConfigureAwait(false);
        }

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

    internal static JsonArray BuildFunctionDeclarations(IReadOnlyList<UnifiedToolSpec> specs)
    {
        var declarations = new JsonArray();
        foreach (var spec in specs)
        {
            var sanitized = SanitizeSchema(spec.InputSchema);
            declarations.Add(new JsonObject
            {
                ["name"] = spec.Name,
                ["description"] = spec.Description,
                ["parameters"] = sanitized
            });
        }

        return declarations;
    }

    internal static JsonObject SanitizeSchema(JsonElement schema)
    {
        var result = new JsonObject();
        if (schema.ValueKind != JsonValueKind.Object)
        {
            result["type"] = "object";
            return result;
        }

        // Resolve type (handle nullable array like ["string", "null"]).
        if (schema.TryGetProperty("type", out var typeProp))
        {
            if (typeProp.ValueKind == JsonValueKind.String)
            {
                result["type"] = typeProp.GetString();
            }
            else if (typeProp.ValueKind == JsonValueKind.Array)
            {
                string? primaryType = null;
                var nullable = false;
                foreach (var t in typeProp.EnumerateArray())
                {
                    var s = t.GetString();
                    if (string.Equals(s, "null", StringComparison.OrdinalIgnoreCase))
                        nullable = true;
                    else
                        primaryType ??= s;
                }

                result["type"] = primaryType ?? "string";
                if (nullable)
                    result["nullable"] = true;
            }
        }
        else if (schema.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array)
        {
            var nullable = false;
            JsonElement? nonNull = null;
            foreach (var branch in anyOf.EnumerateArray())
            {
                if (branch.TryGetProperty("type", out var bt)
                    && bt.ValueKind == JsonValueKind.String
                    && string.Equals(bt.GetString(), "null", StringComparison.OrdinalIgnoreCase))
                {
                    nullable = true;
                }
                else
                {
                    nonNull ??= branch;
                }
            }

            result = nonNull.HasValue ? SanitizeSchema(nonNull.Value) : new JsonObject { ["type"] = "string" };
            if (nullable)
                result["nullable"] = true;
        }
        else
        {
            result["type"] = "object";
        }

        if (schema.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
            result["description"] = descProp.GetString();

        if (schema.TryGetProperty("enum", out var enumProp) && enumProp.ValueKind == JsonValueKind.Array)
        {
            var arr = new JsonArray();
            foreach (var item in enumProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    arr.Add(item.GetString());
            }

            if (arr.Count > 0)
                result["enum"] = arr;
        }

        if (schema.TryGetProperty("properties", out var propsProp) && propsProp.ValueKind == JsonValueKind.Object)
        {
            var propsObj = new JsonObject();
            foreach (var prop in propsProp.EnumerateObject())
                propsObj[prop.Name] = SanitizeSchema(prop.Value);

            result["properties"] = propsObj;
        }

        if (schema.TryGetProperty("required", out var reqProp) && reqProp.ValueKind == JsonValueKind.Array)
        {
            var reqArr = new JsonArray();
            foreach (var r in reqProp.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.String)
                    reqArr.Add(r.GetString());
            }

            if (reqArr.Count > 0)
                result["required"] = reqArr;
        }

        if (schema.TryGetProperty("items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Object)
            result["items"] = SanitizeSchema(itemsProp);

        // Gemini rejects object schemas with empty properties in some strict modes unless properties is omitted or present cleanly.
        if (string.Equals(result["type"]?.GetValue<string>(), "object", StringComparison.OrdinalIgnoreCase)
            && !result.ContainsKey("properties"))
        {
            result["properties"] = new JsonObject();
        }

        return result;
    }

    private static async Task<string> PostWithRetryAsync(
        HttpClient http,
        string endpoint,
        string jsonPayload,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(endpoint, content, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
                return body;

            var status = (int)response.StatusCode;
            if ((status == 429 || status >= 500) && attempt < 4)
            {
                var delaySeconds = Math.Pow(2, attempt);
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken).ConfigureAwait(false);
                continue;
            }

            throw new HttpRequestException($"Gemini API HTTP {status}: {body}");
        }

        throw new InvalidOperationException("Gemini API retry loop exited unexpectedly.");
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
