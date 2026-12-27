using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Footprint;

public sealed class PayloadEfficiencyMeasurer(TokenCounter counter)
{
    private static readonly JsonSerializerOptions CompactIgnoreNullJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private const string CanonicalAssemblyPath =
        "/workspace/contoso-platform/src/Contoso.Orders.Api/bin/Release/net10.0/Contoso.Orders.Api.dll";

    private static readonly string[] CanonicalAdditionalAssemblies =
    [
        "/workspace/contoso-platform/src/Contoso.Orders.Domain/bin/Release/net10.0/Contoso.Orders.Domain.dll",
        "/workspace/contoso-platform/src/Contoso.Orders.Infrastructure/bin/Release/net10.0/Contoso.Orders.Infrastructure.dll",
        "/workspace/contoso-platform/src/Contoso.Shared.Abstractions/bin/Release/net10.0/Contoso.Shared.Abstractions.dll"
    ];

    public async Task<PayloadEfficiencyReport> MeasureAsync(
        CorpusLocator corpus,
        CancellationToken cancellationToken = default)
    {
        await using var session = await StdioMcpSession.StartAsync(
            corpus.ServerDllPath,
            ["--profile", "full"],
            cancellationToken).ConfigureAwait(false);

        var projections = await MeasureProjectionsAsync(session, corpus, cancellationToken).ConfigureAwait(false);
        var sourceAndDecompile = await MeasureSourceAndDecompilationAsync(session, corpus, cancellationToken).ConfigureAwait(false);
        var xmlDocs = await MeasureXmlDocsAsync(session, corpus, cancellationToken).ConfigureAwait(false);
        var handleSavings = await MeasureHandleSavingsAsync(session, corpus, cancellationToken).ConfigureAwait(false);
        var apiDiff = await MeasureApiDiffAsync(session, corpus, cancellationToken).ConfigureAwait(false);
        var pagination = await MeasurePaginationAsync(session, corpus, cancellationToken).ConfigureAwait(false);

        var wireAudit = BuildWireDuplicationAudit(
            projections,
            sourceAndDecompile,
            xmlDocs,
            handleSavings,
            apiDiff,
            pagination);

        return new PayloadEfficiencyReport(
            Corpus: corpus.DescribeCorpus(),
            ProjectionComparisons: projections,
            SourceAndDecompilationComparisons: sourceAndDecompile,
            XmlDocComparisons: xmlDocs,
            HandleSavings: handleSavings,
            ApiDiff: apiDiff,
            PaginationComparisons: pagination,
            WireDuplicationAudit: wireAudit);
    }

    internal PayloadEfficiencyReport.HandleSavingsReport ComputeHandleSavings(
        string sampleHandle,
        TokenMetrics openAssemblyResponseText,
        PayloadEfficiencyReport.WirePayloadBreakdown? openAssemblyWireBreakdown = null)
    {
        var openArgsJson = JsonSerializer.Serialize(new
        {
            assemblyPath = CanonicalAssemblyPath,
            additionalAssemblies = CanonicalAdditionalAssemblies
        });

        var rawCallArgsJson = JsonSerializer.Serialize(new
        {
            assemblyPath = CanonicalAssemblyPath,
            additionalAssemblies = CanonicalAdditionalAssemblies,
            typeName = "Contoso.Orders.OrderProcessor",
            kinds = "method"
        });

        var handleCallArgsJson = JsonSerializer.Serialize(new
        {
            assemblyHandle = sampleHandle,
            typeName = "Contoso.Orders.OrderProcessor",
            kinds = "method"
        });

        var openArgsMetrics = counter.Measure(openArgsJson);
        var rawPerCall = counter.Measure(rawCallArgsJson);
        var handlePerCall = counter.Measure(handleCallArgsJson);

        var perCallSavingCl100k = rawPerCall.Cl100kTokens - handlePerCall.Cl100kTokens;
        var perCallSavingO200k = rawPerCall.O200kTokens - handlePerCall.O200kTokens;
        var upfrontOpenCl100k = openArgsMetrics.Cl100kTokens + openAssemblyResponseText.Cl100kTokens;
        var upfrontOpenO200k = openArgsMetrics.O200kTokens + openAssemblyResponseText.O200kTokens;

        var breakEvenCl100k = perCallSavingCl100k > 0 ? (int)Math.Ceiling((double)upfrontOpenCl100k / perCallSavingCl100k) : int.MaxValue;
        var breakEvenO200k = perCallSavingO200k > 0 ? (int)Math.Ceiling((double)upfrontOpenO200k / perCallSavingO200k) : int.MaxValue;

        int[] callCounts = [5, 10, 20];
        var horizons = callCounts.Select(n =>
        {
            var rawCumulative = Multiply(rawPerCall, n);
            var handleArgsCumulative = Multiply(handlePerCall, n);
            var handleNetCumulative = openArgsMetrics + openAssemblyResponseText + handleArgsCumulative;

            return new PayloadEfficiencyReport.HandleSavingsHorizon(
                CallCount: n,
                RawPathCumulativeArguments: rawCumulative,
                HandleCumulativeArgumentsOnly: handleArgsCumulative,
                HandleCumulativeIncludingOpenResponse: handleNetCumulative,
                ArgumentOnlyCl100kSavingsPct: SavingsPct(rawCumulative.Cl100kTokens, handleArgsCumulative.Cl100kTokens),
                ArgumentOnlyO200kSavingsPct: SavingsPct(rawCumulative.O200kTokens, handleArgsCumulative.O200kTokens),
                NetIncludingOpenCl100kSavingsPct: SavingsPct(rawCumulative.Cl100kTokens, handleNetCumulative.Cl100kTokens),
                NetIncludingOpenO200kSavingsPct: SavingsPct(rawCumulative.O200kTokens, handleNetCumulative.O200kTokens));
        }).ToArray();

        return new PayloadEfficiencyReport.HandleSavingsReport(
            SampleHandle: sampleHandle,
            SampleAssemblyPath: CanonicalAssemblyPath,
            AdditionalAssemblyCount: CanonicalAdditionalAssemblies.Length,
            OpenAssemblyCallArguments: openArgsMetrics,
            OpenAssemblyResponseText: openAssemblyResponseText,
            PerCallRawPathArguments: rawPerCall,
            PerCallHandleArguments: handlePerCall,
            BreakEvenCallsCl100k: breakEvenCl100k,
            BreakEvenCallsO200k: breakEvenO200k,
            Horizons: horizons,
            OpenAssemblyWireBreakdown: openAssemblyWireBreakdown);
    }

    private async Task<IReadOnlyList<PayloadEfficiencyReport.ComparisonRow>> MeasureProjectionsAsync(
        StdioMcpSession session,
        CorpusLocator corpus,
        CancellationToken cancellationToken)
    {
        var rows = new List<PayloadEfficiencyReport.ComparisonRow>();

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "get_types_from_assembly (summary vs full)",
            target: "Sherlock.MCP.Runtime.dll (maxItems=50)",
            toolName: "get_types_from_assembly",
            optimizedLabel: "projection='summary'",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SherlockRuntimeDll,
                ["projection"] = "summary",
                ["maxItems"] = 50
            },
            baselineLabel: "projection='full'",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SherlockRuntimeDll,
                ["projection"] = "full",
                ["maxItems"] = 50
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "get_types_from_assembly (summary vs full)",
            target: "ICSharpCode.Decompiler.dll (maxItems=50)",
            toolName: "get_types_from_assembly",
            optimizedLabel: "projection='summary'",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.DecompilerDll,
                ["projection"] = "summary",
                ["maxItems"] = 50
            },
            baselineLabel: "projection='full'",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.DecompilerDll,
                ["projection"] = "full",
                ["maxItems"] = 50
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "get_type_members (summary vs full)",
            target: "ICSharpCode.Decompiler.CSharp.CSharpDecompiler (maxItems=50)",
            toolName: "get_type_members",
            optimizedLabel: "projection='summary'",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.DecompilerDll,
                ["typeName"] = "ICSharpCode.Decompiler.CSharp.CSharpDecompiler",
                ["projection"] = "summary",
                ["maxItems"] = 50
            },
            baselineLabel: "projection='full'",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.DecompilerDll,
                ["typeName"] = "ICSharpCode.Decompiler.CSharp.CSharpDecompiler",
                ["projection"] = "full",
                ["maxItems"] = 50
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "get_type_members (summary vs full)",
            target: "System.Text.Json.JsonSerializer (maxItems=50)",
            toolName: "get_type_members",
            optimizedLabel: "projection='summary'",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll,
                ["typeName"] = "System.Text.Json.JsonSerializer",
                ["projection"] = "summary",
                ["maxItems"] = 50
            },
            baselineLabel: "projection='full'",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll,
                ["typeName"] = "System.Text.Json.JsonSerializer",
                ["projection"] = "full",
                ["maxItems"] = 50
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "search_members (filtered vs broad; always summary-shaped)",
            target: "System.Text.Json.dll nameContains='Serialize'",
            toolName: "search_members",
            optimizedLabel: "search_members (lean by design, memberKinds='method', maxItems=25)",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll,
                ["nameContains"] = "Serialize",
                ["memberKinds"] = "method",
                ["maxItems"] = 25
            },
            baselineLabel: "search_members (all kinds, maxItems=200)",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll,
                ["nameContains"] = "Serialize",
                ["maxItems"] = 200
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "find_implementations_of (summary vs full)",
            target: "ICSharpCode.Decompiler.dll -> IAstVisitor (maxItems=50)",
            toolName: "find_implementations_of",
            optimizedLabel: "projection='summary'",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.DecompilerDll,
                ["typeName"] = "ICSharpCode.Decompiler.CSharp.Syntax.IAstVisitor",
                ["projection"] = "summary",
                ["maxItems"] = 50
            },
            baselineLabel: "projection='full'",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.DecompilerDll,
                ["typeName"] = "ICSharpCode.Decompiler.CSharp.Syntax.IAstVisitor",
                ["projection"] = "full",
                ["maxItems"] = 50
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "get_method_calls (summary vs full)",
            target: "Sherlock.MCP.Runtime.MemberAnalysisService.GetMethodsPage",
            toolName: "get_method_calls",
            optimizedLabel: "projection='summary'",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SherlockRuntimeDll,
                ["typeName"] = "Sherlock.MCP.Runtime.MemberAnalysisService",
                ["methodName"] = "GetMethodsPage",
                ["projection"] = "summary"
            },
            baselineLabel: "projection='full'",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SherlockRuntimeDll,
                ["typeName"] = "Sherlock.MCP.Runtime.MemberAnalysisService",
                ["methodName"] = "GetMethodsPage",
                ["projection"] = "full"
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "find_references_to (summary vs full)",
            target: "Sherlock.MCP.Runtime.dll -> RuntimeOptions (maxItems=50)",
            toolName: "find_references_to",
            optimizedLabel: "projection='summary'",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SherlockRuntimeDll,
                ["typeName"] = "Sherlock.MCP.Runtime.RuntimeOptions",
                ["projection"] = "summary",
                ["maxItems"] = 50
            },
            baselineLabel: "projection='full'",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SherlockRuntimeDll,
                ["typeName"] = "Sherlock.MCP.Runtime.RuntimeOptions",
                ["projection"] = "full",
                ["maxItems"] = 50
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "projection",
            scenario: "find_references_to (summary vs full)",
            target: "System.Text.Json.dll -> JsonSerializerOptions (maxItems=50)",
            toolName: "find_references_to",
            optimizedLabel: "projection='summary'",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll,
                ["typeName"] = "System.Text.Json.JsonSerializerOptions",
                ["projection"] = "summary",
                ["maxItems"] = 50
            },
            baselineLabel: "projection='full'",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll,
                ["typeName"] = "System.Text.Json.JsonSerializerOptions",
                ["projection"] = "full",
                ["maxItems"] = 50
            },
            cancellationToken).ConfigureAwait(false));

        return rows;
    }

    private async Task<IReadOnlyList<PayloadEfficiencyReport.ComparisonRow>> MeasureSourceAndDecompilationAsync(
        StdioMcpSession session,
        CorpusLocator corpus,
        CancellationToken cancellationToken)
    {
        var rows = new List<PayloadEfficiencyReport.ComparisonRow>();

        // 1. get_member_source (local CSharpMemberScanner slicing) vs whole .cs file.
        var memberAnalysisSlice = await CallRequiredAsync(session, "get_member_source", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.SherlockRuntimeDll,
            ["typeName"] = "Sherlock.MCP.Runtime.MemberAnalysisService",
            ["memberName"] = "GetMethodsPage"
        }, cancellationToken).ConfigureAwait(false);
        var memberAnalysisOrigin = ReadJsonString(memberAnalysisSlice.TextContent, "data", "origin");
        var memberAnalysisFile = await File.ReadAllTextAsync(corpus.MemberAnalysisSourcePath, cancellationToken).ConfigureAwait(false);

        rows.Add(BuildComparison(
            category: "source-slicing",
            scenario: "get_member_source vs whole .cs file",
            target: "MemberAnalysisService.GetMethodsPage",
            optimizedLabel: $"get_member_source (origin={memberAnalysisOrigin})",
            optimized: counter.Measure(memberAnalysisSlice.TextContent),
            optimizedWire: counter.Measure(memberAnalysisSlice.RawResultJson),
            baselineLabel: "Full MemberAnalysisService.cs",
            baseline: counter.Measure(memberAnalysisFile),
            baselineWire: null,
            notes: $"Zero-dependency CSharpMemberScanner slice from {counter.Measure(memberAnalysisFile).Lines}-line file",
            optimizedWireBreakdown: MeasureWireBreakdown(memberAnalysisSlice),
            optimizedToolName: "get_member_source"));

        var scannerSlice = await CallRequiredAsync(session, "get_member_source", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.SherlockRuntimeDll,
            ["typeName"] = "Sherlock.MCP.Runtime.SourceLink.CSharpMemberScanner",
            ["memberName"] = "Scan"
        }, cancellationToken).ConfigureAwait(false);
        var scannerOrigin = ReadJsonString(scannerSlice.TextContent, "data", "origin");
        var scannerFile = await File.ReadAllTextAsync(corpus.CSharpMemberScannerSourcePath, cancellationToken).ConfigureAwait(false);

        rows.Add(BuildComparison(
            category: "source-slicing",
            scenario: "get_member_source vs whole .cs file",
            target: "CSharpMemberScanner.Scan",
            optimizedLabel: $"get_member_source (origin={scannerOrigin})",
            optimized: counter.Measure(scannerSlice.TextContent),
            optimizedWire: counter.Measure(scannerSlice.RawResultJson),
            baselineLabel: "Full CSharpMemberScanner.cs",
            baseline: counter.Measure(scannerFile),
            baselineWire: null,
            notes: $"Zero-dependency CSharpMemberScanner slice from {counter.Measure(scannerFile).Lines}-line file",
            optimizedWireBreakdown: MeasureWireBreakdown(scannerSlice),
            optimizedToolName: "get_member_source"));

        // 2. decompile_member vs decompile_type (whole type).
        var decompileMemberCall = await CallRequiredAsync(session, "decompile_member", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.DecompilerDll,
            ["typeName"] = "ICSharpCode.Decompiler.CSharp.CSharpDecompiler",
            ["memberName"] = "DecompileTypeAsString",
            ["parameterTypes"] = "ICSharpCode.Decompiler.TypeSystem.FullTypeName"
        }, cancellationToken).ConfigureAwait(false);
        var (fullDecompilerTypeText, fullDecompilerTypeWire, fullDecompilerTypeBreakdown) = await CollectAllDecompileTypePagesAsync(
            session,
            corpus.DecompilerDll,
            "ICSharpCode.Decompiler.CSharp.CSharpDecompiler",
            cancellationToken).ConfigureAwait(false);

        rows.Add(BuildComparison(
            category: "decompilation",
            scenario: "decompile_member vs decompile_type",
            target: "CSharpDecompiler.DecompileTypeAsString(FullTypeName)",
            optimizedLabel: "decompile_member (single overload)",
            optimized: counter.Measure(decompileMemberCall.TextContent),
            optimizedWire: counter.Measure(decompileMemberCall.RawResultJson),
            baselineLabel: "decompile_type (whole CSharpDecompiler)",
            baseline: fullDecompilerTypeText,
            baselineWire: fullDecompilerTypeWire,
            optimizedWireBreakdown: MeasureWireBreakdown(decompileMemberCall),
            baselineWireBreakdown: fullDecompilerTypeBreakdown,
            optimizedToolName: "decompile_member",
            baselineToolName: "decompile_type",
            baselineTarget: "ICSharpCode.Decompiler.CSharp.CSharpDecompiler"));

        var jsonMemberCall = await CallRequiredAsync(session, "decompile_member", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.SystemTextJsonDll,
            ["typeName"] = "System.Text.Json.JsonSerializer",
            ["memberName"] = "Serialize",
            ["parameterTypes"] = "object,System.Type,System.Text.Json.JsonSerializerOptions"
        }, cancellationToken).ConfigureAwait(false);
        var (fullJsonTypeText, fullJsonTypeWire, fullJsonTypeBreakdown) = await CollectAllDecompileTypePagesAsync(
            session,
            corpus.SystemTextJsonDll,
            "System.Text.Json.JsonSerializer",
            cancellationToken).ConfigureAwait(false);

        rows.Add(BuildComparison(
            category: "decompilation",
            scenario: "decompile_member vs decompile_type",
            target: "JsonSerializer.Serialize(object, Type, JsonSerializerOptions)",
            optimizedLabel: "decompile_member (single overload)",
            optimized: counter.Measure(jsonMemberCall.TextContent),
            optimizedWire: counter.Measure(jsonMemberCall.RawResultJson),
            baselineLabel: "decompile_type (whole JsonSerializer)",
            baseline: fullJsonTypeText,
            baselineWire: fullJsonTypeWire,
            optimizedWireBreakdown: MeasureWireBreakdown(jsonMemberCall),
            baselineWireBreakdown: fullJsonTypeBreakdown,
            optimizedToolName: "decompile_member",
            baselineToolName: "decompile_type",
            baselineTarget: "System.Text.Json.JsonSerializer"));

        return rows;
    }

    private async Task<IReadOnlyList<PayloadEfficiencyReport.ComparisonRow>> MeasureXmlDocsAsync(
        StdioMcpSession session,
        CorpusLocator corpus,
        CancellationToken cancellationToken)
    {
        var rows = new List<PayloadEfficiencyReport.ComparisonRow>();

        var mcpTypeDocs = await CallRequiredAsync(session, "get_xml_docs_for_type", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.ModelContextProtocolCoreDll,
            ["typeName"] = "ModelContextProtocol.Client.McpClient"
        }, cancellationToken).ConfigureAwait(false);
        var rawMcpXml = await File.ReadAllTextAsync(corpus.ModelContextProtocolCoreXml, cancellationToken).ConfigureAwait(false);

        rows.Add(BuildComparison(
            category: "xml-docs",
            scenario: "get_xml_docs_for_type vs raw .xml file",
            target: "ModelContextProtocol.Client.McpClient",
            optimizedLabel: "get_xml_docs_for_type",
            optimized: counter.Measure(mcpTypeDocs.TextContent),
            optimizedWire: counter.Measure(mcpTypeDocs.RawResultJson),
            baselineLabel: "Raw ModelContextProtocol.Core.xml",
            baseline: counter.Measure(rawMcpXml),
            baselineWire: null,
            optimizedWireBreakdown: MeasureWireBreakdown(mcpTypeDocs),
            optimizedToolName: "get_xml_docs_for_type"));

        var jsonMemberDocs = await CallRequiredAsync(session, "get_xml_docs_for_member", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.SystemTextJsonDll,
            ["typeName"] = "System.Text.Json.JsonSerializer",
            ["memberName"] = "Serialize"
        }, cancellationToken).ConfigureAwait(false);
        var rawJsonXml = await File.ReadAllTextAsync(corpus.SystemTextJsonXml, cancellationToken).ConfigureAwait(false);

        rows.Add(BuildComparison(
            category: "xml-docs",
            scenario: "get_xml_docs_for_member vs raw .xml file",
            target: "System.Text.Json.JsonSerializer.Serialize",
            optimizedLabel: "get_xml_docs_for_member",
            optimized: counter.Measure(jsonMemberDocs.TextContent),
            optimizedWire: counter.Measure(jsonMemberDocs.RawResultJson),
            baselineLabel: "Raw System.Text.Json.xml",
            baseline: counter.Measure(rawJsonXml),
            baselineWire: null,
            optimizedWireBreakdown: MeasureWireBreakdown(jsonMemberDocs),
            optimizedToolName: "get_xml_docs_for_member"));

        var decompilerTypeDocs = await CallRequiredAsync(session, "get_xml_docs_for_type", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.DecompilerDll,
            ["typeName"] = "ICSharpCode.Decompiler.CSharp.CSharpDecompiler"
        }, cancellationToken).ConfigureAwait(false);
        var rawDecompilerXml = await File.ReadAllTextAsync(corpus.DecompilerXml, cancellationToken).ConfigureAwait(false);

        rows.Add(BuildComparison(
            category: "xml-docs",
            scenario: "get_xml_docs_for_type vs raw .xml file",
            target: "ICSharpCode.Decompiler.CSharp.CSharpDecompiler",
            optimizedLabel: "get_xml_docs_for_type",
            optimized: counter.Measure(decompilerTypeDocs.TextContent),
            optimizedWire: counter.Measure(decompilerTypeDocs.RawResultJson),
            baselineLabel: "Raw ICSharpCode.Decompiler.xml",
            baseline: counter.Measure(rawDecompilerXml),
            baselineWire: null,
            optimizedWireBreakdown: MeasureWireBreakdown(decompilerTypeDocs),
            optimizedToolName: "get_xml_docs_for_type"));

        return rows;
    }

    private async Task<PayloadEfficiencyReport.HandleSavingsReport> MeasureHandleSavingsAsync(
        StdioMcpSession session,
        CorpusLocator corpus,
        CancellationToken cancellationToken)
    {
        var openCall = await CallRequiredAsync(session, "open_assembly", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.SherlockRuntimeDll,
            ["additionalAssemblies"] = new[]
            {
                corpus.DecompilerDll,
                corpus.ModelContextProtocolCoreDll,
                corpus.SystemTextJsonDll
            }
        }, cancellationToken).ConfigureAwait(false);

        var handle = ReadJsonString(openCall.TextContent, "data", "handle");
        if (!handle.StartsWith("asm_", StringComparison.Ordinal))
            throw new InvalidOperationException($"Expected asm_ handle from open_assembly, got '{handle}'.");

        // Build a deterministic canonical open_assembly response mirroring the live schema so token counts
        // do not vary with developer checkout paths.
        var canonicalOpenResponse = JsonSerializer.Serialize(new
        {
            kind = "assembly.handle",
            version = "2.0.0",
            data = new
            {
                handle,
                name = "Contoso.Orders.Api",
                version = "1.0.0.0",
                targetFramework = ".NETCoreApp,Version=v10.0",
                assemblyPath = CanonicalAssemblyPath,
                additionalAssemblies = CanonicalAdditionalAssemblies
            }
        });

        using var canonicalDoc = JsonDocument.Parse(canonicalOpenResponse);
        var canonicalOpenWire = JsonSerializer.Serialize(new
        {
            content = new[] { new { type = "text", text = canonicalOpenResponse } },
            structuredContent = openCall.StructuredContentJson is not null ? (object)canonicalDoc.RootElement : null
        }, CompactIgnoreNullJsonOptions);
        var openWireBreakdown = MeasureWireBreakdown(
            contentText: canonicalOpenResponse,
            structuredContentJson: openCall.StructuredContentJson is not null ? canonicalOpenResponse : null,
            resourceLinksJson: null,
            resourceLinkCount: 0,
            fullWireJson: canonicalOpenWire);

        return ComputeHandleSavings(handle, counter.Measure(canonicalOpenResponse), openWireBreakdown);
    }

    private async Task<PayloadEfficiencyReport.ApiDiffComparisonReport> MeasureApiDiffAsync(
        StdioMcpSession session,
        CorpusLocator corpus,
        CancellationToken cancellationToken)
    {
        var summaryCall = await CallRequiredAsync(session, "compare_api_surface", new Dictionary<string, object?>
        {
            ["left"] = corpus.ApiDiffPair.LeftPath,
            ["right"] = corpus.ApiDiffPair.RightPath,
            ["projection"] = "summary",
            ["maxItems"] = 500
        }, cancellationToken).ConfigureAwait(false);

        var fullCall = await CallRequiredAsync(session, "compare_api_surface", new Dictionary<string, object?>
        {
            ["left"] = corpus.ApiDiffPair.LeftPath,
            ["right"] = corpus.ApiDiffPair.RightPath,
            ["projection"] = "full",
            ["maxItems"] = 500
        }, cancellationToken).ConfigureAwait(false);

        using var summaryDoc = JsonDocument.Parse(summaryCall.TextContent);
        var counts = summaryDoc.RootElement.GetProperty("data").GetProperty("counts");

        var leftDump = await BuildRawApiSurfaceDumpAsync(session, corpus.ApiDiffPair.LeftPath, cancellationToken).ConfigureAwait(false);
        var rightDump = await BuildRawApiSurfaceDumpAsync(session, corpus.ApiDiffPair.RightPath, cancellationToken).ConfigureAwait(false);

        var combinedRawDump = $"// === LEFT (v1) ===\n{leftDump}\n// === RIGHT (v2) ===\n{rightDump}";
        var rawDiff = BuildLineDiff(leftDump, rightDump);

        // Normalize temp paths in the compare responses so token counts are deterministic across runs.
        var normalizedSummary = NormalizeApiDiffPaths(summaryCall.TextContent, corpus.ApiDiffPair);
        var normalizedFull = NormalizeApiDiffPaths(fullCall.TextContent, corpus.ApiDiffPair);
        var normalizedSummaryWire = NormalizeApiDiffPaths(summaryCall.RawResultJson, corpus.ApiDiffPair);
        var normalizedFullWire = NormalizeApiDiffPaths(fullCall.RawResultJson, corpus.ApiDiffPair);
        var normalizedSummaryStructured = summaryCall.StructuredContentJson is not null
            ? NormalizeApiDiffPaths(summaryCall.StructuredContentJson, corpus.ApiDiffPair)
            : null;
        var normalizedFullStructured = fullCall.StructuredContentJson is not null
            ? NormalizeApiDiffPaths(fullCall.StructuredContentJson, corpus.ApiDiffPair)
            : null;

        var summaryMetrics = counter.Measure(normalizedSummary);
        var fullMetrics = counter.Measure(normalizedFull);
        var rawDumpMetrics = counter.Measure(combinedRawDump);
        var rawDiffMetrics = counter.Measure(rawDiff);

        var summaryWireBreakdown = MeasureWireBreakdown(
            normalizedSummary,
            normalizedSummaryStructured,
            resourceLinksJson: null,
            resourceLinkCount: 0,
            normalizedSummaryWire);
        var fullWireBreakdown = MeasureWireBreakdown(
            normalizedFull,
            normalizedFullStructured,
            resourceLinksJson: null,
            resourceLinkCount: 0,
            normalizedFullWire);

        return new PayloadEfficiencyReport.ApiDiffComparisonReport(
            LeftAssembly: "Acme.Platform.v1.dll",
            RightAssembly: "Acme.Platform.v2.dll",
            TypesAdded: counts.GetProperty("typesAdded").GetInt32(),
            TypesRemoved: counts.GetProperty("typesRemoved").GetInt32(),
            TypesChanged: counts.GetProperty("typesChanged").GetInt32(),
            MembersAdded: counts.GetProperty("membersAdded").GetInt32(),
            MembersRemoved: counts.GetProperty("membersRemoved").GetInt32(),
            MembersChanged: counts.GetProperty("membersChanged").GetInt32(),
            BreakingCount: counts.GetProperty("breaking").GetInt32(),
            CompareSummary: summaryMetrics,
            CompareFull: fullMetrics,
            RawApiDumpBothSides: rawDumpMetrics,
            RawApiUnifiedDiff: rawDiffMetrics,
            SummaryVsFullCl100kSavingsPct: SavingsPct(fullMetrics.Cl100kTokens, summaryMetrics.Cl100kTokens),
            SummaryVsRawDumpCl100kSavingsPct: SavingsPct(rawDumpMetrics.Cl100kTokens, summaryMetrics.Cl100kTokens),
            FullVsRawDumpCl100kSavingsPct: SavingsPct(rawDumpMetrics.Cl100kTokens, fullMetrics.Cl100kTokens),
            SummaryVsRawDiffCl100kSavingsPct: SavingsPct(rawDiffMetrics.Cl100kTokens, summaryMetrics.Cl100kTokens),
            CompareSummaryWireBreakdown: summaryWireBreakdown,
            CompareFullWireBreakdown: fullWireBreakdown);
    }

    private async Task<IReadOnlyList<PayloadEfficiencyReport.ComparisonRow>> MeasurePaginationAsync(
        StdioMcpSession session,
        CorpusLocator corpus,
        CancellationToken cancellationToken)
    {
        var rows = new List<PayloadEfficiencyReport.ComparisonRow>();

        rows.Add(await ComparePairAsync(
            session,
            category: "pagination",
            scenario: "get_types_from_assembly paged vs unpaged",
            target: "ICSharpCode.Decompiler.dll (summary)",
            toolName: "get_types_from_assembly",
            optimizedLabel: "maxItems=25",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.DecompilerDll,
                ["projection"] = "summary",
                ["maxItems"] = 25
            },
            baselineLabel: "maxItems=200",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.DecompilerDll,
                ["projection"] = "summary",
                ["maxItems"] = 200
            },
            cancellationToken).ConfigureAwait(false));

        rows.Add(await ComparePairAsync(
            session,
            category: "pagination",
            scenario: "get_type_members paged vs unpaged",
            target: "System.Text.Json.JsonSerializer (summary)",
            toolName: "get_type_members",
            optimizedLabel: "maxItems=20",
            optimizedArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll,
                ["typeName"] = "System.Text.Json.JsonSerializer",
                ["projection"] = "summary",
                ["maxItems"] = 20
            },
            baselineLabel: "maxItems=500",
            baselineArgs: new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll,
                ["typeName"] = "System.Text.Json.JsonSerializer",
                ["projection"] = "summary",
                ["maxItems"] = 500
            },
            cancellationToken).ConfigureAwait(false));

        var pagedDecompile = await CallRequiredAsync(session, "decompile_type", new Dictionary<string, object?>
        {
            ["assemblyPath"] = corpus.DecompilerDll,
            ["typeName"] = "ICSharpCode.Decompiler.CSharp.CSharpDecompiler",
            ["maxLines"] = 80
        }, cancellationToken).ConfigureAwait(false);

        var (fullDecompileText, fullDecompileWire, fullDecompileBreakdown) = await CollectAllDecompileTypePagesAsync(
            session,
            corpus.DecompilerDll,
            "ICSharpCode.Decompiler.CSharp.CSharpDecompiler",
            cancellationToken).ConfigureAwait(false);

        rows.Add(BuildComparison(
            category: "pagination",
            scenario: "decompile_type paged vs full dump",
            target: "ICSharpCode.Decompiler.CSharp.CSharpDecompiler",
            optimizedLabel: "maxLines=80",
            optimized: counter.Measure(pagedDecompile.TextContent),
            optimizedWire: counter.Measure(pagedDecompile.RawResultJson),
            baselineLabel: "unpaged (all lines)",
            baseline: fullDecompileText,
            baselineWire: fullDecompileWire,
            optimizedWireBreakdown: MeasureWireBreakdown(pagedDecompile),
            baselineWireBreakdown: fullDecompileBreakdown,
            optimizedToolName: "decompile_type",
            baselineToolName: "decompile_type"));

        return rows;
    }

    private async Task<PayloadEfficiencyReport.ComparisonRow> ComparePairAsync(
        StdioMcpSession session,
        string category,
        string scenario,
        string target,
        string toolName,
        string optimizedLabel,
        IReadOnlyDictionary<string, object?> optimizedArgs,
        string baselineLabel,
        IReadOnlyDictionary<string, object?> baselineArgs,
        CancellationToken cancellationToken)
    {
        var optimizedCall = await CallRequiredAsync(session, toolName, optimizedArgs, cancellationToken).ConfigureAwait(false);
        var baselineCall = await CallRequiredAsync(session, toolName, baselineArgs, cancellationToken).ConfigureAwait(false);

        return BuildComparison(
            category: category,
            scenario: scenario,
            target: target,
            optimizedLabel: optimizedLabel,
            optimized: counter.Measure(optimizedCall.TextContent),
            optimizedWire: counter.Measure(optimizedCall.RawResultJson),
            baselineLabel: baselineLabel,
            baseline: counter.Measure(baselineCall.TextContent),
            baselineWire: counter.Measure(baselineCall.RawResultJson),
            optimizedWireBreakdown: MeasureWireBreakdown(optimizedCall),
            baselineWireBreakdown: MeasureWireBreakdown(baselineCall),
            optimizedToolName: toolName,
            baselineToolName: toolName);
    }

    private async Task<(TokenMetrics TextMetrics, TokenMetrics WireMetrics, PayloadEfficiencyReport.WirePayloadBreakdown Breakdown)> CollectAllDecompileTypePagesAsync(
        StdioMcpSession session,
        string assemblyPath,
        string typeName,
        CancellationToken cancellationToken)
    {
        var textTotal = TokenMetrics.Zero;
        var structuredTotal = TokenMetrics.Zero;
        var linksTotal = TokenMetrics.Zero;
        var linkCount = 0;
        var hasStructured = false;
        var wireTotal = TokenMetrics.Zero;
        string? token = null;

        while (true)
        {
            var args = new Dictionary<string, object?>
            {
                ["assemblyPath"] = assemblyPath,
                ["typeName"] = typeName,
                ["maxLines"] = 5000
            };
            if (token is not null)
                args["continuationToken"] = token;

            var call = await CallRequiredAsync(session, "decompile_type", args, cancellationToken).ConfigureAwait(false);
            var pageBreakdown = MeasureWireBreakdown(call);
            textTotal += pageBreakdown.ContentText;
            structuredTotal += pageBreakdown.StructuredContent;
            linksTotal += pageBreakdown.ResourceLinks;
            linkCount += pageBreakdown.ResourceLinkCount;
            hasStructured |= pageBreakdown.HasStructuredContent;
            wireTotal += pageBreakdown.FullWireResult;

            using var doc = JsonDocument.Parse(call.TextContent);
            var data = doc.RootElement.GetProperty("data");
            var truncated = data.TryGetProperty("truncated", out var tr) && tr.GetBoolean();
            token = truncated && data.TryGetProperty("continuationToken", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;

            if (!truncated || token is null)
                break;
        }

        var combinedBreakdown = new PayloadEfficiencyReport.WirePayloadBreakdown(
            ContentText: textTotal,
            StructuredContent: structuredTotal,
            ResourceLinks: linksTotal,
            ResourceLinkCount: linkCount,
            HasStructuredContent: hasStructured,
            EscapingAndWrapperOverhead: wireTotal - textTotal - structuredTotal - linksTotal,
            FullWireResult: wireTotal,
            WireToContentTextBytesRatio: Ratio(wireTotal.Utf8Bytes, textTotal.Utf8Bytes),
            WireToContentTextCl100kRatio: Ratio(wireTotal.Cl100kTokens, textTotal.Cl100kTokens));

        return (textTotal, wireTotal, combinedBreakdown);
    }

    internal PayloadEfficiencyReport.WirePayloadBreakdown MeasureWireBreakdown(StdioMcpSession.RawToolCallResult call) =>
        MeasureWireBreakdown(
            call.TextContent,
            call.StructuredContentJson,
            call.ResourceLinksJson,
            call.ResourceLinkCount,
            call.RawResultJson);

    internal PayloadEfficiencyReport.WirePayloadBreakdown MeasureWireBreakdown(
        string contentText,
        string? structuredContentJson,
        string? resourceLinksJson,
        int resourceLinkCount,
        string fullWireJson)
    {
        var textMetrics = counter.Measure(contentText);
        var structuredMetrics = structuredContentJson is not null ? counter.Measure(structuredContentJson) : TokenMetrics.Zero;
        var linksMetrics = resourceLinksJson is not null ? counter.Measure(resourceLinksJson) : TokenMetrics.Zero;
        var wireMetrics = counter.Measure(fullWireJson);
        var escapingAndWrapper = wireMetrics - textMetrics - structuredMetrics - linksMetrics;

        return new PayloadEfficiencyReport.WirePayloadBreakdown(
            ContentText: textMetrics,
            StructuredContent: structuredMetrics,
            ResourceLinks: linksMetrics,
            ResourceLinkCount: resourceLinkCount,
            HasStructuredContent: structuredContentJson is not null,
            EscapingAndWrapperOverhead: escapingAndWrapper,
            FullWireResult: wireMetrics,
            WireToContentTextBytesRatio: Ratio(wireMetrics.Utf8Bytes, textMetrics.Utf8Bytes),
            WireToContentTextCl100kRatio: Ratio(wireMetrics.Cl100kTokens, textMetrics.Cl100kTokens));
    }

    internal static PayloadEfficiencyReport.WireDuplicationAuditSummary BuildWireDuplicationAudit(
        IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> projections,
        IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> sourceAndDecompile,
        IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> xmlDocs,
        PayloadEfficiencyReport.HandleSavingsReport handleSavings,
        PayloadEfficiencyReport.ApiDiffComparisonReport apiDiff,
        IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> pagination)
    {
        var calls = new List<PayloadEfficiencyReport.WireCallSummaryRow>();
        var seenCalls = new HashSet<(string ToolName, string Target, int ContentBytes, int WireBytes)>();

        void AddCall(string toolName, string scenario, string target, string variant, PayloadEfficiencyReport.WirePayloadBreakdown breakdown)
        {
            var key = (toolName, target, breakdown.ContentText.Utf8Bytes, breakdown.FullWireResult.Utf8Bytes);
            if (!seenCalls.Add(key))
                return;

            calls.Add(new PayloadEfficiencyReport.WireCallSummaryRow(
                ToolName: toolName,
                Scenario: scenario,
                Target: target,
                Variant: variant,
                Breakdown: breakdown));
        }

        void AddComparisonRows(IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> rows)
        {
            foreach (var row in rows)
            {
                if (row.OptimizedWireBreakdown is { } opt)
                {
                    AddCall(
                        toolName: row.OptimizedToolName ?? row.Scenario,
                        scenario: row.Scenario,
                        target: row.Target,
                        variant: row.OptimizedLabel,
                        breakdown: opt);
                }

                if (row.BaselineWireBreakdown is { } bas)
                {
                    AddCall(
                        toolName: row.BaselineToolName ?? row.Scenario,
                        scenario: row.Scenario,
                        target: row.BaselineTarget ?? row.Target,
                        variant: row.BaselineLabel,
                        breakdown: bas);
                }
            }
        }

        AddComparisonRows(projections);
        AddComparisonRows(sourceAndDecompile);
        AddComparisonRows(xmlDocs);

        if (handleSavings.OpenAssemblyWireBreakdown is { } openBreakdown)
        {
            AddCall(
                toolName: "open_assembly",
                scenario: "open_assembly handle creation",
                target: "Contoso.Orders.Api + 3 additionalAssemblies",
                variant: "canonical response",
                breakdown: openBreakdown);
        }

        if (apiDiff.CompareSummaryWireBreakdown is { } diffSummary)
        {
            AddCall(
                toolName: "compare_api_surface",
                scenario: "compare_api_surface (v1 -> v2)",
                target: $"{apiDiff.LeftAssembly} -> {apiDiff.RightAssembly}",
                variant: "projection='summary'",
                breakdown: diffSummary);
        }

        if (apiDiff.CompareFullWireBreakdown is { } diffFull)
        {
            AddCall(
                toolName: "compare_api_surface",
                scenario: "compare_api_surface (v1 -> v2)",
                target: $"{apiDiff.LeftAssembly} -> {apiDiff.RightAssembly}",
                variant: "projection='full'",
                breakdown: diffFull);
        }

        AddComparisonRows(pagination);

        var structuredNoLinks = calls.Where(c => c.Breakdown.HasStructuredContent && c.Breakdown.ResourceLinkCount == 0).ToArray();
        var structuredWithLinks = calls.Where(c => c.Breakdown.HasStructuredContent && c.Breakdown.ResourceLinkCount > 0).ToArray();
        var unstructured = calls.Where(c => !c.Breakdown.HasStructuredContent).ToArray();

        static (double Min, double Median, double Max) SummarizeRatios(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            if (sorted.Length == 0)
                return (0.0, 0.0, 0.0);

            var mid = sorted.Length / 2;
            var median = sorted.Length % 2 == 1
                ? sorted[mid]
                : Math.Round((sorted[mid - 1] + sorted[mid]) / 2.0, 2);
            return (sorted[0], median, sorted[^1]);
        }

        var noLinksBytes = SummarizeRatios(structuredNoLinks.Select(c => c.Breakdown.WireToContentTextBytesRatio));
        var noLinksCl100k = SummarizeRatios(structuredNoLinks.Select(c => c.Breakdown.WireToContentTextCl100kRatio));
        var withLinksBytes = SummarizeRatios(structuredWithLinks.Select(c => c.Breakdown.WireToContentTextBytesRatio));
        var withLinksCl100k = SummarizeRatios(structuredWithLinks.Select(c => c.Breakdown.WireToContentTextCl100kRatio));
        var unstructuredBytes = SummarizeRatios(unstructured.Select(c => c.Breakdown.WireToContentTextBytesRatio));
        var unstructuredCl100k = SummarizeRatios(unstructured.Select(c => c.Breakdown.WireToContentTextCl100kRatio));

        var clientAudit = new PayloadEfficiencyReport.ClientIngestionAuditEntry[]
        {
            new(
                Client: "Claude Code (Anthropic)",
                IngestedByModel: "Single representation (content text fallback or structuredContent depending on client build; does not double-feed both into LLM context in normal operation)",
                StructuredContentRole: "Machine-readable schema-validated payload for programmatic / typed tool consumers",
                EmptyContentRisk: "High — returning only structuredContent with an empty content array has caused Claude clients to pass an empty tool result to the model",
                Notes: "Keep both content[0].text and structuredContent populated per MCP spec; wire duplication does not double LLM context tokens."),
            new(
                Client: "VS Code / GitHub Copilot",
                IngestedByModel: "Prefers structuredContent when outputSchema is declared (serializing it for model context or MCP Apps); falls back to content text blocks",
                StructuredContentRole: "Primary typed payload validated against outputSchema and routed to MCP Apps / Copilot agent handlers",
                EmptyContentRisk: "Medium — legacy host paths and non-structured handlers still rely on content text blocks",
                Notes: "Omitting structuredContent on tools declaring outputSchema violates the MCP spec and breaks strict schema validation."),
            new(
                Client: "Cursor",
                IngestedByModel: "Primarily reads content text blocks into LLM model context",
                StructuredContentRole: "Rendered in Cursor's structured tool-call UI cards",
                EmptyContentRisk: "Critical — documented behavior where empty content + structuredContent renders in the UI card while the LLM receives an empty result",
                Notes: "content[0].text is mandatory for reliable LLM reasoning in Cursor."),
            new(
                Client: "Antigravity",
                IngestedByModel: "Reads content blocks into LLM model context",
                StructuredContentRole: "Typed client payload and MCP Apps UI frame bridge (@modelcontextprotocol/ext-apps)",
                EmptyContentRisk: "High — omitting content risks starving the LLM context while UI/typed bridges expect structuredContent for schema-declared tools",
                Notes: "Keeping both fields matches Antigravity's dual model-text + typed-UI/schema contract.")
        };

        var rationale = new string[]
        {
            "MCP specification compliance: tools declaring outputSchema MUST populate structuredContent on non-error results and SHOULD also include the serialized JSON in a TextContent block for backwards compatibility.",
            "Cross-client safety: omitting content[0].text breaks Cursor and older Claude/Antigravity paths (LLM receives an empty result), while omitting structuredContent breaks strict outputSchema validators and VS Code/MCP SDK clients.",
            FormattableString.Invariant($"No LLM context-window double billing on spec-compliant hosts: clients consume one representation (content or structuredContent) for the model prompt; the {noLinksBytes.Min:F2}x-{noLinksBytes.Max:F2}x byte ({noLinksCl100k.Min:F2}x-{noLinksCl100k.Max:F2}x cl100k due to JSON string quote escaping in content[0].text) multiplier on structured tools without resource links is a local stdio wire/logging artifact, not double prompt context."),
            FormattableString.Invariant($"Resource links dominate wire expansion on list/search tools: get_types_from_assembly, search_members, find_implementations_of, and find_references_to emit one resource_link block per result type, pushing wire/text ratios to {withLinksCl100k.Min:F2}x-{withLinksCl100k.Max:F2}x in cl100k tokens (larger than structuredContent itself on large pages)."),
            "Do not add a non-standard opt-out flag (e.g. SHERLOCK_STRUCTURED_OUTPUT=off): disabling structuredContent would also require dynamically stripping outputSchema from tools/list, multiplying the profile matrix (full/core x structured/unstructured) with no context-window savings on compliant hosts. Revisit only if a major host demonstrably double-injects both fields into LLM context."
        };

        return new PayloadEfficiencyReport.WireDuplicationAuditSummary(
            TotalMeasuredCalls: calls.Count,
            StructuredCallsWithoutResourceLinks: structuredNoLinks.Length,
            StructuredCallsWithResourceLinks: structuredWithLinks.Length,
            UnstructuredCalls: unstructured.Length,
            StructuredNoLinksMinBytesRatio: noLinksBytes.Min,
            StructuredNoLinksMaxBytesRatio: noLinksBytes.Max,
            StructuredNoLinksMedianBytesRatio: noLinksBytes.Median,
            StructuredNoLinksMinCl100kRatio: noLinksCl100k.Min,
            StructuredNoLinksMaxCl100kRatio: noLinksCl100k.Max,
            StructuredNoLinksMedianCl100kRatio: noLinksCl100k.Median,
            StructuredWithLinksMinBytesRatio: withLinksBytes.Min,
            StructuredWithLinksMaxBytesRatio: withLinksBytes.Max,
            StructuredWithLinksMedianBytesRatio: withLinksBytes.Median,
            StructuredWithLinksMinCl100kRatio: withLinksCl100k.Min,
            StructuredWithLinksMaxCl100kRatio: withLinksCl100k.Max,
            StructuredWithLinksMedianCl100kRatio: withLinksCl100k.Median,
            UnstructuredMaxBytesRatio: unstructuredBytes.Max,
            UnstructuredMaxCl100kRatio: unstructuredCl100k.Max,
            ServerSideRecommendation: "Keep StructuredOutput.Apply unchanged (populate both content[0].text and structuredContent on all 22 structured core tools); no server config flag warranted.",
            ServerSideRationale: rationale,
            ClientAudit: clientAudit,
            Calls: calls);
    }

    private static async Task<string> BuildRawApiSurfaceDumpAsync(
        StdioMcpSession session,
        string assemblyPath,
        CancellationToken cancellationToken)
    {
        var typesCall = await CallRequiredAsync(session, "get_types_from_assembly", new Dictionary<string, object?>
        {
            ["assemblyPath"] = assemblyPath,
            ["projection"] = "full",
            ["maxItems"] = 500
        }, cancellationToken).ConfigureAwait(false);

        using var typesDoc = JsonDocument.Parse(typesCall.TextContent);
        var types = typesDoc.RootElement
            .GetProperty("data")
            .GetProperty("types")
            .EnumerateArray()
            .Select(t => t.GetProperty("fullName").GetString()!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        var sb = new StringBuilder();
        foreach (var typeName in types)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"type {typeName}");
            var membersCall = await CallRequiredAsync(session, "get_type_members", new Dictionary<string, object?>
            {
                ["assemblyPath"] = assemblyPath,
                ["typeName"] = typeName,
                ["projection"] = "summary",
                ["includeNonPublic"] = false,
                ["maxItems"] = 500
            }, cancellationToken).ConfigureAwait(false);

            using var membersDoc = JsonDocument.Parse(membersCall.TextContent);
            foreach (var member in membersDoc.RootElement.GetProperty("data").GetProperty("members").EnumerateArray())
            {
                var kind = member.GetProperty("kind").GetString();
                var sig = member.GetProperty("signature").GetString();
                sb.AppendLine(CultureInfo.InvariantCulture, $"  [{kind}] {sig}");
            }
        }

        return sb.ToString();
    }

    private static string BuildLineDiff(string leftDump, string rightDump)
    {
        var leftLines = leftDump.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var rightLines = rightDump.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var leftSet = new HashSet<string>(leftLines, StringComparer.Ordinal);
        var rightSet = new HashSet<string>(rightLines, StringComparer.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine("--- Acme.Platform.v1.api");
        sb.AppendLine("+++ Acme.Platform.v2.api");
        foreach (var line in leftLines.Where(l => !rightSet.Contains(l)))
            sb.AppendLine(CultureInfo.InvariantCulture, $"-{line}");
        foreach (var line in rightLines.Where(r => !leftSet.Contains(r)))
            sb.AppendLine(CultureInfo.InvariantCulture, $"+{line}");
        return sb.ToString();
    }

    private static string NormalizeApiDiffPaths(string json, ApiDiffCorpus pair)
    {
        var leftOnce = JsonEncoded(pair.LeftPath);
        var rightOnce = JsonEncoded(pair.RightPath);
        var leftTwice = JsonEncoded(leftOnce);
        var rightTwice = JsonEncoded(rightOnce);
        var canonicalLeftOnce = JsonEncoded("/corpus/Acme.Platform.v1.dll");
        var canonicalRightOnce = JsonEncoded("/corpus/Acme.Platform.v2.dll");
        var canonicalLeftTwice = JsonEncoded(canonicalLeftOnce);
        var canonicalRightTwice = JsonEncoded(canonicalRightOnce);

        return json
            .Replace(leftTwice, canonicalLeftTwice, StringComparison.Ordinal)
            .Replace(rightTwice, canonicalRightTwice, StringComparison.Ordinal)
            .Replace(leftOnce, canonicalLeftOnce, StringComparison.Ordinal)
            .Replace(rightOnce, canonicalRightOnce, StringComparison.Ordinal);
    }

    private static string JsonEncoded(string value)
    {
        var quoted = JsonSerializer.Serialize(value);
        return quoted[1..^1];
    }

    private static async Task<StdioMcpSession.RawToolCallResult> CallRequiredAsync(
        StdioMcpSession session,
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        var result = await session.CallToolAsync(toolName, arguments, cancellationToken).ConfigureAwait(false);
        if (result.IsError)
            throw new InvalidOperationException($"Tool '{toolName}' returned error: {result.TextContent}");

        return result;
    }

    private static string ReadJsonString(string json, string prop1, string prop2)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty(prop1).GetProperty(prop2).GetString() ?? string.Empty;
    }

    private static PayloadEfficiencyReport.ComparisonRow BuildComparison(
        string category,
        string scenario,
        string target,
        string optimizedLabel,
        TokenMetrics optimized,
        TokenMetrics? optimizedWire,
        string baselineLabel,
        TokenMetrics baseline,
        TokenMetrics? baselineWire,
        string? notes = null,
        PayloadEfficiencyReport.WirePayloadBreakdown? optimizedWireBreakdown = null,
        PayloadEfficiencyReport.WirePayloadBreakdown? baselineWireBreakdown = null,
        string? optimizedToolName = null,
        string? baselineToolName = null,
        string? baselineTarget = null) => new(
        Category: category,
        Scenario: scenario,
        Target: target,
        OptimizedLabel: optimizedLabel,
        Optimized: optimized,
        OptimizedWireResult: optimizedWire,
        BaselineLabel: baselineLabel,
        Baseline: baseline,
        BaselineWireResult: baselineWire,
        Cl100kSavingsPct: SavingsPct(baseline.Cl100kTokens, optimized.Cl100kTokens),
        O200kSavingsPct: SavingsPct(baseline.O200kTokens, optimized.O200kTokens),
        Cl100kCompressionRatio: Ratio(baseline.Cl100kTokens, optimized.Cl100kTokens),
        O200kCompressionRatio: Ratio(baseline.O200kTokens, optimized.O200kTokens),
        Notes: notes,
        OptimizedWireBreakdown: optimizedWireBreakdown,
        BaselineWireBreakdown: baselineWireBreakdown,
        OptimizedToolName: optimizedToolName,
        BaselineToolName: baselineToolName,
        BaselineTarget: baselineTarget);

    private static TokenMetrics Multiply(TokenMetrics metrics, int count) => new(
        metrics.Utf8Bytes * count,
        metrics.Chars * count,
        metrics.Lines * count,
        metrics.Cl100kTokens * count,
        metrics.O200kTokens * count);

    private static double SavingsPct(int baseline, int optimized) =>
        baseline > 0 ? Math.Round((baseline - optimized) * 100.0 / baseline, 1) : 0.0;

    private static double Ratio(int baseline, int optimized) =>
        optimized > 0 ? Math.Round((double)baseline / optimized, 2) : 0.0;
}
