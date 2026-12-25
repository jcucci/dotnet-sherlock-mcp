using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.Il;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class IlAnalysisTools
{
    private static readonly string[] MethodNotFoundAlternatives = { "get_type_members", "analyze_method" };

    [McpServerTool(Title = "Get Method Calls", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<MethodCallsData>))]
    [Description("Reads a method's IL body (all overloads, resolving async/iterator state machines) to list outbound calls and field accesses. Summary returns distinct targets; projection=full adds call kind and source overload. Set format=mermaid for a call-graph flowchart.")]
    public static CallToolResult GetMethodCalls(
        IIlAnalysisService ilAnalysis,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description("Declaring type (simple, full, or open-generic)")] string typeName,
        [Description("Method name (.ctor/.cctor for constructors; aggregates overloads)")] string methodName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.IncludeNonPublicTypesAndMembers)] bool includeNonPublic = false,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description("json (default) or mermaid (flowchart call graph)")] string format = "json",
        [Description("Same-assembly call depth for format=mermaid (1-5)")] int depth = 1,
        [Description("Max Mermaid diagram nodes (1-200)")] int maxNodes = Mermaid.DefaultMaxNodes,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        RequestContext<CallToolRequestParams>? context = null,
        CancellationToken cancellationToken = default)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            if (string.IsNullOrWhiteSpace(typeName))
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", "typeName is required"));
            if (string.IsNullOrWhiteSpace(methodName))
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", "methodName is required"));

            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            var normalizedFormat = Mermaid.NormalizeFormat(format);
            if (normalizedFormat == null)
                return ToolResponse.Result(Mermaid.InvalidFormat());
            if (depth < 1 || depth > Mermaid.MaxDepth)
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", $"depth must be between 1 and {Mermaid.MaxDepth}"));
            if (depth > 1 && normalizedFormat != "mermaid")
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", "depth > 1 requires format='mermaid'"));
            maxNodes = Math.Clamp(maxNodes, 1, Mermaid.MaxNodesLimit);

            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return ToolResponse.Result(scope.Error);

            var options = new IlAnalysisOptions(CaseSensitive: caseSensitive, IncludeNonPublic: includeNonPublic);
            var notFound = () => JsonHelpers.ErrorWithGuidance(
                "MethodNotFound",
                $"No method named '{methodName}' was found on type '{typeName}' in {Path.GetFileName(assemblyPath)}.",
                "Verify the type and method names. Use get_type_members with kinds=method to list available methods, or set includeNonPublic=true for private methods.",
                MethodNotFoundAlternatives);

            if (normalizedFormat == "mermaid")
            {
                var graphKey = CacheKeyHelper.Build(
                    "il.methodCalls.mermaid",
                    scope.Stamp, typeName, methodName, caseSensitive, includeNonPublic, depth, maxNodes);
                return middleware.Execute(graphKey, () =>
                {
                    var graph = ilAnalysis.GetCallGraph(assemblyPath, typeName, methodName, options, depth, maxNodes, scope.SearchDirectories, cancellationToken);
                    return (ToolResponse)(graph == null ? notFound() : CallGraphDiagram(graph, maxNodes));
                }, noCache);
            }

            var cacheKey = CacheKeyHelper.Build(
                "il.methodCalls",
                scope.Stamp, typeName, methodName, caseSensitive, includeNonPublic, normalizedProjection);

            return middleware.Execute(cacheKey, () =>
            {
                var analysis = ilAnalysis.GetMethodCalls(assemblyPath, typeName, methodName, options, scope.SearchDirectories, cancellationToken);
                if (analysis == null) return (ToolResponse)notFound();

                object result = normalizedProjection == "summary"
                    ? new
                    {
                        declaringType = analysis.DeclaringTypeFullName,
                        methodName = analysis.MethodName,
                        matchedOverloads = analysis.MatchedOverloads,
                        anyBodyless = analysis.AnyBodyless,
                        format = normalizedFormat,
                        projection = normalizedProjection,
                        calls = analysis.Calls.Select(c => c.Target).Distinct(StringComparer.Ordinal).ToArray(),
                        fieldAccesses = analysis.FieldAccesses.Select(f => f.Target).Distinct(StringComparer.Ordinal).ToArray()
                    }
                    : new
                    {
                        declaringType = analysis.DeclaringTypeFullName,
                        methodName = analysis.MethodName,
                        matchedOverloads = analysis.MatchedOverloads,
                        anyBodyless = analysis.AnyBodyless,
                        format = normalizedFormat,
                        projection = normalizedProjection,
                        calls = analysis.Calls.Select(c => new { target = c.Target, kind = c.Kind, sourceMethod = c.SourceMethod }).ToArray(),
                        fieldAccesses = analysis.FieldAccesses.Select(f => new { target = f.Target, access = f.Access, sourceMethod = f.SourceMethod }).ToArray()
                    };

                var envelope = JsonHelpers.Envelope("il.methodCalls", result);
                return (ToolResponse)(ResponseSizeHelper.ValidateSerializedSize(envelope, "get_method_calls") ?? envelope);
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return ToolResponse.Result(Elicitation.AmbiguousType(elicitation, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "analyze method calls"));
        }
    }

    private static string CallGraphDiagram(CallGraph graph, int maxNodes)
    {
        var diagram = Mermaid.Flowchart(graph);
        var result = new
        {
            declaringType = graph.DeclaringTypeFullName,
            methodName = graph.MethodName,
            matchedOverloads = graph.MatchedOverloads,
            anyBodyless = graph.AnyBodyless,
            format = "mermaid",
            depth = graph.Depth,
            diagram = diagram.Diagram,
            nodeCount = diagram.NodeCount,
            edgeCount = diagram.EdgeCount,
            truncated = diagram.Truncated,
            note = diagram.Truncated ? Mermaid.TruncationNote(maxNodes) : null
        };

        var envelope = JsonHelpers.Envelope("il.methodCalls", result);
        return ResponseSizeHelper.ValidateEnvelopeSize(envelope, "get_method_calls") ?? envelope;
    }
}
