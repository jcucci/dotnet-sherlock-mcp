using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Grading;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Drivers;

public sealed class AntigravityCliAgentDriver : IAgentDriver
{
    public const string EvalMcpServerName = "sherlock_eval";

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    public string Name => "agy";

    public bool IsLiveLlm => true;

    public string BaselineToolsetNote =>
        "Antigravity CLI built-in workspace tools (read_file, list_dir, grep_search, run_command, etc.); MCP, web search, and browser tools denied via workspace PreToolUse hook for baseline.";

    public async Task<EvalRunResult> RunAsync(
        EvalTaskDefinition task,
        EvalWorkspace workspace,
        EvalArm arm,
        int runIndex,
        EvalDriverOptions options,
        CancellationToken cancellationToken)
    {
        var stateDir = Path.Combine(
            Path.GetTempPath(),
            "sherlock-eval-agy-state",
            $"{task.Id}-{arm.ToWireName()}-{Guid.NewGuid():N}");
        var agentsDir = Path.Combine(workspace.RootDirectory, ".agents");
        var agentsDirExisted = Directory.Exists(agentsDir);
        Directory.CreateDirectory(stateDir);

        try
        {
            WriteWorkspaceIsolationConfig(workspace.RootDirectory, arm, options.ServerDllPath, stateDir);

            var prompt = BuildPrompt(workspace.RenderPrompt(task.PromptTemplate), arm);
            var timeoutSeconds = Math.Max(30, (int)Math.Ceiling(options.EffectiveTimeout.TotalSeconds));

            var startInfo = new ProcessStartInfo
            {
                FileName = "agy",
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
            startInfo.ArgumentList.Add(prompt);
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(options.Model);
            startInfo.ArgumentList.Add("--output-format");
            startInfo.ArgumentList.Add("stream-json");
            startInfo.ArgumentList.Add("--no-server");
            startInfo.ArgumentList.Add("--dangerously-skip-permissions");
            startInfo.ArgumentList.Add("--disable-slash-commands");
            startInfo.ArgumentList.Add("--print-timeout");
            startInfo.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"{timeoutSeconds}s"));

            var sw = Stopwatch.StartNew();
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new InvalidOperationException("Failed to start 'agy' CLI process.");

            string stdout;
            string stderr;
            int exitCode;
            try
            {
                process.StandardInput.Close();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(options.EffectiveTimeout + TimeSpan.FromSeconds(15));

                var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    TryKillProcess(process);
                    await ObserveCanceledPipeReadsAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                    sw.Stop();
                    return CreateTimeoutResult(task, arm, runIndex, options, sw.Elapsed.TotalMilliseconds);
                }

                sw.Stop();
                stdout = await stdoutTask.ConfigureAwait(false);
                stderr = await stderrTask.ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            finally
            {
                TryKillProcess(process);
            }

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
                exitCode,
                sw.Elapsed.TotalMilliseconds);
        }
        finally
        {
            if (!agentsDirExisted)
            {
                TryDeleteDirectory(agentsDir);
            }
            else
            {
                TryDeleteFile(Path.Combine(agentsDir, "mcp_config.json"));
                TryDeleteFile(Path.Combine(agentsDir, "hooks.json"));
                TryDeleteFile(Path.Combine(agentsDir, "mcp-guard.sh"));
                TryDeleteFile(Path.Combine(agentsDir, "mcp-guard.ps1"));
            }

            TryDeleteDirectory(stateDir);
        }
    }

    internal static void WriteWorkspaceIsolationConfig(
        string workspaceRoot,
        EvalArm arm,
        string serverDllPath,
        string stateDir)
    {
        var agentsDir = Path.Combine(workspaceRoot, ".agents");
        Directory.CreateDirectory(agentsDir);

        var mcpConfigPath = Path.Combine(agentsDir, "mcp_config.json");
        if (arm != EvalArm.Baseline)
        {
            var profile = arm == EvalArm.SherlockCore ? "core" : "full";
            var mcpPayload = new
            {
                mcpServers = new Dictionary<string, object>
                {
                    [EvalMcpServerName] = new
                    {
                        command = "dotnet",
                        args = new[] { serverDllPath, "--profile", profile },
                        env = new Dictionary<string, string>
                        {
                            ["SHERLOCK_STATE_DIR"] = stateDir,
                            ["SHERLOCK_SOURCE_FETCH"] = "off",
                            ["SHERLOCK_PROJECT_EVALUATION"] = "off"
                        }
                    }
                }
            };
            File.WriteAllText(mcpConfigPath, JsonSerializer.Serialize(mcpPayload, IndentedJsonOptions));
        }
        else if (File.Exists(mcpConfigPath))
        {
            File.Delete(mcpConfigPath);
        }

        WritePreToolHooks(agentsDir, arm);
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
        var loadedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastFailedTool = (string?)null;
        var seq = 0;

        long uncachedInput = 0;
        long cacheRead = 0;
        long outputTokens = 0;
        var agentResponseTurns = 0;
        var reportedNumTurns = 0;
        var durationMs = wallClockMs;
        var finalAnswer = string.Empty;
        var sawResultUsage = false;
        var stepInputSum = 0L;
        var stepCacheReadSum = 0L;
        var stepOutputSum = 0L;
        string? executionError = exitCode != 0 ? $"agy exited with code {exitCode}: {stderr.Trim()}" : null;

        foreach (var rawLine in streamJsonOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{'))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var eventType = root.TryGetProperty("event", out var eventProp) ? eventProp.GetString() : null;

                if (string.Equals(eventType, "step_update", StringComparison.Ordinal)
                    && root.TryGetProperty("step_update", out var step)
                    && step.ValueKind == JsonValueKind.Object)
                {
                    var state = step.TryGetProperty("state", out var stateProp) ? stateProp.GetString() : null;
                    var stepType = step.TryGetProperty("step_type", out var stProp) ? stProp.GetString() : null;

                    if (string.Equals(stepType, "agent_response", StringComparison.Ordinal)
                        && string.Equals(state, "DONE", StringComparison.Ordinal))
                    {
                        agentResponseTurns++;
                        if (step.TryGetProperty("usage", out var stepUsage) && stepUsage.ValueKind == JsonValueKind.Object)
                        {
                            stepInputSum += ReadInt64(stepUsage, "input_tokens");
                            stepCacheReadSum += ReadInt64(stepUsage, "cache_read_tokens");
                            stepOutputSum += ReadInt64(stepUsage, "output_tokens");
                        }
                    }
                    else if (string.Equals(stepType, "tool", StringComparison.Ordinal)
                        && (string.Equals(state, "DONE", StringComparison.Ordinal)
                            || string.Equals(state, "ERROR", StringComparison.Ordinal)))
                    {
                        var rawToolName = step.TryGetProperty("tool_name", out var tnProp)
                            ? tnProp.GetString() ?? string.Empty
                            : string.Empty;
                        var hasToolInfo = step.TryGetProperty("tool_info", out var toolInfo)
                            && toolInfo.ValueKind == JsonValueKind.Object;

                        if (string.IsNullOrEmpty(rawToolName) && hasToolInfo && toolInfo.TryGetProperty("name", out var infoName))
                            rawToolName = infoName.GetString() ?? string.Empty;

                        var parameters = hasToolInfo && toolInfo.TryGetProperty("parameters", out var paramsProp)
                            ? paramsProp
                            : default;

                        var normalizedName = NormalizeToolInvocation(rawToolName, parameters, out var wasMcp, out var effectiveArgs);
                        var argsText = effectiveArgs.ValueKind != JsonValueKind.Undefined ? effectiveArgs.GetRawText() : "{}";
                        var argsSummary = argsText.Length > 160 ? argsText[..160] + "..." : argsText;

                        if (normalizedName.Equals("load_tools", StringComparison.OrdinalIgnoreCase)
                            && effectiveArgs.ValueKind == JsonValueKind.Object)
                        {
                            CaptureLoadedGroups(effectiveArgs, loadedGroups);
                        }

                        var isError = string.Equals(state, "ERROR", StringComparison.Ordinal)
                            || (hasToolInfo && toolInfo.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null && errProp.ValueKind != JsonValueKind.Undefined);

                        var resultText = ExtractToolOutput(hasToolInfo ? toolInfo : default);
                        var metrics = options.TokenCounter.Measure(resultText);
                        var elapsedMs = step.TryGetProperty("duration_seconds", out var durProp) && durProp.TryGetDouble(out var durSec)
                            ? Math.Round(durSec * 1000.0, 1)
                            : 0;

                        var isRetry = string.Equals(lastFailedTool, normalizedName, StringComparison.OrdinalIgnoreCase);
                        toolCalls.Add(new ToolCallRecord(
                            Sequence: ++seq,
                            ToolName: normalizedName,
                            ArgumentsSummary: argsSummary,
                            WasMcpTool: wasMcp,
                            IsError: isError,
                            IsRetry: isRetry,
                            ResponseChars: resultText.Length,
                            ResponseCl100kTokens: metrics.Cl100kTokens,
                            ResponseO200kTokens: metrics.O200kTokens,
                            ElapsedMs: elapsedMs));

                        lastFailedTool = isError ? normalizedName : null;
                    }
                }
                else if (string.Equals(eventType, "result", StringComparison.Ordinal)
                    && root.TryGetProperty("result", out var resultObj)
                    && resultObj.ValueKind == JsonValueKind.Object)
                {
                    if (resultObj.TryGetProperty("response", out var respProp) && respProp.ValueKind == JsonValueKind.String)
                        finalAnswer = respProp.GetString() ?? finalAnswer;
                    if (resultObj.TryGetProperty("num_turns", out var ntProp) && ntProp.TryGetInt32(out var nt))
                        reportedNumTurns = nt;
                    if (resultObj.TryGetProperty("duration_seconds", out var durProp) && durProp.TryGetDouble(out var durSec))
                        durationMs = durSec * 1000.0;

                    var status = resultObj.TryGetProperty("status", out var statusProp) ? statusProp.GetString() : null;
                    if (!string.IsNullOrEmpty(status) && !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                    {
                        var errMsg = resultObj.TryGetProperty("error", out var errProp) ? errProp.GetRawText() : finalAnswer;
                        executionError ??= $"agy finished with status '{status}': {errMsg}";
                    }

                    if (resultObj.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        sawResultUsage = true;
                        uncachedInput = ReadInt64(usage, "input_tokens");
                        cacheRead = ReadInt64(usage, "cache_read_tokens");
                        outputTokens = ReadInt64(usage, "output_tokens");
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        if (!sawResultUsage)
        {
            uncachedInput = stepInputSum;
            cacheRead = stepCacheReadSum;
            outputTokens = stepOutputSum;
        }

        var turns = agentResponseTurns > 0 ? agentResponseTurns : reportedNumTurns;
        var grading = RubricGrader.Grade(task, finalAnswer);
        var (upfrontCl100k, upfrontO200k) = options.UpfrontSchemaFor(arm);
        var effectiveInput = options.Pricing.EffectiveBilledInputTokens(uncachedInput, cacheWriteTokens: 0, cacheRead);
        var estimatedCost = options.Pricing.EstimateCostUsd(uncachedInput, cacheWriteTokens: 0, cacheRead, outputTokens);

        var tokens = new TokenUsageBreakdown(
            UncachedInputTokens: uncachedInput,
            CacheCreationInputTokens: 0,
            CacheReadInputTokens: cacheRead,
            OutputTokens: outputTokens,
            UpfrontSchemaCl100kTokens: upfrontCl100k,
            UpfrontSchemaO200kTokens: upfrontO200k,
            EffectiveBilledInputTokens: Math.Round(effectiveInput, 1),
            EstimatedCostUsd: Math.Round(estimatedCost, 6),
            UsageIsMeasuredFromLlm: sawResultUsage || agentResponseTurns > 0,
            ToolPayloadCl100kTokens: toolCalls.Sum(t => (long)t.ResponseCl100kTokens),
            ToolPayloadO200kTokens: toolCalls.Sum(t => (long)t.ResponseO200kTokens));

        return new EvalRunResult(
            TaskId: task.Id,
            Category: task.Category,
            Arm: arm,
            RunIndex: runIndex,
            Driver: "agy",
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
            WallClockMs: Math.Round(durationMs, 1),
            ToolCalls: toolCalls,
            RawFinalAnswer: finalAnswer);
    }

    internal static string BuildPrompt(string renderedTaskPrompt, EvalArm arm)
    {
        var rules = arm switch
        {
            EvalArm.Baseline =>
                "Evaluation harness rules (baseline arm): Do NOT call any MCP tools, web search, or browser tools (they are blocked for this arm). Use only local workspace file, grep, and command tools.",
            EvalArm.SherlockCore =>
                $"Evaluation harness rules (Sherlock core arm): For .NET assembly, type, member, IL, XML doc, package graph, or API-diff inspection, use ONLY the `{EvalMcpServerName}` MCP server (other global MCP servers, web search, and browser tools are blocked). If a capability is outside the core tool set, call `load_tools` on `{EvalMcpServerName}`.",
            EvalArm.SherlockFull =>
                $"Evaluation harness rules (Sherlock full arm): For .NET assembly, type, member, IL, XML doc, package graph, or API-diff inspection, use ONLY the `{EvalMcpServerName}` MCP server (other global MCP servers, web search, and browser tools are blocked).",
            _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, null)
        };

        return $"{rules}\n\n{renderedTaskPrompt}";
    }

    private static void WritePreToolHooks(string agentsDir, EvalArm arm)
    {
        var denyWebCommand = BuildDenyCommand("Web search and browser tools are disabled during evaluation.");
        var denyAllMcpCommand = BuildDenyCommand("MCP tools are disabled in the baseline evaluation arm.");

        object preToolRules;
        if (arm == EvalArm.Baseline)
        {
            preToolRules = new object[]
            {
                new
                {
                    matcher = "call_mcp_tool|list_resources|read_resource|search_web|read_url_content|open_browser_url|browser_.*",
                    hooks = new[]
                    {
                        new { type = "command", command = denyAllMcpCommand, timeout = 10 }
                    }
                }
            };
        }
        else
        {
            var mcpGuardCommand = WriteMcpServerGuardScript(agentsDir);
            preToolRules = new object[]
            {
                new
                {
                    matcher = "search_web|read_url_content|open_browser_url|browser_.*",
                    hooks = new[]
                    {
                        new { type = "command", command = denyWebCommand, timeout = 10 }
                    }
                },
                new
                {
                    matcher = "call_mcp_tool|list_resources|read_resource",
                    hooks = new[]
                    {
                        new { type = "command", command = mcpGuardCommand, timeout = 10 }
                    }
                }
            };
        }

        var hooksPayload = new Dictionary<string, object>
        {
            ["sherlock-eval-isolation"] = new
            {
                PreToolUse = preToolRules
            }
        };

        File.WriteAllText(
            Path.Combine(agentsDir, "hooks.json"),
            JsonSerializer.Serialize(hooksPayload, IndentedJsonOptions));
    }

    private static string BuildDenyCommand(string reason)
    {
        var json = JsonSerializer.Serialize(new { decision = "deny", reason });
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var escaped = json.Replace("\"", "\\\"", StringComparison.Ordinal);
            return $"powershell -NoProfile -Command \"Write-Output '{escaped.Replace("'", "''", StringComparison.Ordinal)}'\"";
        }

        return $"printf '%s' '{json.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }

    private static string WriteMcpServerGuardScript(string agentsDir)
    {
        var allowJson = JsonSerializer.Serialize(new { decision = "allow" });
        var denyJson = JsonSerializer.Serialize(new
        {
            decision = "deny",
            reason = $"Only MCP server '{EvalMcpServerName}' is permitted during this evaluation arm."
        });

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var scriptPath = Path.Combine(agentsDir, "mcp-guard.ps1");
            var allowPs = allowJson.Replace("'", "''", StringComparison.Ordinal);
            var denyPs = denyJson.Replace("'", "''", StringComparison.Ordinal);
            var psScript = $$"""
                $payload = [Console]::In.ReadToEnd()
                try {
                    $doc = $payload | ConvertFrom-Json
                    $serverName = $doc.toolCall.args.ServerName
                    if (-not $serverName) { $serverName = $doc.toolCall.args.serverName }
                    if ($serverName -eq '{{EvalMcpServerName}}') {
                        Write-Output '{{allowPs}}'
                        exit 0
                    }
                } catch {
                }
                Write-Output '{{denyPs}}'
                """;
            File.WriteAllText(scriptPath, psScript);
            return "powershell -NoProfile -ExecutionPolicy Bypass -File ./mcp-guard.ps1";
        }
        else
        {
            var scriptPath = Path.Combine(agentsDir, "mcp-guard.sh");
            var allowSh = allowJson.Replace("'", "'\\''", StringComparison.Ordinal);
            var denySh = denyJson.Replace("'", "'\\''", StringComparison.Ordinal);
            var shScript = $$"""
                #!/bin/sh
                payload=$(cat)
                if command -v python3 >/dev/null 2>&1; then
                  if printf '%s' "$payload" | python3 -c 'import json, sys; d = json.loads(sys.stdin.read()); a = d.get("toolCall", {}).get("args", {}); s = a.get("ServerName") or a.get("serverName"); sys.exit(0 if s == "{{EvalMcpServerName}}" else 1)' 2>/dev/null; then
                    printf '%s' '{{allowSh}}'
                  else
                    printf '%s' '{{denySh}}'
                  fi
                elif printf '%s' "$payload" | grep -qE '"args"[[:space:]]*:[[:space:]]*\{[^}]*"[Ss]erverName"[[:space:]]*:[[:space:]]*"{{EvalMcpServerName}}"'; then
                  printf '%s' '{{allowSh}}'
                else
                  printf '%s' '{{denySh}}'
                fi
                """;
            File.WriteAllText(scriptPath, shScript.Replace("\r\n", "\n", StringComparison.Ordinal));
            return "sh ./mcp-guard.sh";
        }
    }

    private static string NormalizeToolInvocation(
        string rawToolName,
        JsonElement parameters,
        out bool wasMcp,
        out JsonElement effectiveArgs)
    {
        if (string.Equals(rawToolName, "call_mcp_tool", StringComparison.OrdinalIgnoreCase)
            && parameters.ValueKind == JsonValueKind.Object)
        {
            wasMcp = true;
            var mcpToolName = parameters.TryGetProperty("ToolName", out var tn) && tn.ValueKind == JsonValueKind.String
                ? tn.GetString() ?? rawToolName
                : parameters.TryGetProperty("toolName", out var tnLower) && tnLower.ValueKind == JsonValueKind.String
                    ? tnLower.GetString() ?? rawToolName
                    : rawToolName;

            if (parameters.TryGetProperty("Arguments", out var argsUpper))
                effectiveArgs = argsUpper;
            else if (parameters.TryGetProperty("arguments", out var argsLower))
                effectiveArgs = argsLower;
            else
                effectiveArgs = default;

            return mcpToolName;
        }

        if (rawToolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            wasMcp = true;
            effectiveArgs = parameters;
            var lastSep = rawToolName.LastIndexOf("__", StringComparison.Ordinal);
            return lastSep >= 0 ? rawToolName[(lastSep + 2)..] : rawToolName;
        }

        if (rawToolName.StartsWith(EvalMcpServerName + "_", StringComparison.OrdinalIgnoreCase))
        {
            wasMcp = true;
            effectiveArgs = parameters;
            return rawToolName[(EvalMcpServerName.Length + 1)..];
        }

        wasMcp = false;
        effectiveArgs = parameters;
        return rawToolName;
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

    private static string ExtractToolOutput(JsonElement toolInfo)
    {
        if (toolInfo.ValueKind != JsonValueKind.Object)
            return string.Empty;

        if (toolInfo.TryGetProperty("output", out var output))
            return output.ValueKind == JsonValueKind.String ? output.GetString() ?? string.Empty : output.GetRawText();

        if (toolInfo.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var msg)
                && msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString() ?? string.Empty;
            }

            return error.ValueKind == JsonValueKind.String ? error.GetString() ?? string.Empty : error.GetRawText();
        }

        return string.Empty;
    }

    private static EvalRunResult CreateTimeoutResult(
        EvalTaskDefinition task,
        EvalArm arm,
        int runIndex,
        EvalDriverOptions options,
        double wallClockMs)
    {
        var (upfrontCl100k, upfrontO200k) = options.UpfrontSchemaFor(arm);
        return new EvalRunResult(
            TaskId: task.Id,
            Category: task.Category,
            Arm: arm,
            RunIndex: runIndex,
            Driver: "agy",
            Model: options.Model,
            CompletedSuccessfully: false,
            ExecutionError: $"agy timed out after {options.EffectiveTimeout.TotalSeconds:F0}s",
            Grading: RubricGrader.Grade(task, string.Empty),
            Tokens: new TokenUsageBreakdown(0, 0, 0, 0, upfrontCl100k, upfrontO200k, 0, 0, UsageIsMeasuredFromLlm: false, 0, 0),
            Turns: 0,
            ToolCallCount: 0,
            FailedToolCallCount: 0,
            RetriedToolCallCount: 0,
            LoadToolsCallCount: 0,
            InvokeToolCallCount: 0,
            LoadedGroups: [],
            WallClockMs: Math.Round(wallClockMs, 1),
            ToolCalls: [],
            RawFinalAnswer: string.Empty);
    }

    private static long ReadInt64(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var prop) && prop.TryGetInt64(out var val) ? val : 0;

    private static async Task ObserveCanceledPipeReadsAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
