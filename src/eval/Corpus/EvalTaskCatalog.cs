using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Corpus;

public static class EvalTaskCatalog
{
    public static IReadOnlyList<EvalTaskDefinition> All { get; } =
    [
        CreateA1(),
        CreateA2(),
        CreateA3(),
        CreateB1(),
        CreateB2(),
        CreateB3(),
        CreateC1(),
        CreateC2(),
        CreateC3(),
        CreateC4(),
        CreateD1(),
        CreateD2()
    ];

    public static IReadOnlyList<EvalTaskDefinition> Filter(IReadOnlyList<string>? filters)
    {
        if (filters is null || filters.Count == 0)
            return All;

        var matched = All
            .Where(task => filters.Any(f =>
                task.Id.Equals(f, StringComparison.OrdinalIgnoreCase)
                || task.Id.StartsWith(f + "-", StringComparison.OrdinalIgnoreCase)
                || task.Category.ToCode().Equals(f, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        if (matched.Length == 0)
            throw new ArgumentException($"No evaluation tasks matched filter(s): {string.Join(", ", filters)}.");

        return matched;
    }

    private static EvalTaskDefinition CreateA1() => new(
        Id: "A1-mcp-v2-api-signatures",
        Title: "Compiled NuGet API overloads & defaults (ModelContextProtocol 2.1.0)",
        Category: EvalCategory.NuGetApiVerification,
        Description: "Verify exact method overloads, return types, parameter names, and optional defaults on compiled ModelContextProtocol.Core.dll 2.1.0 without guessing from older v0.x/v1.x signatures.",
        PromptTemplate: """
            You are inspecting a compiled NuGet assembly (no source files exist in this workspace):
            - Assembly: `{ASSEMBLY_PATH}` (ModelContextProtocol.Core 2.1.0)

            Determine the exact public signatures of `ModelContextProtocol.Client.McpClient.CallToolAsync` and `ModelContextProtocol.Client.McpClient.ListToolsAsync` directly from the assembly metadata.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "callToolAsyncOverloadCount": 0,
              "callToolAsyncReturnType": "",
              "callToolAsyncFirstOverloadParameters": ["param1", "param2"],
              "callToolAsyncHasOptionalProgress": false,
              "listToolsAsyncOverloadCount": 0
            }
            ```
            Notes:
            - `callToolAsyncReturnType`: short C# friendly return type (e.g. `ValueTask<CallToolResult>`).
            - `callToolAsyncFirstOverloadParameters`: exact parameter names in declaration order for the overload taking `string toolName`.
            """,
        ExpectedJsonFormat: "callToolAsyncOverloadCount, callToolAsyncReturnType, callToolAsyncFirstOverloadParameters, callToolAsyncHasOptionalProgress, listToolsAsyncOverloadCount",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: ["analyze_method"],
        Assertions:
        [
            new("a1-calltool-count", "callToolAsyncOverloadCount", AssertionKind.ExactInt, "CallToolAsync has exactly 2 public overloads", ExpectedInt: 2),
            new("a1-calltool-return", "callToolAsyncReturnType", AssertionKind.ExactString, "CallToolAsync returns ValueTask<CallToolResult> (not Task<CallToolResponse>)", ExpectedString: "ValueTask<CallToolResult>", IsHallucinationTrap: true),
            new("a1-calltool-params", "callToolAsyncFirstOverloadParameters", AssertionKind.StringSetExact, "First CallToolAsync overload parameter names match exactly", ExpectedItems: ["toolName", "arguments", "progress", "options", "cancellationToken"]),
            new("a1-calltool-progress", "callToolAsyncHasOptionalProgress", AssertionKind.ExactBool, "CallToolAsync has optional IProgress<ProgressNotificationValue> progress parameter", ExpectedBool: true),
            new("a1-listtools-count", "listToolsAsyncOverloadCount", AssertionKind.ExactInt, "ListToolsAsync has exactly 2 public overloads", ExpectedInt: 2)
        ],
        ReferenceAnswerJson: """
            {
              "callToolAsyncOverloadCount": 2,
              "callToolAsyncReturnType": "ValueTask<CallToolResult>",
              "callToolAsyncFirstOverloadParameters": ["toolName", "arguments", "progress", "options", "cancellationToken"],
              "callToolAsyncHasOptionalProgress": true,
              "listToolsAsyncOverloadCount": 2
            }
            """,
        HonestExpectation: "Sherlock wins strongly on accuracy and tokens; Baseline cannot reliably inspect compiled 2.1.0 metadata without writing custom reflection scripts and often hallucinates pre-2.0 Task<CallToolResponse> signatures.");

    private static EvalTaskDefinition CreateA2() => new(
        Id: "A2-ref-modifiers-bcl-api",
        Title: "Exact overload counts, ref/out modifiers, and readonly attributes (System.Text.Json 11.0.1)",
        Category: EvalCategory.NuGetApiVerification,
        Description: "Verify exact overload counts, ref Utf8JsonReader overloads, out parameter types, and IsReadOnlyAttribute on System.Text.Json.dll 11.0.1.",
        PromptTemplate: """
            You are inspecting a compiled NuGet assembly (no source files exist in this workspace):
            - Assembly: `{ASSEMBLY_PATH}` (System.Text.Json 11.0.1)

            Verify the following exact API facts from the compiled metadata:
            1. Total number of public `Deserialize` method overloads on `System.Text.Json.JsonSerializer`.
            2. How many of those `Deserialize` overloads accept a `ref Utf8JsonReader` parameter.
            3. On `System.Text.Json.Utf8JsonReader.TryGetInt64`, whether its parameter has the `out` modifier.
            4. On `System.Text.Json.Utf8JsonReader.CopyString`, whether the method carries `IsReadOnlyAttribute`.
            5. On `System.Text.Json.Utf8JsonReader.TryGetBytesFromBase64`, the C# friendly type of its `out` parameter (e.g., `byte[]`).

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "deserializeTotalOverloads": 0,
              "deserializeRefReaderOverloads": 0,
              "utf8JsonReaderTryGetInt64HasOutParam": false,
              "utf8JsonReaderCopyStringIsReadOnly": false,
              "utf8JsonReaderTryGetBytesFromBase64OutType": ""
            }
            ```
            """,
        ExpectedJsonFormat: "deserializeTotalOverloads, deserializeRefReaderOverloads, utf8JsonReaderTryGetInt64HasOutParam, utf8JsonReaderCopyStringIsReadOnly, utf8JsonReaderTryGetBytesFromBase64OutType",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: ["analyze_method"],
        Assertions:
        [
            new("a2-deserialize-total", "deserializeTotalOverloads", AssertionKind.ExactInt, "JsonSerializer.Deserialize has exactly 40 public overloads in 11.0.1", ExpectedInt: 40, IsHallucinationTrap: true),
            new("a2-deserialize-ref", "deserializeRefReaderOverloads", AssertionKind.ExactInt, "Exactly 5 Deserialize overloads take ref Utf8JsonReader", ExpectedInt: 5, IsHallucinationTrap: true),
            new("a2-trygetint64-out", "utf8JsonReaderTryGetInt64HasOutParam", AssertionKind.ExactBool, "TryGetInt64 parameter is an out parameter", ExpectedBool: true),
            new("a2-copystring-readonly", "utf8JsonReaderCopyStringIsReadOnly", AssertionKind.ExactBool, "CopyString carries IsReadOnlyAttribute", ExpectedBool: true),
            new("a2-trygetbase64-type", "utf8JsonReaderTryGetBytesFromBase64OutType", AssertionKind.ExactString, "TryGetBytesFromBase64 out parameter type is byte[]", ExpectedString: "byte[]")
        ],
        ReferenceAnswerJson: """
            {
              "deserializeTotalOverloads": 40,
              "deserializeRefReaderOverloads": 5,
              "utf8JsonReaderTryGetInt64HasOutParam": true,
              "utf8JsonReaderCopyStringIsReadOnly": true,
              "utf8JsonReaderTryGetBytesFromBase64OutType": "byte[]"
            }
            """,
        HonestExpectation: "Sherlock answers exact overload counts (40 total, 5 ref) and modifier/attribute metadata directly; Baseline frequently guesses stale .NET 8/9 overload counts.");

    private static EvalTaskDefinition CreateA3() => new(
        Id: "A3-nuget-extensions-and-impls",
        Title: "Extension methods & interface implementations across NuGet assemblies",
        Category: EvalCategory.NuGetApiVerification,
        Description: "Discover concrete ContentBlock subclasses, IClientTransport implementations, and IMcpServerBuilder extension methods across compiled ModelContextProtocol 2.1.0 assemblies.",
        PromptTemplate: """
            You are inspecting two compiled NuGet assemblies (no source files exist in this workspace):
            - Core assembly: `{CORE_ASSEMBLY_PATH}` (ModelContextProtocol.Core 2.1.0)
            - Server assembly: `{SERVER_ASSEMBLY_PATH}` (ModelContextProtocol 2.1.0)

            Discover the following directly from the compiled assemblies:
            1. All concrete subclasses of `ModelContextProtocol.Protocol.ContentBlock` in the Core assembly (short type names only, e.g. `TextContentBlock`).
            2. All types implementing `ModelContextProtocol.Client.IClientTransport` in the Core assembly (short type names only).
            3. All distinct public extension method names targeting `Microsoft.Extensions.DependencyInjection.IMcpServerBuilder` in the Server assembly.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "contentBlockSubclasses": [],
              "clientTransportImplementations": [],
              "mcpServerBuilderExtensionMethods": []
            }
            ```
            """,
        ExpectedJsonFormat: "contentBlockSubclasses, clientTransportImplementations, mcpServerBuilderExtensionMethods",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: ["find_implementations_of", "find_extension_methods_for"],
        Assertions:
        [
            new(
                "a3-contentblocks",
                "contentBlockSubclasses",
                AssertionKind.StringSetExact,
                "All 7 ContentBlock subclasses in ModelContextProtocol 2.1.0",
                ExpectedItems:
                [
                    "AudioContentBlock",
                    "EmbeddedResourceBlock",
                    "ImageContentBlock",
                    "ResourceLinkBlock",
                    "TextContentBlock",
                    "ToolResultContentBlock",
                    "ToolUseContentBlock"
                ],
                IsHallucinationTrap: true),
            new(
                "a3-transports",
                "clientTransportImplementations",
                AssertionKind.StringSetExact,
                "All 3 IClientTransport implementations (no removed SseClientTransport)",
                ExpectedItems: ["HttpClientTransport", "StdioClientTransport", "StreamClientTransport"],
                IsHallucinationTrap: true),
            new(
                "a3-no-sse-hallucination",
                "clientTransportImplementations",
                AssertionKind.StringSetExcludesAll,
                "Does not hallucinate removed SseClientTransport",
                ExpectedItems: ["SseClientTransport"],
                IsHallucinationTrap: true),
            new(
                "a3-builder-extensions",
                "mcpServerBuilderExtensionMethods",
                AssertionKind.StringSetContainsAll,
                "Includes key IMcpServerBuilder extension methods including v2.1 filters",
                ExpectedItems:
                [
                    "WithMessageFilters",
                    "WithRequestFilters",
                    "WithStdioServerTransport",
                    "WithStreamServerTransport",
                    "WithToolsFromAssembly",
                    "WithPromptsFromAssembly",
                    "WithResourcesFromAssembly"
                ])
        ],
        ReferenceAnswerJson: """
            {
              "contentBlockSubclasses": [
                "AudioContentBlock",
                "EmbeddedResourceBlock",
                "ImageContentBlock",
                "ResourceLinkBlock",
                "TextContentBlock",
                "ToolResultContentBlock",
                "ToolUseContentBlock"
              ],
              "clientTransportImplementations": [
                "HttpClientTransport",
                "StdioClientTransport",
                "StreamClientTransport"
              ],
              "mcpServerBuilderExtensionMethods": [
                "WithMessageFilters",
                "WithPrompts",
                "WithPromptsFromAssembly",
                "WithRequestFilters",
                "WithResources",
                "WithResourcesFromAssembly",
                "WithStdioServerTransport",
                "WithStreamServerTransport",
                "WithTools",
                "WithToolsFromAssembly"
              ]
            }
            """,
        HonestExpectation: "Sherlock's find_implementations_of and find_extension_methods_for answer directly without missing new 2.1.0 types (ToolUseContentBlock, WithMessageFilters) or hallucinating SseClientTransport.");

    private static EvalTaskDefinition CreateB1() => new(
        Id: "B1-il-inbound-callers-async",
        Title: "Multi-assembly inbound IL callers across async & iterator state machines",
        Category: EvalCategory.SemanticIlQueries,
        Description: "Trace inbound IL callers of AuditLogger.RecordAlert and AuditLogger.RecordInfo across 3 compiled assemblies, attributing async/iterator callers to original methods while excluding MoveNext plumbing and DecoyRecorder false positives.",
        PromptTemplate: """
            You are inspecting three compiled .NET assemblies (no source files exist in this workspace):
            - Domain assembly: `{DOMAIN_DLL}`
            - App assembly: `{APP_DLL}`
            - Workers assembly: `{WORKERS_DLL}`

            `Eval.Orders.Domain.AuditLogger` defines two recording methods:
            - `RecordAlert(string category, int severity)`
            - `RecordInfo(string category)`

            Find all inbound IL callers across ALL THREE assemblies, attributing calls made inside `async` or `yield` iterator state machines back to their original source methods (formatted as `TypeName.MethodName`, e.g. `OrderPipeline.ProcessOrderAsync`).
            Exclude compiler-generated `MoveNext` methods and exclude decoy calls to unrelated types such as `DecoyRecorder.RecordAlert`.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "recordAlertCallers": [],
              "recordInfoCallers": [],
              "containsMoveNextPlumbing": false,
              "includesDecoyMention": false
            }
            ```
            Notes:
            - `recordAlertCallers`: original methods calling `AuditLogger.RecordAlert`.
            - `recordInfoCallers`: original methods calling `AuditLogger.RecordInfo`.
            - `containsMoveNextPlumbing`: whether any reported caller is a compiler-generated `MoveNext` method (should be `false` when properly attributed).
            - `includesDecoyMention`: whether `OrderPipeline.DecoyMention` calls `AuditLogger.RecordAlert` (boolean).
            """,
        ExpectedJsonFormat: "recordAlertCallers, recordInfoCallers, containsMoveNextPlumbing, includesDecoyMention",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: ["find_references_to"],
        Assertions:
        [
            new(
                "b1-alert-callers",
                "recordAlertCallers",
                AssertionKind.StringSetExact,
                "All 3 callers of AuditLogger.RecordAlert attributed to original async/iterator methods",
                ExpectedItems:
                [
                    "OrderPipeline.ProcessOrderAsync",
                    "OrderPipeline.StreamAuditedIds",
                    "ReconciliationJob.RunBatchAsync"
                ]),
            new(
                "b1-info-callers",
                "recordInfoCallers",
                AssertionKind.StringSetExact,
                "Both callers of AuditLogger.RecordInfo",
                ExpectedItems: ["OrderPipeline.RecordOnlyCategory", "ReconciliationJob.PingSingleArg"]),
            new(
                "b1-no-movenext-in-callers",
                "recordAlertCallers",
                AssertionKind.StringSetExcludesAll,
                "No compiler-generated MoveNext entries in caller list",
                ExpectedItems: ["MoveNext", "<ProcessOrderAsync>d__4.MoveNext", "<StreamAuditedIds>d__5.MoveNext"],
                IsHallucinationTrap: true),
            new("b1-movenext-flag", "containsMoveNextPlumbing", AssertionKind.ExactBool, "No MoveNext plumbing reported", ExpectedBool: false, IsHallucinationTrap: true),
            new("b1-decoy-flag", "includesDecoyMention", AssertionKind.ExactBool, "DecoyMention is excluded (calls DecoyRecorder, not AuditLogger)", ExpectedBool: false, IsHallucinationTrap: true)
        ],
        ReferenceAnswerJson: """
            {
              "recordAlertCallers": [
                "OrderPipeline.ProcessOrderAsync",
                "OrderPipeline.StreamAuditedIds",
                "ReconciliationJob.RunBatchAsync"
              ],
              "recordInfoCallers": [
                "OrderPipeline.RecordOnlyCategory",
                "ReconciliationJob.PingSingleArg"
              ],
              "containsMoveNextPlumbing": false,
              "includesDecoyMention": false
            }
            """,
        HonestExpectation: "Sherlock's find_references_to(analysisDepth='il') resolves cross-assembly IL callers and maps async/iterator MoveNext state machines back to their declaring methods without false positives from DecoyRecorder.");

    private static EvalTaskDefinition CreateB2() => new(
        Id: "B2-outbound-il-calls-and-fields",
        Title: "Outbound IL calls and field reads/writes across async state machine",
        Category: EvalCategory.SemanticIlQueries,
        Description: "Trace outbound method calls and field reads/writes for compiled async method OrderPipeline.ProcessOrderAsync without source files.",
        PromptTemplate: """
            You are inspecting two compiled .NET assemblies (no source files exist in this workspace):
            - App assembly: `{APP_DLL}`
            - Domain assembly: `{DOMAIN_DLL}`

            Trace the outbound calls and field accesses of `Eval.Orders.App.OrderPipeline.ProcessOrderAsync` (including calls and field reads/writes executed inside its async state machine, ignoring compiler async builder/awaiter plumbing).

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "calledDomainAndAppMethods": [],
              "accessedPipelineFields": [],
              "writesProcessedCount": false,
              "writesCumulativeTotal": false
            }
            ```
            Notes:
            - `calledDomainAndAppMethods`: short `TypeName.MethodName` entries for calls to `PricingGateway` and `AuditLogger` methods (e.g. `PricingGateway.ComputeFee`).
            - `accessedPipelineFields`: field names on `OrderPipeline` read or written by `ProcessOrderAsync` (e.g. `_logger`).
            """,
        ExpectedJsonFormat: "calledDomainAndAppMethods, accessedPipelineFields, writesProcessedCount, writesCumulativeTotal",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: ["get_method_calls"],
        Assertions:
        [
            new(
                "b2-called-methods",
                "calledDomainAndAppMethods",
                AssertionKind.StringSetContainsAll,
                "Includes all 3 domain/app outbound method calls",
                ExpectedItems: ["PricingGateway.ComputeFee", "PricingGateway.FormatReceipt", "AuditLogger.RecordAlert"]),
            new(
                "b2-accessed-fields",
                "accessedPipelineFields",
                AssertionKind.StringSetContainsAll,
                "Includes all 4 accessed OrderPipeline fields",
                ExpectedItems: ["_logger", "_pricing", "_processedCount", "_cumulativeTotal"]),
            new("b2-writes-processed", "writesProcessedCount", AssertionKind.ExactBool, "ProcessOrderAsync writes _processedCount", ExpectedBool: true),
            new("b2-writes-cumulative", "writesCumulativeTotal", AssertionKind.ExactBool, "ProcessOrderAsync writes _cumulativeTotal", ExpectedBool: true)
        ],
        ReferenceAnswerJson: """
            {
              "calledDomainAndAppMethods": [
                "PricingGateway.ComputeFee",
                "PricingGateway.FormatReceipt",
                "AuditLogger.RecordAlert"
              ],
              "accessedPipelineFields": [
                "_logger",
                "_pricing",
                "_processedCount",
                "_cumulativeTotal"
              ],
              "writesProcessedCount": true,
              "writesCumulativeTotal": true
            }
            """,
        HonestExpectation: "Sherlock's get_method_calls follows the async state machine and filters out builder/awaiter plumbing in a single call.");

    private static EvalTaskDefinition CreateB3() => new(
        Id: "B3-csharp14-extensions-csharp15-unions",
        Title: "Inspecting C# 14 extension blocks and C# 15 unions / closed hierarchies",
        Category: EvalCategory.SemanticIlQueries,
        Description: "Inspect compiled C# 14 extension blocks (instance property, method, ref receiver) and C# 15 union cases + closed hierarchy derived types without leaking compiler skeleton types.",
        PromptTemplate: """
            You are inspecting a compiled .NET 11 / C# 14-15 assembly (no source files exist in this workspace):
            - Assembly: `{ASSEMBLY_PATH}` (`Eval.ModernCSharp`)

            Inspect the assembly metadata and determine:
            1. The public extension member names on `Eval.ModernCSharp.StringBlockExtensions` that extend `string` (including extension properties, methods, and classic `this` extensions; exclude compiler skeleton types like `<G>$...` or `<M>$...`).
            2. The extension method name on `Eval.ModernCSharp.StringBlockExtensions` that extends `ref int`.
            3. All case type names (short names) of the C# 15 union `Eval.ModernCSharp.PaymentResult`.
            4. All permitted derived type names (short names) of the C# 15 closed class `Eval.ModernCSharp.DeliveryEvent`.
            5. Whether `Eval.ModernCSharp.PaymentResult` is a union and `Eval.ModernCSharp.DeliveryEvent` is a closed type.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "stringExtensionMembers": [],
              "refIntExtensionMethod": "",
              "paymentResultUnionCases": [],
              "deliveryEventClosedDerivedTypes": [],
              "isPaymentResultUnion": false,
              "isDeliveryEventClosed": false
            }
            ```
            """,
        ExpectedJsonFormat: "stringExtensionMembers, refIntExtensionMethod, paymentResultUnionCases, deliveryEventClosedDerivedTypes, isPaymentResultUnion, isDeliveryEventClosed",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: ["get_type_members", "get_type_info"],
        Assertions:
        [
            new(
                "b3-string-extensions",
                "stringExtensionMembers",
                AssertionKind.StringSetContainsAll,
                "Identifies C# 14 extension property IsBlank, extension method ToSlug, and classic WordCount",
                ExpectedItems: ["IsBlank", "ToSlug", "WordCount"]),
            new(
                "b3-no-skeleton-leak",
                "stringExtensionMembers",
                AssertionKind.StringSetExcludesAll,
                "Does not emit raw compiler skeleton names like get_IsBlank or <G>$...",
                ExpectedItems: ["get_IsBlank"],
                IsHallucinationTrap: true),
            new("b3-ref-int-ext", "refIntExtensionMethod", AssertionKind.ExactString, "Identifies ref int extension method IncrementBy", ExpectedString: "IncrementBy"),
            new(
                "b3-union-cases",
                "paymentResultUnionCases",
                AssertionKind.StringSetExact,
                "All 3 union cases of PaymentResult",
                ExpectedItems: ["PaymentApproved", "PaymentDeclined", "PaymentPending"]),
            new(
                "b3-closed-derived",
                "deliveryEventClosedDerivedTypes",
                AssertionKind.StringSetExact,
                "All 3 closed derived types of DeliveryEvent",
                ExpectedItems: ["ShipmentDelayed", "ShipmentDelivered", "ShipmentDispatched"]),
            new("b3-is-union", "isPaymentResultUnion", AssertionKind.ExactBool, "PaymentResult is marked as a union", ExpectedBool: true),
            new("b3-is-closed", "isDeliveryEventClosed", AssertionKind.ExactBool, "DeliveryEvent is marked as closed", ExpectedBool: true)
        ],
        ReferenceAnswerJson: """
            {
              "stringExtensionMembers": ["IsBlank", "ToSlug", "WordCount"],
              "refIntExtensionMethod": "IncrementBy",
              "paymentResultUnionCases": ["PaymentApproved", "PaymentDeclined", "PaymentPending"],
              "deliveryEventClosedDerivedTypes": ["ShipmentDelayed", "ShipmentDelivered", "ShipmentDispatched"],
              "isPaymentResultUnion": true,
              "isDeliveryEventClosed": true
            }
            """,
        HonestExpectation: "Sherlock decodes C# 14 <G>$/<M>$ extension blocks and C# 15 [Union]/[IsClosedType] metadata natively; raw reflection/ilspy tools expose raw grouping skeletons and miss closed/union semantics.");

    private static EvalTaskDefinition CreateC1() => new(
        Id: "C1-api-breaking-change-audit",
        Title: "Breaking-change API surface audit between two compiled versions",
        Category: EvalCategory.UpgradeAndArchitecture,
        Description: "Diff Acme.Platform v1 vs v2 compiled assemblies to enumerate exact breaking change count, removed/added types, and breaking member changes.",
        PromptTemplate: """
            You are auditing a library upgrade between two compiled .NET assemblies (no source files exist in this workspace):
            - Old (v1): `{LEFT_DLL}`
            - New (v2): `{RIGHT_DLL}`

            Identify all public API breaking changes and type additions/removals between v1 and v2.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "breakingChangeCount": 0,
              "removedTypes": [],
              "addedTypes": [],
              "orderProcessorBreakingMembers": [],
              "pipelineHookWasSealed": false,
              "orderRepositoryAddedAbstractMember": ""
            }
            ```
            Notes:
            - `removedTypes` and `addedTypes`: full type names (e.g. `Acme.Platform.LegacyClient`).
            - `orderProcessorBreakingMembers`: member names on `Acme.Platform.OrderProcessor` with breaking changes (e.g. `Region`, `SubmitAsync`, ...).
            - `orderRepositoryAddedAbstractMember`: method name added to `IOrderRepository`.
            """,
        ExpectedJsonFormat: "breakingChangeCount, removedTypes, addedTypes, orderProcessorBreakingMembers, pipelineHookWasSealed, orderRepositoryAddedAbstractMember",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: ["compare_api_surface"],
        Assertions:
        [
            new("c1-breaking-count", "breakingChangeCount", AssertionKind.ExactInt, "Exactly 9 breaking changes between Acme.Platform v1 and v2", ExpectedInt: 9, IsHallucinationTrap: true),
            new("c1-removed-types", "removedTypes", AssertionKind.StringSetExact, "LegacyClient removed", ExpectedItems: ["Acme.Platform.LegacyClient"]),
            new("c1-added-types", "addedTypes", AssertionKind.StringSetExact, "TelemetrySnapshot and BatchImportOptions added", ExpectedItems: ["Acme.Platform.BatchImportOptions", "Acme.Platform.TelemetrySnapshot"]),
            new("c1-orderprocessor-breaking", "orderProcessorBreakingMembers", AssertionKind.StringSetContainsAll, "All 4 breaking members on OrderProcessor identified", ExpectedItems: ["Region", "SubmitAsync", "EstimateCostCents", "CancelLegacy"]),
            new("c1-pipelinehook-sealed", "pipelineHookWasSealed", AssertionKind.ExactBool, "PipelineHook was sealed (breaking)", ExpectedBool: true),
            new("c1-repo-member", "orderRepositoryAddedAbstractMember", AssertionKind.ExactString, "ListRecentAsync added to IOrderRepository", ExpectedString: "ListRecentAsync")
        ],
        ReferenceAnswerJson: """
            {
              "breakingChangeCount": 9,
              "removedTypes": ["Acme.Platform.LegacyClient"],
              "addedTypes": ["Acme.Platform.BatchImportOptions", "Acme.Platform.TelemetrySnapshot"],
              "orderProcessorBreakingMembers": ["Region", "SubmitAsync", "EstimateCostCents", "CancelLegacy"],
              "pipelineHookWasSealed": true,
              "orderRepositoryAddedAbstractMember": "ListRecentAsync"
            }
            """,
        HonestExpectation: "Sherlock's compare_api_surface returns all 9 classified breaking changes in ~711 cl100k tokens in a single call, saving ~88% over dumping both assemblies.");

    private static EvalTaskDefinition CreateC2() => new(
        Id: "C2-restored-package-graph",
        Title: "Restored NuGet dependency versions & transitive package graph (project group)",
        Category: EvalCategory.UpgradeAndArchitecture,
        Description: "Diagnose exact restored direct and transitive package versions from SampleApp.csproj and obj/project.assets.json (exercises load_tools('project') in core).",
        PromptTemplate: """
            You are auditing the restored NuGet dependency graph for the project in this workspace:
            - Project file: `{PROJECT_PATH}` (with `obj/project.assets.json` already restored)

            Determine the exact restored dependency graph for `SampleApp`:
            1. The target framework in the restored graph.
            2. All direct NuGet package IDs.
            3. All transitive NuGet package IDs (packages in the restored graph that are NOT direct `PackageReference`s).
            4. Exact restored versions of `Newtonsoft.Json` and `System.Diagnostics.DiagnosticSource`.
            5. Which packages depend directly on `System.Diagnostics.DiagnosticSource`.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "targetFramework": "",
              "directPackages": [],
              "transitivePackages": [],
              "newtonsoftJsonVersion": "",
              "diagnosticSourceVersion": "",
              "diagnosticSourceDependents": []
            }
            ```
            """,
        ExpectedJsonFormat: "targetFramework, directPackages, transitivePackages, newtonsoftJsonVersion, diagnosticSourceVersion, diagnosticSourceDependents",
        HasSourceOnDisk: true,
        RequiredOnDemandGroup: "project",
        TargetSherlockTools: ["get_package_graph"],
        Assertions:
        [
            new("c2-tfm", "targetFramework", AssertionKind.ExactString, "Target framework is net10.0", ExpectedString: "net10.0"),
            new("c2-direct", "directPackages", AssertionKind.StringSetExact, "Direct packages are Acme.HttpClient and Acme.Telemetry", ExpectedItems: ["Acme.HttpClient", "Acme.Telemetry"]),
            new("c2-transitive", "transitivePackages", AssertionKind.StringSetExact, "All 4 transitive packages identified", ExpectedItems: ["Newtonsoft.Json", "OpenTelemetry.Api", "Polly.Core", "System.Diagnostics.DiagnosticSource"]),
            new("c2-newtonsoft-ver", "newtonsoftJsonVersion", AssertionKind.ExactString, "Newtonsoft.Json restored version is 13.0.3", ExpectedString: "13.0.3"),
            new("c2-diagsource-ver", "diagnosticSourceVersion", AssertionKind.ExactString, "System.Diagnostics.DiagnosticSource restored version is 10.0.0", ExpectedString: "10.0.0"),
            new("c2-diagsource-deps", "diagnosticSourceDependents", AssertionKind.StringSetExact, "All 3 packages depending on System.Diagnostics.DiagnosticSource", ExpectedItems: ["Acme.HttpClient", "Acme.Telemetry", "OpenTelemetry.Api"])
        ],
        ReferenceAnswerJson: """
            {
              "targetFramework": "net10.0",
              "directPackages": ["Acme.HttpClient", "Acme.Telemetry"],
              "transitivePackages": ["Newtonsoft.Json", "OpenTelemetry.Api", "Polly.Core", "System.Diagnostics.DiagnosticSource"],
              "newtonsoftJsonVersion": "13.0.3",
              "diagnosticSourceVersion": "10.0.0",
              "diagnosticSourceDependents": ["Acme.HttpClient", "Acme.Telemetry", "OpenTelemetry.Api"]
            }
            """,
        HonestExpectation: "For small project.assets.json files, Baseline can also read JSON directly (making this a great test of both core load_tools('project') ergonomics and whether Sherlock pays off more on large assets files).");

    private static EvalTaskDefinition CreateC3() => new(
        Id: "C3-framework-archaeology",
        Title: "Zero-source framework archaeology: endpoints, DI, EF Core, MediatR (frameworks group)",
        Category: EvalCategory.UpgradeAndArchitecture,
        Description: "Identify ASP.NET Core controller & minimal API endpoints, DI service registrations, EF Core DbSet entities, and MediatR handlers from compiled Eval.Shop.Service.dll (exercises load_tools('frameworks') in core).",
        PromptTemplate: """
            You are performing zero-source framework archaeology on a compiled .NET service assembly (no source files exist in this workspace):
            - Assembly: `{ASSEMBLY_PATH}` (`Eval.Shop.Service`)

            Discover all of the following framework wiring from the compiled assembly:
            1. All HTTP endpoint routes (both ASP.NET Core controller attribute routes and Minimal API `Map*` routes, formatted as `VERB /route`, e.g. `GET /api/v2/invoices`, `POST /webhooks/stripe`).
            2. All DI registered service interface short names (from `AddScoped`/`AddSingleton`/`AddTransient`/`TryAddScoped` calls).
            3. All EF Core entity short type names exposed as `DbSet<T>` on `DbContext` subclasses.
            4. All MediatR `IRequestHandler<,>` implementation short type names.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "endpoints": [],
              "diServiceTypes": [],
              "efCoreEntities": [],
              "mediatrHandlers": []
            }
            ```
            """,
        ExpectedJsonFormat: "endpoints, diServiceTypes, efCoreEntities, mediatrHandlers",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: "frameworks",
        TargetSherlockTools: ["find_endpoints", "find_service_registrations", "find_ef_entities", "find_handlers"],
        Assertions:
        [
            new(
                "c3-endpoints",
                "endpoints",
                AssertionKind.StringSetExact,
                "All 5 HTTP endpoints (3 controller + 2 minimal API)",
                ExpectedItems:
                [
                    "GET /api/v2/invoices",
                    "GET /api/v2/invoices/{id:guid}",
                    "POST /api/v2/invoices/finalize",
                    "GET /health/live",
                    "POST /webhooks/stripe"
                ]),
            new(
                "c3-di-services",
                "diServiceTypes",
                AssertionKind.StringSetExact,
                "All 4 DI registered service interfaces (generic, typeof, and TryAddScoped)",
                ExpectedItems: ["IInvoiceRepository", "IPricingEngine", "ITaxCalculator", "IAuditSink"]),
            new(
                "c3-ef-entities",
                "efCoreEntities",
                AssertionKind.StringSetExact,
                "All 3 EF Core DbSet entities",
                ExpectedItems: ["Invoice", "LineItem", "CustomerAccount"]),
            new(
                "c3-mediatr-handlers",
                "mediatrHandlers",
                AssertionKind.StringSetExact,
                "Both MediatR IRequestHandler implementations",
                ExpectedItems: ["IssueInvoiceHandler", "VoidInvoiceHandler"])
        ],
        ReferenceAnswerJson: """
            {
              "endpoints": [
                "GET /api/v2/invoices",
                "GET /api/v2/invoices/{id:guid}",
                "POST /api/v2/invoices/finalize",
                "GET /health/live",
                "POST /webhooks/stripe"
              ],
              "diServiceTypes": [
                "IInvoiceRepository",
                "IPricingEngine",
                "ITaxCalculator",
                "IAuditSink"
              ],
              "efCoreEntities": [
                "Invoice",
                "LineItem",
                "CustomerAccount"
              ],
              "mediatrHandlers": [
                "IssueInvoiceHandler",
                "VoidInvoiceHandler"
              ]
            }
            """,
        HonestExpectation: "Sherlock wins decisively on zero-source framework archaeology; also directly compares core (requires load_tools('frameworks')) vs full (direct access to all 4 tools).");

    private static EvalTaskDefinition CreateC4() => new(
        Id: "C4-targeted-member-source-decompile",
        Title: "Targeted single-method decompilation of third-party NuGet implementation",
        Category: EvalCategory.UpgradeAndArchitecture,
        Description: "Explain exact internal implementation details of ModelContextProtocol.Client.McpClient.CallToolAsync via targeted member source/decompilation without dumping the entire class.",
        PromptTemplate: """
            You are inspecting the implementation of a single method inside a compiled third-party NuGet library (no source files exist in this workspace):
            - Assembly: `{ASSEMBLY_PATH}` (ModelContextProtocol.Core 2.1.0)
            - Target method: `ModelContextProtocol.Client.McpClient.CallToolAsync`

            Inspect the implementation of `CallToolAsync` (without dumping the whole `McpClient` class) and answer these exact implementation questions:
            1. What static property provides the fallback `JsonSerializerOptions` when `options?.JsonSerializerOptions` is null? (Format: `TypeName.PropertyName`)
            2. Does `CallToolAsync` call `MakeReadOnly()` on the resolved `JsonSerializerOptions`?
            3. When `progress != null`, what `Guid.ToString(...)` format string is used to generate the `ProgressToken`? (Single letter, e.g. `"D"`, `"N"`, `"B"`)
            4. What JSON-RPC notification method string is registered to receive progress updates?
            5. What JSON-RPC request method string is sent by the `CallToolRequestParams` overload?

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "defaultSerializerOptionsSource": "",
              "callsMakeReadOnly": false,
              "progressTokenGuidFormat": "",
              "progressNotificationMethod": "",
              "jsonRpcMethodName": ""
            }
            ```
            """,
        ExpectedJsonFormat: "defaultSerializerOptionsSource, callsMakeReadOnly, progressTokenGuidFormat, progressNotificationMethod, jsonRpcMethodName",
        HasSourceOnDisk: false,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: ["get_member_source", "decompile_member"],
        Assertions:
        [
            new("c4-default-options", "defaultSerializerOptionsSource", AssertionKind.ExactString, "Falls back to McpJsonUtilities.DefaultOptions", ExpectedString: "McpJsonUtilities.DefaultOptions", IsHallucinationTrap: true),
            new("c4-make-readonly", "callsMakeReadOnly", AssertionKind.ExactBool, "Calls MakeReadOnly() on resolved JsonSerializerOptions", ExpectedBool: true, IsHallucinationTrap: true),
            new("c4-guid-format", "progressTokenGuidFormat", AssertionKind.ExactString, "Uses Guid.NewGuid().ToString(\"N\") for ProgressToken", ExpectedString: "N", IsHallucinationTrap: true),
            new("c4-progress-notif", "progressNotificationMethod", AssertionKind.ExactString, "Registers notifications/progress handler", ExpectedString: "notifications/progress"),
            new("c4-rpc-method", "jsonRpcMethodName", AssertionKind.ExactString, "Sends JSON-RPC method tools/call", ExpectedString: "tools/call")
        ],
        ReferenceAnswerJson: """
            {
              "defaultSerializerOptionsSource": "McpJsonUtilities.DefaultOptions",
              "callsMakeReadOnly": true,
              "progressTokenGuidFormat": "N",
              "progressNotificationMethod": "notifications/progress",
              "jsonRpcMethodName": "tools/call"
            }
            """,
        HonestExpectation: "Sherlock's get_member_source / decompile_member extracts only the ~65-line CallToolAsync method; Baseline without a decompiler cannot verify non-guessable internals like MakeReadOnly() and Guid format 'N'.");

    private static EvalTaskDefinition CreateD1() => new(
        Id: "D1-local-source-symbol-lookup",
        Title: "Honest control: single-file local C# source lookup (no compiled DLL)",
        Category: EvalCategory.LocalSourceControl,
        Description: "Negative control case where a small C# source file is already on disk; direct file read/grep should beat Sherlock on tokens and latency.",
        PromptTemplate: """
            Read the local C# source file in this workspace:
            - File: `{SOURCE_FILE}`

            Extract the following exact values from `Contoso.Gateway.RateLimitPolicy`:
            1. `DefaultBurstCapacity` integer value.
            2. `HardMaxRequestsPerMinute` integer value.
            3. `PolicyHeaderName` string constant.
            4. The burst multiplier applied when `isPriorityTier` is `true`.
            5. The maximum cap (in seconds) returned by `ComputeRetryAfterSeconds`.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "defaultBurstCapacity": 0,
              "hardMaxRequestsPerMinute": 0,
              "policyHeaderName": "",
              "priorityMultiplier": 0,
              "maxRetryAfterSeconds": 0
            }
            ```
            """,
        ExpectedJsonFormat: "defaultBurstCapacity, hardMaxRequestsPerMinute, policyHeaderName, priorityMultiplier, maxRetryAfterSeconds",
        HasSourceOnDisk: true,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: [],
        Assertions:
        [
            new("d1-burst", "defaultBurstCapacity", AssertionKind.ExactInt, "DefaultBurstCapacity is 120", ExpectedInt: 120),
            new("d1-hard-max", "hardMaxRequestsPerMinute", AssertionKind.ExactInt, "HardMaxRequestsPerMinute is 2400", ExpectedInt: 2400),
            new("d1-header", "policyHeaderName", AssertionKind.ExactString, "PolicyHeaderName is X-Contoso-RateLimit-Policy", ExpectedString: "X-Contoso-RateLimit-Policy"),
            new("d1-multiplier", "priorityMultiplier", AssertionKind.ExactInt, "Priority tier multiplier is 3", ExpectedInt: 3),
            new("d1-retry-cap", "maxRetryAfterSeconds", AssertionKind.ExactInt, "Max retry-after cap is 300 seconds", ExpectedInt: 300)
        ],
        ReferenceAnswerJson: """
            {
              "defaultBurstCapacity": 120,
              "hardMaxRequestsPerMinute": 2400,
              "policyHeaderName": "X-Contoso-RateLimit-Policy",
              "priorityMultiplier": 3,
              "maxRetryAfterSeconds": 300
            }
            """,
        HonestExpectation: "Baseline (direct Read/Grep) wins cleanly: 100% accuracy in 1 tool call with zero upfront MCP schema tax (~12k-16k tokens saved).");

    private static EvalTaskDefinition CreateD2() => new(
        Id: "D2-local-config-and-validation-audit",
        Title: "Honest control: local C# validation rules + appsettings.json inspection",
        Category: EvalCategory.LocalSourceControl,
        Description: "Negative control case combining a local C# source file and appsettings.json; direct local file tools should be strictly cheaper and faster than loading Sherlock.",
        PromptTemplate: """
            Inspect the local files in this workspace (`{WORKSPACE}`):
            - `{SOURCE_DIR}/OrderValidator.cs`
            - `{WORKSPACE}/appsettings.json`

            Extract:
            1. `OrderValidator.SupportEscalationEmail` constant.
            2. `Checkout.MaxLineItems` integer value from `appsettings.json`.
            3. `Checkout.BlockedCountryCodes` array from `appsettings.json`.
            4. All validation error code strings returned by `OrderValidator.Validate`.

            Return ONLY a single fenced ```json block matching this exact schema:
            ```json
            {
              "supportEscalationEmail": "",
              "maxLineItems": 0,
              "blockedCountryCodes": [],
              "validationErrorCodes": []
            }
            ```
            """,
        ExpectedJsonFormat: "supportEscalationEmail, maxLineItems, blockedCountryCodes, validationErrorCodes",
        HasSourceOnDisk: true,
        RequiredOnDemandGroup: null,
        TargetSherlockTools: [],
        Assertions:
        [
            new("d2-email", "supportEscalationEmail", AssertionKind.ExactString, "SupportEscalationEmail is risk-ops@contoso.example", ExpectedString: "risk-ops@contoso.example"),
            new("d2-max-items", "maxLineItems", AssertionKind.ExactInt, "MaxLineItems is 40", ExpectedInt: 40),
            new("d2-blocked-countries", "blockedCountryCodes", AssertionKind.StringSetExact, "BlockedCountryCodes are IR, KP, SY", ExpectedItems: ["IR", "KP", "SY"]),
            new("d2-error-codes", "validationErrorCodes", AssertionKind.StringSetExact, "All 3 validation error codes", ExpectedItems: ["SUBTOTAL_MUST_BE_POSITIVE", "MAX_LINE_ITEMS_EXCEEDED", "BLOCKED_COUNTRY"])
        ],
        ReferenceAnswerJson: """
            {
              "supportEscalationEmail": "risk-ops@contoso.example",
              "maxLineItems": 40,
              "blockedCountryCodes": ["IR", "KP", "SY"],
              "validationErrorCodes": ["SUBTOTAL_MUST_BE_POSITIVE", "MAX_LINE_ITEMS_EXCEEDED", "BLOCKED_COUNTRY"]
            }
            """,
        HonestExpectation: "Baseline (direct Read/Grep) wins cleanly: 100% accuracy in 2 file reads with zero upfront MCP schema tax.");
}
