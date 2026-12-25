using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Grading;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Drivers;

public sealed class ClaudeCliAgentDriver : IAgentDriver
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    public string Name => "claude";

    public bool IsLiveLlm => true;

    public string BaselineToolsetNote =>
        "Claude Code built-in tools (Read, Glob, Grep, Bash); WebFetch/WebSearch disabled; --strict-mcp-config with empty mcpServers for baseline.";

    public async Task<EvalRunResult> RunAsync(
        EvalTaskDefinition task,
        EvalWorkspace workspace,
        EvalArm arm,
        int runIndex,
        EvalDriverOptions options,
        CancellationToken cancellationToken)
    {
        var prompt = workspace.RenderPrompt(task.PromptTemplate);
        var stateDir = Path.Combine(Path.GetTempPath(), "sherlock-eval-state", $"{task.Id}-{arm.ToWireName()}-{Guid.NewGuid():N}");
        var mcpConfigPath = Path.Combine(Path.GetTempPath(), $"sherlock-eval-mcp-{Guid.NewGuid():N}.json");
        Directory.CreateDirectory(stateDir);

        try
        {
            WriteMcpConfig(mcpConfigPath, arm, options.ServerDllPath, stateDir);

            var startInfo = new ProcessStartInfo
            {
                FileName = "claude",
                WorkingDirectory = workspace.RootDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };

            startInfo.ArgumentList.Add("-p");
            startInfo.ArgumentList.Add("--output-format");
            startInfo.ArgumentList.Add("stream-json");
            startInfo.ArgumentList.Add("--verbose");
            startInfo.ArgumentList.Add("--no-session-persistence");
            startInfo.ArgumentList.Add("--strict-mcp-config");
            startInfo.ArgumentList.Add("--mcp-config");
            startInfo.ArgumentList.Add(mcpConfigPath);
            startInfo.ArgumentList.Add("--permission-mode");
            startInfo.ArgumentList.Add("bypassPermissions");
            startInfo.ArgumentList.Add("--tools");
            startInfo.ArgumentList.Add("Read,Glob,Grep,Bash");
            startInfo.ArgumentList.Add("--disable-slash-commands");
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(options.Model);

            var sw = Stopwatch.StartNew();
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new InvalidOperationException("Failed to start 'claude' CLI process.");

            await process.StandardInput.WriteAsync(prompt.AsMemory(), cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(options.EffectiveTimeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(options.RawLogsDirectory))
            {
                Directory.CreateDirectory(options.RawLogsDirectory);
                var logPath = Path.Combine(options.RawLogsDirectory, $"{task.Id}_{arm.ToWireName()}_run{runIndex}.jsonl");
                await File.WriteAllTextAsync(logPath, stdout, cancellationToken).ConfigureAwait(false);
            }

            return ParseStreamJsonResult(
                task,
                arm,
                runIndex,
                options,
                stdout,
                stderr,
                process.ExitCode,
                sw.Elapsed.TotalMilliseconds);
        }
        finally
        {
            try
            {
                if (File.Exists(mcpConfigPath))
                    File.Delete(mcpConfigPath);
            }
            catch
            {
            }

            try
            {
                if (Directory.Exists(stateDir))
                    Directory.Delete(stateDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    internal static EvalRunResult ParseStreamJsonResult(
        EvalTaskDefinition task,
        EvalArm arm,
        int runIndex,
        EvalDriverOptions options,
        string streamJsonOutput,
        string stderr,
        int exitCode,
        double wallClockMs)
    {
        var toolCalls = new List<ToolCallRecord>();
        var pendingTools = new Dictionary<string, (int Sequence, string Name, string ArgsSummary, bool WasMcp)>(StringComparer.Ordinal);
        var loadedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastFailedTool = (string?)null;
        var seq = 0;

        long uncachedInput = 0;
        long cacheCreate = 0;
        long cacheRead = 0;
        long outputTokens = 0;
        double? reportedCostUsd = null;
        var numTurns = 0;
        var durationMs = wallClockMs;
        var finalAnswer = string.Empty;
        string? executionError = exitCode != 0 ? $"claude exited with code {exitCode}: {stderr.Trim()}" : null;

        foreach (var rawLine in streamJsonOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{'))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;

                if (type == "assistant"
                    && root.TryGetProperty("message", out var msg)
                    && msg.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var block in content.EnumerateArray())
                    {
                        var blockType = block.TryGetProperty("type", out var bt) ? bt.GetString() : null;
                        if (blockType == "tool_use")
                        {
                            var id = block.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? string.Empty : string.Empty;
                            var rawName = block.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? string.Empty : string.Empty;
                            var normalizedName = NormalizeToolName(rawName, out var wasMcp);
                            var inputText = block.TryGetProperty("input", out var inputProp) ? inputProp.GetRawText() : "{}";
                            var argsSummary = inputText.Length > 160 ? inputText[..160] + "..." : inputText;

                            if (normalizedName.Equals("load_tools", StringComparison.OrdinalIgnoreCase)
                                && block.TryGetProperty("input", out var ltInput))
                            {
                                CaptureLoadedGroups(ltInput, loadedGroups);
                            }

                            pendingTools[id] = (++seq, normalizedName, argsSummary, wasMcp);
                        }
                        else if (blockType == "text" && block.TryGetProperty("text", out var textProp))
                        {
                            var t = textProp.GetString();
                            if (!string.IsNullOrWhiteSpace(t))
                                finalAnswer = t;
                        }
                    }
                }
                else if (type == "user"
                    && root.TryGetProperty("message", out var umsg)
                    && umsg.TryGetProperty("content", out var ucontent)
                    && ucontent.ValueKind == JsonValueKind.Array)
                {
                    foreach (var block in ucontent.EnumerateArray())
                    {
                        var blockType = block.TryGetProperty("type", out var bt) ? bt.GetString() : null;
                        if (blockType != "tool_result")
                            continue;

                        var useId = block.TryGetProperty("tool_use_id", out var uid) ? uid.GetString() ?? string.Empty : string.Empty;
                        var isError = block.TryGetProperty("is_error", out var errProp) && errProp.ValueKind == JsonValueKind.True;
                        var resultText = ExtractToolResultText(block);
                        var metrics = options.TokenCounter.Measure(resultText);

                        if (pendingTools.Remove(useId, out var pending))
                        {
                            var isRetry = string.Equals(lastFailedTool, pending.Name, StringComparison.OrdinalIgnoreCase);
                            toolCalls.Add(new ToolCallRecord(
                                Sequence: pending.Sequence,
                                ToolName: pending.Name,
                                ArgumentsSummary: pending.ArgsSummary,
                                WasMcpTool: pending.WasMcp,
                                IsError: isError,
                                IsRetry: isRetry,
                                ResponseChars: resultText.Length,
                                ResponseCl100kTokens: metrics.Cl100kTokens,
                                ResponseO200kTokens: metrics.O200kTokens,
                                ElapsedMs: 0));
                            lastFailedTool = isError ? pending.Name : null;
                        }
                    }
                }
                else if (type == "result")
                {
                    if (root.TryGetProperty("result", out var resProp) && resProp.ValueKind == JsonValueKind.String)
                        finalAnswer = resProp.GetString() ?? finalAnswer;
                    if (root.TryGetProperty("num_turns", out var turnsProp) && turnsProp.TryGetInt32(out var turns))
                        numTurns = turns;
                    if (root.TryGetProperty("duration_ms", out var durProp) && durProp.TryGetDouble(out var dur))
                        durationMs = dur;
                    if (root.TryGetProperty("total_cost_usd", out var costProp) && costProp.TryGetDouble(out var cost))
                        reportedCostUsd = cost;
                    if (root.TryGetProperty("is_error", out var isErr) && isErr.ValueKind == JsonValueKind.True)
                        executionError ??= finalAnswer;

                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        uncachedInput = ReadInt64(usage, "input_tokens");
                        cacheCreate = ReadInt64(usage, "cache_creation_input_tokens");
                        cacheRead = ReadInt64(usage, "cache_read_input_tokens");
                        outputTokens = ReadInt64(usage, "output_tokens");
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        var grading = RubricGrader.Grade(task, finalAnswer);
        var (upfrontCl100k, upfrontO200k) = options.UpfrontSchemaFor(arm);
        var effectiveInput = options.Pricing.EffectiveBilledInputTokens(uncachedInput, cacheCreate, cacheRead);
        var estimatedCost = reportedCostUsd ?? options.Pricing.EstimateCostUsd(uncachedInput, cacheCreate, cacheRead, outputTokens);

        var tokens = new TokenUsageBreakdown(
            UncachedInputTokens: uncachedInput,
            CacheCreationInputTokens: cacheCreate,
            CacheReadInputTokens: cacheRead,
            OutputTokens: outputTokens,
            UpfrontSchemaCl100kTokens: upfrontCl100k,
            UpfrontSchemaO200kTokens: upfrontO200k,
            EffectiveBilledInputTokens: Math.Round(effectiveInput, 1),
            EstimatedCostUsd: Math.Round(estimatedCost, 6),
            UsageIsMeasuredFromLlm: true,
            ToolPayloadCl100kTokens: toolCalls.Sum(t => (long)t.ResponseCl100kTokens),
            ToolPayloadO200kTokens: toolCalls.Sum(t => (long)t.ResponseO200kTokens));

        return new EvalRunResult(
            TaskId: task.Id,
            Category: task.Category,
            Arm: arm,
            RunIndex: runIndex,
            Driver: "claude",
            Model: options.Model,
            CompletedSuccessfully: executionError is null,
            ExecutionError: executionError,
            Grading: grading,
            Tokens: tokens,
            Turns: numTurns,
            ToolCallCount: toolCalls.Count,
            FailedToolCallCount: toolCalls.Count(t => t.IsError),
            RetriedToolCallCount: toolCalls.Count(t => t.IsRetry),
            LoadToolsCallCount: toolCalls.Count(t => t.ToolName.Equals("load_tools", StringComparison.OrdinalIgnoreCase)),
            InvokeToolCallCount: toolCalls.Count(t => t.ToolName.Equals("invoke_tool", StringComparison.OrdinalIgnoreCase)),
            LoadedGroups: loadedGroups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToArray(),
            WallClockMs: Math.Round(durationMs, 1),
            ToolCalls: toolCalls,
            RawFinalAnswer: finalAnswer);
    }

    private static void WriteMcpConfig(string path, EvalArm arm, string serverDllPath, string stateDir)
    {
        object payload = arm switch
        {
            EvalArm.Baseline => new { mcpServers = new Dictionary<string, object>() },
            EvalArm.SherlockCore => new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["sherlock"] = new
                    {
                        command = "dotnet",
                        args = new[] { serverDllPath, "--profile", "core" },
                        env = new Dictionary<string, string>
                        {
                            ["SHERLOCK_STATE_DIR"] = stateDir,
                            ["SHERLOCK_SOURCE_FETCH"] = "off",
                            ["SHERLOCK_PROJECT_EVALUATION"] = "off"
                        }
                    }
                }
            },
            EvalArm.SherlockFull => new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["sherlock"] = new
                    {
                        command = "dotnet",
                        args = new[] { serverDllPath, "--profile", "full" },
                        env = new Dictionary<string, string>
                        {
                            ["SHERLOCK_STATE_DIR"] = stateDir,
                            ["SHERLOCK_SOURCE_FETCH"] = "off",
                            ["SHERLOCK_PROJECT_EVALUATION"] = "off"
                        }
                    }
                }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, null)
        };

        File.WriteAllText(path, JsonSerializer.Serialize(payload, IndentedJsonOptions));
    }

    private static string NormalizeToolName(string rawName, out bool wasMcp)
    {
        const string prefix = "mcp__sherlock__";
        if (rawName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            wasMcp = true;
            return rawName[prefix.Length..];
        }

        if (rawName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            wasMcp = true;
            var lastSep = rawName.LastIndexOf("__", StringComparison.Ordinal);
            return lastSep >= 0 ? rawName[(lastSep + 2)..] : rawName;
        }

        wasMcp = false;
        return rawName;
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

    private static string ExtractToolResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content))
            return string.Empty;

        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? string.Empty;

        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("text", out var t)
                    && t.ValueKind == JsonValueKind.String)
                {
                    sb.AppendLine(t.GetString());
                }
                else
                {
                    sb.AppendLine(item.GetRawText());
                }
            }

            return sb.ToString();
        }

        return content.GetRawText();
    }

    private static long ReadInt64(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var prop) && prop.TryGetInt64(out var val) ? val : 0;
}
