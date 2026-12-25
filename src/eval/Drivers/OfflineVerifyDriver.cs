using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Grading;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Drivers;

public sealed partial class OfflineVerifyDriver : IAgentDriver
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    public string Name => "verify";

    public bool IsLiveLlm => false;

    public string BaselineToolsetNote =>
        "Offline deterministic verification: local workspace file tools (list_files, read_file, grep_files) for baseline; live Sherlock.MCP.Server stdio tools for core/full (no LLM calls).";

    [GeneratedRegex(@"public\s+const\s+int\s+(\w+)\s*=\s*(\d+)\s*;")]
    private static partial Regex ConstIntRegex();

    [GeneratedRegex(@"public\s+const\s+string\s+(\w+)\s*=\s*""([^""]+)""\s*;")]
    private static partial Regex ConstStringRegex();

    [GeneratedRegex(@"DefaultBurstCapacity\s*\*\s*(\d+)")]
    private static partial Regex BurstMultiplierRegex();

    [GeneratedRegex(@"Math\.Min\((\d+),")]
    private static partial Regex RetryCapRegex();

    [GeneratedRegex(@"errors\.Add\(""([^""]+)""\)")]
    private static partial Regex ErrorCodeRegex();

    [GeneratedRegex(@"\?\?\s*([A-Za-z0-9_]+\.[A-Za-z0-9_]+)\s*;")]
    private static partial Regex FallbackOptionsRegex();

    [GeneratedRegex(@"Guid\.NewGuid\(\)\.ToString\(""([^""]+)""\)")]
    private static partial Regex GuidFormatRegex();

    [GeneratedRegex(@"RegisterNotificationHandler\(""([^""]+)""")]
    private static partial Regex ProgressNotifRegex();

    [GeneratedRegex(@"SendRequestAsync\(""([^""]+)""")]
    private static partial Regex JsonRpcMethodRegex();

    public async Task<EvalRunResult> RunAsync(
        EvalTaskDefinition task,
        EvalWorkspace workspace,
        EvalArm arm,
        int runIndex,
        EvalDriverOptions options,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var toolCalls = new List<ToolCallRecord>();
        var loadedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seq = 0;
        var turns = 0;
        string finalAnswer;
        string? executionError = null;

        await using var bridge = await McpToolBridge.CreateAsync(arm, options.ServerDllPath, workspace.RootDirectory, cancellationToken).ConfigureAwait(false);

        async Task<string> InvokeRecordedAsync(string toolName, object args)
        {
            var argsJson = JsonSerializer.Serialize(args);
            using var argsDoc = JsonDocument.Parse(argsJson);
            var (output, isError, wasMcp, elapsedMs) = await bridge.InvokeAsync(toolName, argsDoc.RootElement, cancellationToken).ConfigureAwait(false);
            var metrics = options.TokenCounter.Measure(output);
            toolCalls.Add(new ToolCallRecord(
                Sequence: ++seq,
                ToolName: toolName,
                ArgumentsSummary: argsJson.Length > 160 ? argsJson[..160] + "..." : argsJson,
                WasMcpTool: wasMcp,
                IsError: isError,
                IsRetry: false,
                ResponseChars: output.Length,
                ResponseCl100kTokens: metrics.Cl100kTokens,
                ResponseO200kTokens: metrics.O200kTokens,
                ElapsedMs: Math.Round(elapsedMs, 1)));

            if (isError)
                throw new InvalidOperationException($"Tool '{toolName}' returned error: {output}");

            return output;
        }

        try
        {
            if (arm == EvalArm.Baseline)
            {
                (finalAnswer, turns) = await ExecuteBaselineAsync(task, workspace, InvokeRecordedAsync).ConfigureAwait(false);
            }
            else
            {
                if (arm == EvalArm.SherlockCore && !string.IsNullOrWhiteSpace(task.RequiredOnDemandGroup))
                {
                    await InvokeRecordedAsync("load_tools", new { groups = new[] { task.RequiredOnDemandGroup } }).ConfigureAwait(false);
                    loadedGroups.Add(task.RequiredOnDemandGroup);
                    turns++;
                }

                var (answer, sherlockTurns) = await ExecuteSherlockAsync(task, workspace, InvokeRecordedAsync).ConfigureAwait(false);
                finalAnswer = answer;
                turns += sherlockTurns;
            }
        }
        catch (Exception ex)
        {
            executionError = ex.Message;
            finalAnswer = string.Empty;
        }

        sw.Stop();

        var grading = RubricGrader.Grade(task, finalAnswer);
        var (upfrontCl100k, upfrontO200k) = options.UpfrontSchemaFor(arm);
        var promptMetrics = options.TokenCounter.Measure(workspace.RenderPrompt(task.PromptTemplate));
        var payloadCl100k = toolCalls.Sum(t => (long)t.ResponseCl100kTokens);
        var payloadO200k = toolCalls.Sum(t => (long)t.ResponseO200kTokens);
        var answerMetrics = options.TokenCounter.Measure(finalAnswer);

        // Model deterministic token footprint without pretending to be live LLM billing:
        // UsageIsMeasuredFromLlm = false; UncachedInputTokens records upfront + prompt + tool payloads for analytical visibility.
        var uncachedInput = upfrontCl100k + promptMetrics.Cl100kTokens + payloadCl100k;
        var tokens = new TokenUsageBreakdown(
            UncachedInputTokens: uncachedInput,
            CacheCreationInputTokens: 0,
            CacheReadInputTokens: 0,
            OutputTokens: answerMetrics.Cl100kTokens,
            UpfrontSchemaCl100kTokens: upfrontCl100k,
            UpfrontSchemaO200kTokens: upfrontO200k,
            EffectiveBilledInputTokens: uncachedInput,
            EstimatedCostUsd: Math.Round(options.Pricing.EstimateCostUsd(uncachedInput, 0, 0, answerMetrics.Cl100kTokens), 6),
            UsageIsMeasuredFromLlm: false,
            ToolPayloadCl100kTokens: payloadCl100k,
            ToolPayloadO200kTokens: payloadO200k);

        return new EvalRunResult(
            TaskId: task.Id,
            Category: task.Category,
            Arm: arm,
            RunIndex: runIndex,
            Driver: Name,
            Model: "offline-deterministic-verify",
            CompletedSuccessfully: executionError is null,
            ExecutionError: executionError,
            Grading: grading,
            Tokens: tokens,
            Turns: turns,
            ToolCallCount: toolCalls.Count,
            FailedToolCallCount: toolCalls.Count(t => t.IsError),
            RetriedToolCallCount: 0,
            LoadToolsCallCount: toolCalls.Count(t => t.ToolName.Equals("load_tools", StringComparison.OrdinalIgnoreCase)),
            InvokeToolCallCount: toolCalls.Count(t => t.ToolName.Equals("invoke_tool", StringComparison.OrdinalIgnoreCase)),
            LoadedGroups: loadedGroups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToArray(),
            WallClockMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            ToolCalls: toolCalls,
            RawFinalAnswer: finalAnswer);
    }

    private static async Task<(string AnswerJson, int Turns)> ExecuteBaselineAsync(
        EvalTaskDefinition task,
        EvalWorkspace workspace,
        Func<string, object, Task<string>> invoke)
    {
        switch (task.Id)
        {
            case "D1-local-source-symbol-lookup":
                return (await SolveD1FromDiskAsync(workspace, invoke).ConfigureAwait(false), 1);

            case "D2-local-config-and-validation-audit":
                return (await SolveD2FromDiskAsync(workspace, invoke).ConfigureAwait(false), 2);

            case "C2-restored-package-graph":
                return (await SolveC2FromDiskAsync(workspace, invoke).ConfigureAwait(false), 2);

            default:
                // Zero-source binary workspace: list_files + grep_files confirm no source files exist.
                await invoke("list_files", new { }).ConfigureAwait(false);
                await invoke("grep_files", new { pattern = "class |interface |record " }).ConfigureAwait(false);
                return ("```json\n{}\n```", 2);
        }
    }

    private static async Task<(string AnswerJson, int Turns)> ExecuteSherlockAsync(
        EvalTaskDefinition task,
        EvalWorkspace workspace,
        Func<string, object, Task<string>> invoke)
    {
        return task.Id switch
        {
            "A1-mcp-v2-api-signatures" => (await SolveA1Async(workspace, invoke).ConfigureAwait(false), 2),
            "A2-ref-modifiers-bcl-api" => (await SolveA2Async(workspace, invoke).ConfigureAwait(false), 3),
            "A3-nuget-extensions-and-impls" => (await SolveA3Async(workspace, invoke).ConfigureAwait(false), 3),
            "B1-il-inbound-callers-async" => (await SolveB1Async(workspace, invoke).ConfigureAwait(false), 1),
            "B2-outbound-il-calls-and-fields" => (await SolveB2Async(workspace, invoke).ConfigureAwait(false), 1),
            "B3-csharp14-extensions-csharp15-unions" => (await SolveB3Async(workspace, invoke).ConfigureAwait(false), 3),
            "C1-api-breaking-change-audit" => (await SolveC1Async(workspace, invoke).ConfigureAwait(false), 1),
            "C2-restored-package-graph" => (await SolveC2WithSherlockAsync(workspace, invoke).ConfigureAwait(false), 1),
            "C3-framework-archaeology" => (await SolveC3Async(workspace, invoke).ConfigureAwait(false), 4),
            "C4-targeted-member-source-decompile" => (await SolveC4Async(workspace, invoke).ConfigureAwait(false), 1),
            "D1-local-source-symbol-lookup" => (await SolveD1FromDiskAsync(workspace, invoke).ConfigureAwait(false), 1),
            "D2-local-config-and-validation-audit" => (await SolveD2FromDiskAsync(workspace, invoke).ConfigureAwait(false), 2),
            _ => throw new ArgumentException($"Unhandled task '{task.Id}'.")
        };
    }

    private static async Task<string> SolveA1Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var dll = workspace.Placeholders["ASSEMBLY_PATH"];
        var callToolRaw = await invoke("analyze_method", new
        {
            assemblyPath = dll,
            typeName = "ModelContextProtocol.Client.McpClient",
            methodName = "CallToolAsync",
            projection = "full"
        }).ConfigureAwait(false);

        var listToolsRaw = await invoke("analyze_method", new
        {
            assemblyPath = dll,
            typeName = "ModelContextProtocol.Client.McpClient",
            methodName = "ListToolsAsync",
            projection = "summary"
        }).ConfigureAwait(false);

        using var callDoc = JsonDocument.Parse(callToolRaw);
        var overloads = callDoc.RootElement.GetProperty("data").GetProperty("overloads");
        var firstStringOverload = overloads.EnumerateArray()
            .First(o => o.GetProperty("parameters").EnumerateArray().FirstOrDefault().GetProperty("name").GetString() == "toolName");

        var paramNames = firstStringOverload.GetProperty("parameters")
            .EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()!)
            .ToArray();

        var hasOptionalProgress = firstStringOverload.GetProperty("parameters")
            .EnumerateArray()
            .Any(p => p.GetProperty("name").GetString() == "progress" && p.GetProperty("isOptional").GetBoolean());

        using var listDoc = JsonDocument.Parse(listToolsRaw);
        var listCount = listDoc.RootElement.GetProperty("data").GetProperty("overloads").GetArrayLength();

        return WrapJson(new
        {
            callToolAsyncOverloadCount = overloads.GetArrayLength(),
            callToolAsyncReturnType = firstStringOverload.GetProperty("returnType").GetString(),
            callToolAsyncFirstOverloadParameters = paramNames,
            callToolAsyncHasOptionalProgress = hasOptionalProgress,
            listToolsAsyncOverloadCount = listCount
        });
    }

    private static async Task<string> SolveA2Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var dll = workspace.Placeholders["ASSEMBLY_PATH"];

        var deserializeRaw = await invoke("analyze_method", new
        {
            assemblyPath = dll,
            typeName = "System.Text.Json.JsonSerializer",
            methodName = "Deserialize",
            projection = "full"
        }).ConfigureAwait(false);

        var int64Raw = await invoke("analyze_method", new
        {
            assemblyPath = dll,
            typeName = "System.Text.Json.Utf8JsonReader",
            methodName = "TryGetInt64",
            projection = "full"
        }).ConfigureAwait(false);

        var copyStringRaw = await invoke("analyze_method", new
        {
            assemblyPath = dll,
            typeName = "System.Text.Json.Utf8JsonReader",
            methodName = "CopyString",
            projection = "full"
        }).ConfigureAwait(false);

        var base64Raw = await invoke("analyze_method", new
        {
            assemblyPath = dll,
            typeName = "System.Text.Json.Utf8JsonReader",
            methodName = "TryGetBytesFromBase64",
            projection = "full"
        }).ConfigureAwait(false);

        using var deserDoc = JsonDocument.Parse(deserializeRaw);
        var deserOverloads = deserDoc.RootElement.GetProperty("data").GetProperty("overloads");
        var total = deserOverloads.GetArrayLength();
        var refCount = deserOverloads.EnumerateArray()
            .Count(o => o.GetProperty("parameters").EnumerateArray().Any(p => p.GetProperty("isRef").GetBoolean()));

        using var int64Doc = JsonDocument.Parse(int64Raw);
        var int64Method = int64Doc.RootElement.GetProperty("data").GetProperty("overloads")[0];
        var int64HasOut = int64Method.GetProperty("parameters")[0].GetProperty("isOut").GetBoolean();

        using var copyDoc = JsonDocument.Parse(copyStringRaw);
        var copyStringIsReadOnly = copyDoc.RootElement.GetProperty("data").GetProperty("overloads")[0]
            .GetProperty("attributes")
            .EnumerateArray()
            .Any(a => a.GetProperty("attributeType").GetString()?.EndsWith("IsReadOnlyAttribute", StringComparison.Ordinal) == true);

        using var base64Doc = JsonDocument.Parse(base64Raw);
        var base64OutType = base64Doc.RootElement.GetProperty("data").GetProperty("overloads")[0]
            .GetProperty("parameters")[0].GetProperty("type").GetString();

        return WrapJson(new
        {
            deserializeTotalOverloads = total,
            deserializeRefReaderOverloads = refCount,
            utf8JsonReaderTryGetInt64HasOutParam = int64HasOut,
            utf8JsonReaderCopyStringIsReadOnly = copyStringIsReadOnly,
            utf8JsonReaderTryGetBytesFromBase64OutType = base64OutType
        });
    }

    private static async Task<string> SolveA3Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var coreDll = workspace.Placeholders["CORE_ASSEMBLY_PATH"];
        var serverDll = workspace.Placeholders["SERVER_ASSEMBLY_PATH"];

        var blocksRaw = await invoke("find_implementations_of", new
        {
            assemblyPath = coreDll,
            typeName = "ModelContextProtocol.Protocol.ContentBlock",
            maxItems = 50
        }).ConfigureAwait(false);

        var transportsRaw = await invoke("find_implementations_of", new
        {
            assemblyPath = coreDll,
            typeName = "ModelContextProtocol.Client.IClientTransport",
            maxItems = 50
        }).ConfigureAwait(false);

        var extensionsRaw = await invoke("find_extension_methods_for", new
        {
            assemblyPath = serverDll,
            typeName = "Microsoft.Extensions.DependencyInjection.IMcpServerBuilder",
            maxItems = 50
        }).ConfigureAwait(false);

        using var blocksDoc = JsonDocument.Parse(blocksRaw);
        var contentBlocks = blocksDoc.RootElement.GetProperty("data").GetProperty("results")
            .EnumerateArray()
            .Select(r => ShortTypeName(r.GetProperty("typeFullName").GetString()!))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        using var transportsDoc = JsonDocument.Parse(transportsRaw);
        var transports = transportsDoc.RootElement.GetProperty("data").GetProperty("results")
            .EnumerateArray()
            .Select(r => ShortTypeName(r.GetProperty("typeFullName").GetString()!))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        using var extDoc = JsonDocument.Parse(extensionsRaw);
        var extensions = extDoc.RootElement.GetProperty("data").GetProperty("results")
            .EnumerateArray()
            .Select(r => r.GetProperty("methodName").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        return WrapJson(new
        {
            contentBlockSubclasses = contentBlocks,
            clientTransportImplementations = transports,
            mcpServerBuilderExtensionMethods = extensions
        });
    }

    private static async Task<string> SolveB1Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var domainDll = workspace.Placeholders["DOMAIN_DLL"];
        var appDll = workspace.Placeholders["APP_DLL"];
        var workersDll = workspace.Placeholders["WORKERS_DLL"];

        var refsRaw = await invoke("find_references_to", new
        {
            assemblyPath = domainDll,
            additionalAssemblies = new[] { appDll, workersDll },
            typeName = "Eval.Orders.Domain.AuditLogger",
            analysisDepth = "il",
            projection = "full",
            maxItems = 50
        }).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(refsRaw);
        var results = doc.RootElement.GetProperty("data").GetProperty("results").EnumerateArray().ToArray();

        var alertCallers = new HashSet<string>(StringComparer.Ordinal);
        var infoCallers = new HashSet<string>(StringComparer.Ordinal);
        var hasMoveNext = false;
        var hasDecoy = false;

        foreach (var hit in results)
        {
            var refKind = hit.TryGetProperty("referenceKind", out var k) ? k.GetString() : null;
            if (!string.Equals(refKind, "ilCall", StringComparison.OrdinalIgnoreCase))
                continue;

            var sig = hit.TryGetProperty("signature", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            var declaringType = ShortTypeName(hit.GetProperty("declaringType").GetString()!);
            var memberName = hit.GetProperty("memberName").GetString()!;
            var display = $"{declaringType}.{memberName}";

            if (memberName.Contains("MoveNext", StringComparison.Ordinal))
                hasMoveNext = true;
            if (memberName.Equals("DecoyMention", StringComparison.Ordinal))
                hasDecoy = true;

            if (sig.EndsWith(".RecordAlert", StringComparison.Ordinal))
                alertCallers.Add(display);
            else if (sig.EndsWith(".RecordInfo", StringComparison.Ordinal))
                infoCallers.Add(display);
        }

        return WrapJson(new
        {
            recordAlertCallers = alertCallers.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            recordInfoCallers = infoCallers.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            containsMoveNextPlumbing = hasMoveNext,
            includesDecoyMention = hasDecoy
        });
    }

    private static async Task<string> SolveB2Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var appDll = workspace.Placeholders["APP_DLL"];
        var domainDll = workspace.Placeholders["DOMAIN_DLL"];

        var callsRaw = await invoke("get_method_calls", new
        {
            assemblyPath = appDll,
            additionalAssemblies = new[] { domainDll },
            typeName = "Eval.Orders.App.OrderPipeline",
            methodName = "ProcessOrderAsync",
            projection = "full"
        }).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(callsRaw);
        var data = doc.RootElement.GetProperty("data");

        var calledMethods = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in data.GetProperty("calls").EnumerateArray())
        {
            var target = call.GetProperty("target").GetString() ?? string.Empty;
            if (target.Contains("PricingGateway", StringComparison.Ordinal)
                || target.Contains("AuditLogger", StringComparison.Ordinal))
            {
                calledMethods.Add(ExtractShortTypeAndMethod(target));
            }
        }

        var accessedFields = new HashSet<string>(StringComparer.Ordinal);
        var writesProcessed = false;
        var writesCumulative = false;

        foreach (var field in data.GetProperty("fieldAccesses").EnumerateArray())
        {
            var target = field.GetProperty("target").GetString() ?? string.Empty;
            var access = field.TryGetProperty("access", out var a) ? a.GetString() ?? string.Empty : string.Empty;
            var fieldName = ExtractTrailingMemberName(target);
            if (!string.IsNullOrEmpty(fieldName) && fieldName.StartsWith('_'))
            {
                accessedFields.Add(fieldName);
                var isWrite = access.Equals("write", StringComparison.OrdinalIgnoreCase);
                if (isWrite && fieldName == "_processedCount")
                    writesProcessed = true;
                if (isWrite && fieldName == "_cumulativeTotal")
                    writesCumulative = true;
            }
        }

        return WrapJson(new
        {
            calledDomainAndAppMethods = calledMethods.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            accessedPipelineFields = accessedFields.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            writesProcessedCount = writesProcessed,
            writesCumulativeTotal = writesCumulative
        });
    }

    private static async Task<string> SolveB3Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var dll = workspace.Placeholders["ASSEMBLY_PATH"];

        var extMembersRaw = await invoke("get_type_members", new
        {
            assemblyPath = dll,
            typeName = "Eval.ModernCSharp.StringBlockExtensions",
            projection = "full",
            maxItems = 50
        }).ConfigureAwait(false);

        var paymentInfoRaw = await invoke("get_type_info", new
        {
            assemblyPath = dll,
            typeName = "Eval.ModernCSharp.PaymentResult"
        }).ConfigureAwait(false);

        var deliveryInfoRaw = await invoke("get_type_info", new
        {
            assemblyPath = dll,
            typeName = "Eval.ModernCSharp.DeliveryEvent"
        }).ConfigureAwait(false);

        using var extDoc = JsonDocument.Parse(extMembersRaw);
        var stringMembers = new HashSet<string>(StringComparer.Ordinal);
        var refIntMethod = string.Empty;

        foreach (var m in extDoc.RootElement.GetProperty("data").GetProperty("members").EnumerateArray())
        {
            var name = m.GetProperty("name").GetString() ?? string.Empty;
            var sig = m.TryGetProperty("signature", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            var receiver = m.TryGetProperty("receiver", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? string.Empty : string.Empty;
            var isExtMethod = m.TryGetProperty("isExtensionMethod", out var em) && em.ValueKind == JsonValueKind.True;
            var firstParamType = m.TryGetProperty("parameters", out var ps)
                && ps.ValueKind == JsonValueKind.Array
                && ps.GetArrayLength() > 0
                    ? ps[0].GetProperty("typeName").GetString() ?? string.Empty
                    : string.Empty;

            if (receiver.StartsWith("string", StringComparison.Ordinal)
                || (isExtMethod && firstParamType.Equals("string", StringComparison.Ordinal)))
            {
                if (!name.Equals("Item", StringComparison.Ordinal))
                    stringMembers.Add(name);
            }
            else if (receiver.StartsWith("ref int", StringComparison.Ordinal) || sig.Contains("extension(ref int", StringComparison.Ordinal))
            {
                refIntMethod = name;
            }
        }

        using var payDoc = JsonDocument.Parse(paymentInfoRaw);
        var payData = payDoc.RootElement.GetProperty("data");
        var unionCases = payData.TryGetProperty("unionCases", out var uc)
            ? uc.EnumerateArray().Select(c => ShortTypeName(c.GetString()!)).OrderBy(s => s, StringComparer.Ordinal).ToArray()
            : [];

        using var delDoc = JsonDocument.Parse(deliveryInfoRaw);
        var delData = delDoc.RootElement.GetProperty("data");
        var closedDerived = delData.TryGetProperty("closedDerivedTypes", out var cd)
            ? cd.EnumerateArray().Select(c => ShortTypeName(c.GetString()!)).OrderBy(s => s, StringComparer.Ordinal).ToArray()
            : [];

        return WrapJson(new
        {
            stringExtensionMembers = stringMembers.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            refIntExtensionMethod = refIntMethod,
            paymentResultUnionCases = unionCases,
            deliveryEventClosedDerivedTypes = closedDerived,
            isPaymentResultUnion = unionCases.Length > 0,
            isDeliveryEventClosed = closedDerived.Length > 0
        });
    }

    private static async Task<string> SolveC1Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var leftDll = workspace.Placeholders["LEFT_DLL"];
        var rightDll = workspace.Placeholders["RIGHT_DLL"];

        var diffRaw = await invoke("compare_api_surface", new
        {
            left = leftDll,
            right = rightDll,
            projection = "full",
            maxItems = 200
        }).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(diffRaw);
        var data = doc.RootElement.GetProperty("data");
        var counts = data.GetProperty("counts");
        var breakingCount = counts.GetProperty("breaking").GetInt32();

        var removedTypes = new HashSet<string>(StringComparer.Ordinal);
        var addedTypes = new HashSet<string>(StringComparer.Ordinal);
        var orderProcessorBreaking = new HashSet<string>(StringComparer.Ordinal);
        var pipelineHookSealed = false;
        var repoAddedAbstract = string.Empty;

        foreach (var change in data.GetProperty("changes").EnumerateArray())
        {
            var scope = change.GetProperty("scope").GetString() ?? string.Empty;
            var changeKind = change.GetProperty("change").GetString() ?? string.Empty;
            var typeName = change.GetProperty("type").GetString() ?? string.Empty;
            var memberName = change.TryGetProperty("member", out var mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString() ?? string.Empty : string.Empty;
            var breaking = change.GetProperty("breaking").GetBoolean();
            var reason = change.TryGetProperty("reason", out var rp) && rp.ValueKind == JsonValueKind.String ? rp.GetString() ?? string.Empty : string.Empty;

            if (scope.Equals("type", StringComparison.OrdinalIgnoreCase))
            {
                if (changeKind.Equals("removed", StringComparison.OrdinalIgnoreCase))
                    removedTypes.Add(typeName);
                else if (changeKind.Equals("added", StringComparison.OrdinalIgnoreCase))
                    addedTypes.Add(typeName);
                else if (typeName.EndsWith(".PipelineHook", StringComparison.Ordinal)
                    && reason.Contains("sealed", StringComparison.OrdinalIgnoreCase))
                    pipelineHookSealed = true;
            }
            else if (scope.Equals("member", StringComparison.OrdinalIgnoreCase) && breaking)
            {
                if (typeName.EndsWith(".OrderProcessor", StringComparison.Ordinal))
                    orderProcessorBreaking.Add(memberName);

                if (typeName.EndsWith(".IOrderRepository", StringComparison.Ordinal)
                    && changeKind.Equals("added", StringComparison.OrdinalIgnoreCase))
                {
                    repoAddedAbstract = memberName;
                }
            }
        }

        return WrapJson(new
        {
            breakingChangeCount = breakingCount,
            removedTypes = removedTypes.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            addedTypes = addedTypes.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            orderProcessorBreakingMembers = orderProcessorBreaking.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            pipelineHookWasSealed = pipelineHookSealed,
            orderRepositoryAddedAbstractMember = repoAddedAbstract
        });
    }

    private static async Task<string> SolveC2WithSherlockAsync(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var projectPath = workspace.Placeholders["PROJECT_PATH"];
        var raw = await invoke("get_package_graph", new
        {
            projectPath,
            projection = "full",
            maxItems = 50
        }).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(raw);
        var data = doc.RootElement.GetProperty("data");
        var tfm = data.GetProperty("targetFramework").GetString() ?? string.Empty;

        var direct = new List<string>();
        var transitive = new List<string>();
        var newtonsoftVersion = string.Empty;
        var diagVersion = string.Empty;
        var diagDependents = new HashSet<string>(StringComparer.Ordinal);

        foreach (var pkg in data.GetProperty("packages").EnumerateArray())
        {
            var id = pkg.GetProperty("id").GetString()!;
            var version = pkg.GetProperty("version").GetString()!;
            var isDirect = pkg.GetProperty("direct").GetBoolean();

            if (isDirect)
                direct.Add(id);
            else
                transitive.Add(id);

            if (id.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase))
                newtonsoftVersion = version;
            if (id.Equals("System.Diagnostics.DiagnosticSource", StringComparison.OrdinalIgnoreCase))
                diagVersion = version;

            if (pkg.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
            {
                foreach (var dep in deps.EnumerateObject())
                {
                    if (dep.Name.Equals("System.Diagnostics.DiagnosticSource", StringComparison.OrdinalIgnoreCase))
                        diagDependents.Add(id);
                }
            }
        }

        return WrapJson(new
        {
            targetFramework = tfm,
            directPackages = direct.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            transitivePackages = transitive.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            newtonsoftJsonVersion = newtonsoftVersion,
            diagnosticSourceVersion = diagVersion,
            diagnosticSourceDependents = diagDependents.OrderBy(s => s, StringComparer.Ordinal).ToArray()
        });
    }

    private static async Task<string> SolveC2FromDiskAsync(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var projectPath = workspace.Placeholders["PROJECT_PATH"];
        var assetsPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "obj", "project.assets.json");

        await invoke("read_file", new { path = projectPath }).ConfigureAwait(false);
        await invoke("read_file", new { path = assetsPath }).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var root = doc.RootElement;
        var firstTarget = root.GetProperty("targets").EnumerateObject().First();
        var tfm = firstTarget.Name;

        var directSet = root.GetProperty("projectFileDependencyGroups").GetProperty(tfm)
            .EnumerateArray()
            .Select(e => e.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var direct = new List<string>();
        var transitive = new List<string>();
        var newtonsoftVersion = string.Empty;
        var diagVersion = string.Empty;
        var diagDependents = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in firstTarget.Value.EnumerateObject())
        {
            var slash = entry.Name.IndexOf('/');
            var id = entry.Name[..slash];
            var ver = entry.Name[(slash + 1)..];

            if (directSet.Contains(id))
                direct.Add(id);
            else
                transitive.Add(id);

            if (id.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase))
                newtonsoftVersion = ver;
            if (id.Equals("System.Diagnostics.DiagnosticSource", StringComparison.OrdinalIgnoreCase))
                diagVersion = ver;

            if (entry.Value.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
            {
                foreach (var dep in deps.EnumerateObject())
                {
                    if (dep.Name.Equals("System.Diagnostics.DiagnosticSource", StringComparison.OrdinalIgnoreCase))
                        diagDependents.Add(id);
                }
            }
        }

        return WrapJson(new
        {
            targetFramework = tfm,
            directPackages = direct.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            transitivePackages = transitive.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            newtonsoftJsonVersion = newtonsoftVersion,
            diagnosticSourceVersion = diagVersion,
            diagnosticSourceDependents = diagDependents.OrderBy(s => s, StringComparer.Ordinal).ToArray()
        });
    }

    private static async Task<string> SolveC3Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var dll = workspace.Placeholders["ASSEMBLY_PATH"];

        var endpointsRaw = await invoke("find_endpoints", new { assemblyPath = dll, maxItems = 50 }).ConfigureAwait(false);
        var diRaw = await invoke("find_service_registrations", new { assemblyPath = dll, maxItems = 50 }).ConfigureAwait(false);
        var efRaw = await invoke("find_ef_entities", new { assemblyPath = dll, maxItems = 50 }).ConfigureAwait(false);
        var handlersRaw = await invoke("find_handlers", new { assemblyPath = dll, maxItems = 50 }).ConfigureAwait(false);

        using var epDoc = JsonDocument.Parse(endpointsRaw);
        var endpointList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in epDoc.RootElement.GetProperty("data").GetProperty("results").EnumerateArray())
        {
            var route = r.GetProperty("route").GetString()!;
            if (!route.StartsWith('/'))
                route = "/" + route;

            foreach (var m in r.GetProperty("httpMethods").EnumerateArray())
                endpointList.Add($"{m.GetString()!.ToUpperInvariant()} {route}");
        }

        var endpoints = endpointList.OrderBy(s => s, StringComparer.Ordinal).ToArray();

        using var diDoc = JsonDocument.Parse(diRaw);
        var services = diDoc.RootElement.GetProperty("data").GetProperty("results")
            .EnumerateArray()
            .Select(r => ShortTypeName(r.GetProperty("service").GetString()!))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        using var efDoc = JsonDocument.Parse(efRaw);
        var entities = efDoc.RootElement.GetProperty("data").GetProperty("results")
            .EnumerateArray()
            .Select(r => ShortTypeName(r.GetProperty("entity").GetString()!))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        using var hDoc = JsonDocument.Parse(handlersRaw);
        var handlers = hDoc.RootElement.GetProperty("data").GetProperty("results")
            .EnumerateArray()
            .Select(r => ShortTypeName(r.GetProperty("handler").GetString()!))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        return WrapJson(new
        {
            endpoints,
            diServiceTypes = services,
            efCoreEntities = entities,
            mediatrHandlers = handlers
        });
    }

    private static async Task<string> SolveC4Async(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var dll = workspace.Placeholders["ASSEMBLY_PATH"];
        var raw = await invoke("get_member_source", new
        {
            assemblyPath = dll,
            typeName = "ModelContextProtocol.Client.McpClient",
            memberName = "CallToolAsync",
            maxLines = 200
        }).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(raw);
        var source = doc.RootElement.GetProperty("data").GetProperty("source").GetString() ?? string.Empty;

        var fallbackMatch = FallbackOptionsRegex().Match(source);
        var guidMatch = GuidFormatRegex().Match(source);
        var notifMatch = ProgressNotifRegex().Match(source);
        var rpcMatch = JsonRpcMethodRegex().Match(source);

        return WrapJson(new
        {
            defaultSerializerOptionsSource = fallbackMatch.Success ? fallbackMatch.Groups[1].Value : string.Empty,
            callsMakeReadOnly = source.Contains("MakeReadOnly()", StringComparison.Ordinal),
            progressTokenGuidFormat = guidMatch.Success ? guidMatch.Groups[1].Value : string.Empty,
            progressNotificationMethod = notifMatch.Success ? notifMatch.Groups[1].Value : string.Empty,
            jsonRpcMethodName = rpcMatch.Success ? rpcMatch.Groups[1].Value : string.Empty
        });
    }

    private static async Task<string> SolveD1FromDiskAsync(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var path = workspace.Placeholders["SOURCE_FILE"];
        var text = await invoke("read_file", new { path }).ConfigureAwait(false);

        var ints = ConstIntRegex().Matches(text)
            .ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), StringComparer.Ordinal);
        var strings = ConstStringRegex().Matches(text)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);

        var multMatch = BurstMultiplierRegex().Match(text);
        var capMatch = RetryCapRegex().Match(text);

        return WrapJson(new
        {
            defaultBurstCapacity = ints.GetValueOrDefault("DefaultBurstCapacity"),
            hardMaxRequestsPerMinute = ints.GetValueOrDefault("HardMaxRequestsPerMinute"),
            policyHeaderName = strings.GetValueOrDefault("PolicyHeaderName", string.Empty),
            priorityMultiplier = multMatch.Success ? int.Parse(multMatch.Groups[1].Value, CultureInfo.InvariantCulture) : 0,
            maxRetryAfterSeconds = capMatch.Success ? int.Parse(capMatch.Groups[1].Value, CultureInfo.InvariantCulture) : 0
        });
    }

    private static async Task<string> SolveD2FromDiskAsync(EvalWorkspace workspace, Func<string, object, Task<string>> invoke)
    {
        var csPath = Path.Combine(workspace.Placeholders["SOURCE_DIR"], "OrderValidator.cs");
        var cfgPath = Path.Combine(workspace.RootDirectory, "appsettings.json");

        var csText = await invoke("read_file", new { path = csPath }).ConfigureAwait(false);
        await invoke("read_file", new { path = cfgPath }).ConfigureAwait(false);

        var strings = ConstStringRegex().Matches(csText)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);
        var errors = ErrorCodeRegex().Matches(csText)
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        using var cfgDoc = JsonDocument.Parse(File.ReadAllText(cfgPath));
        var checkout = cfgDoc.RootElement.GetProperty("Checkout");
        var maxItems = checkout.GetProperty("MaxLineItems").GetInt32();
        var blocked = checkout.GetProperty("BlockedCountryCodes")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        return WrapJson(new
        {
            supportEscalationEmail = strings.GetValueOrDefault("SupportEscalationEmail", string.Empty),
            maxLineItems = maxItems,
            blockedCountryCodes = blocked,
            validationErrorCodes = errors
        });
    }

    private static string WrapJson(object payload) =>
        "```json\n" + JsonSerializer.Serialize(payload, IndentedJsonOptions) + "\n```";

    private static string ShortTypeName(string fullName)
    {
        var genericIdx = fullName.IndexOf('<');
        var core = genericIdx >= 0 ? fullName[..genericIdx] : fullName;
        var lastDot = Math.Max(core.LastIndexOf('.'), core.LastIndexOf('+'));
        return lastDot >= 0 ? core[(lastDot + 1)..] : core;
    }

    private static string ExtractShortTypeAndMethod(string target)
    {
        var parenIdx = target.IndexOf('(');
        var beforeParen = parenIdx >= 0 ? target[..parenIdx] : target;
        var spaceIdx = beforeParen.LastIndexOf(' ');
        var qualified = spaceIdx >= 0 ? beforeParen[(spaceIdx + 1)..] : beforeParen;
        var parts = qualified.Split('.');
        return parts.Length >= 2 ? $"{parts[^2]}.{parts[^1]}" : qualified;
    }

    private static string ExtractTrailingMemberName(string target)
    {
        var lastDot = target.LastIndexOf('.');
        var name = lastDot >= 0 ? target[(lastDot + 1)..] : target;
        var colonIdx = name.IndexOf(':');
        return colonIdx >= 0 ? name[..colonIdx].Trim() : name.Trim();
    }
}
