using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Contracts.TypeAnalysis;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using TypeInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class TypeAnalysisTools
{
    [McpServerTool(Title = "Get Types from Assembly", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<TypeListData>))]
    [Description("Lists public types in an assembly with pagination (returns totalTypeCount). Summary lists fullName, namespace, kind (plus isUnion/isClosed); projection=full adds attributes, inheritance, generics, and nested types. Prefer get_type_info for one type.")]
    public static CallToolResult GetTypesFromAssembly(
        ITypeAnalysisService typeAnalysis,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.AdditionalDependencyAssemblies)] string[]? additionalAssemblies = null,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle, additionalAssemblies);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            additionalAssemblies = target.AdditionalAssemblies;

            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            string[] scopePaths = [assemblyPath];
            string[]? searchDirectories = null;
            if (additionalAssemblies is { Length: > 0 })
            {
                var scope = AssemblyScope.BuildAndValidate(assemblyPath, additionalAssemblies);
                if (scope.Error != null)
                    return ToolResponse.Result(scope.Error);
                scopePaths = scope.Paths;
                searchDirectories = scope.Paths
                    .Select(Path.GetDirectoryName)
                    .Where(d => !string.IsNullOrEmpty(d))
                    .Distinct(PathComparers.Comparer)
                    .Cast<string>()
                    .ToArray();
            }

            var scopeStamp = CacheKeyHelper.AssemblyScopeStamp(scopePaths);
            var dependencyScope = searchDirectories is { Length: > 0 }
                ? string.Join("|", searchDirectories.OrderBy(d => d, PathComparers.Comparer))
                : "";
            var saltSeed = CacheKeyHelper.Build("type.list.salt", scopeStamp, dependencyScope);
            if (!PageRequest.TryCreate(
                runtimeOptions, "get_types_from_assembly", saltSeed, maxItems, continuationToken,
                out var paging, out var pagingError, skip: skip))
                return ToolResponse.Result(pagingError!);

            var cacheKey = CacheKeyHelper.Build(
                "type.list",
                scopeStamp, dependencyScope, paging.PageSize, paging.Offset, normalizedProjection);

            return middleware.Execute(cacheKey, () =>
            {
                int totalTypeCount;
                int returnedTypeCount;
                object types;
                IEnumerable<(string AssemblyPath, string TypeName)> linkTargets;

                if (normalizedProjection == "summary")
                {
                    var page = typeAnalysis.GetTypeSummariesPage(assemblyPath, paging.Offset, paging.PageSize, searchDirectories);
                    totalTypeCount = page.Total;
                    returnedTypeCount = page.Items.Length;
                    types = page.Items;
                    linkTargets = page.Items.Select(t => (assemblyPath, t.MetadataName ?? t.FullName));
                }
                else
                {
                    var page = typeAnalysis.GetTypesPage(assemblyPath, paging.Offset, paging.PageSize, searchDirectories);
                    totalTypeCount = page.Total;
                    returnedTypeCount = page.Items.Length;
                    types = page.Items;
                    linkTargets = page.Items.Select(t => (assemblyPath, t.MetadataName ?? t.FullName));
                }

                var nextToken = paging.NextToken(returnedTypeCount, totalTypeCount);
                var result = new
                {
                    assemblyPath,
                    projection = normalizedProjection,
                    totalTypeCount,
                    returnedTypeCount,
                    nextToken,
                    types
                };
                var envelope = JsonHelpers.Envelope("type.list", result);
                var links = searchDirectories is { Length: > 0 }
                    ? []
                    : ResourceUris.TypeLinks(linkTargets);
                if (ResponseSizeHelper.ValidateEnvelopeSize(envelope, links, "get_types_from_assembly") is { } sizeError)
                    return sizeError;

                return new ToolResponse(envelope, links);
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "get types"));
        }
    }

    [McpServerTool(Title = "Get Type Info", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(HintedToolEnvelope<TypeInfoData>))]
    [Description("Gets detailed metadata for a single type including accessibility, inheritance, interfaces, and member counts. C# 15 unions add unionCases and closed types add closedDerivedTypes. Lightweight response - use as entry point before exploring members with get_type_members.")]
    public static CallToolResult GetTypeInfo(
        ITypeAnalysisService typeAnalysis,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.TypeName)] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return ToolResponse.Result(scope.Error);

            var cacheKey = CacheKeyHelper.Build("type.info", scope.Stamp, typeName);
            return middleware.Execute(cacheKey, () =>
            {
                var info = typeAnalysis.GetTypeInfo(assemblyPath, typeName, scope.SearchDirectories);
                if (info == null) return (ToolResponse)ToolErrors.TypeNotFound(contexts, assemblyPath, typeName, scope.SearchDirectories);
                var envelope = JsonHelpers.Envelope("type.info", info, ToolHints.ForType(info));
                return (ToolResponse)(ResponseSizeHelper.ValidateSerializedSize(envelope, "get_type_info") ?? envelope);
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return ToolResponse.Result(Elicitation.AmbiguousType(elicitation, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "analyze type"));
        }
    }

    [McpServerTool(Title = "Get Type Hierarchy", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<TypeHierarchyData>))]
    [Description("Gets a type's base class chain and implemented interfaces. derivedTypes is populated for C# 15 closed types or when additionalAssemblies is passed (otherwise use find_implementations_of). Set format=mermaid for a classDiagram.")]
    public static CallToolResult GetTypeHierarchy(
        ITypeAnalysisService typeAnalysis,
        IInspectionContextProvider contexts,
        IReverseLookupService reverseLookup,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.TypeName)] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description("json (default) or mermaid (classDiagram)")] string format = "json",
        [Description("Max Mermaid diagram nodes (1-200)")] int maxNodes = Mermaid.DefaultMaxNodes,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        RequestContext<CallToolRequestParams>? context = null,
        CancellationToken cancellationToken = default)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle, additionalAssemblies);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            additionalAssemblies = target.AdditionalAssemblies;

            var normalizedFormat = Mermaid.NormalizeFormat(format);
            if (normalizedFormat == null) return ToolResponse.Result(Mermaid.InvalidFormat());
            maxNodes = Math.Clamp(maxNodes, 1, Mermaid.MaxNodesLimit);

            string[]? scopePaths = null;
            string[]? searchDirectories = null;
            if (additionalAssemblies is { Length: > 0 })
            {
                var scope = AssemblyScope.BuildAndValidate(assemblyPath, additionalAssemblies);
                if (scope.Error != null) return ToolResponse.Result(scope.Error);
                scopePaths = scope.Paths;
                searchDirectories = DependencyScope.SearchDirectoriesFor(scopePaths);
            }

            var cacheKey = CacheKeyHelper.Build(
                "type.hierarchy",
                CacheKeyHelper.AssemblyScopeStamp(scopePaths ?? [assemblyPath]), scopePaths != null, typeName, normalizedFormat, maxNodes);

            return middleware.Execute(cacheKey, () =>
            {
                var hierarchy = typeAnalysis.GetTypeHierarchy(assemblyPath, typeName, searchDirectories);
                if (hierarchy == null) return (ToolResponse)ToolErrors.TypeNotFound(contexts, assemblyPath, typeName, searchDirectories);

                IReadOnlyDictionary<string, string[]>? derivedBaseChains = null;
                if (scopePaths == null && hierarchy.DerivedTypes == null)
                    hierarchy = hierarchy with { Note = "derivedTypes not computed; pass additionalAssemblies to compute, or use find_implementations_of" };
                else if (scopePaths != null)
                {
                    var hits = reverseLookup.FindImplementations(
                        scopePaths, hierarchy.TypeName, new ReverseLookupOptions(), ProgressAdapter.ForPhase(progress), cancellationToken);
                    var derived = hits.Select(h => new DerivedTypeRef(h.TypeFullName, h.AssemblyPath, h.Kind)).ToArray();
                    hierarchy = hierarchy with { DerivedTypes = derived, Note = null };
                    derivedBaseChains = hits
                        .GroupBy(h => h.TypeFullName, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.First().BaseTypeChain, StringComparer.Ordinal);
                }

                if (normalizedFormat == "mermaid")
                    return (ToolResponse)HierarchyDiagram(hierarchy, maxNodes, derivedBaseChains);

                var envelope = JsonHelpers.Envelope("type.hierarchy", hierarchy);
                return (ToolResponse)(ResponseSizeHelper.ValidateEnvelopeSize(envelope, "get_type_hierarchy") ?? envelope);
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return ToolResponse.Result(Elicitation.AmbiguousType(elicitation, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "get type hierarchy"));
        }
    }

    private static string HierarchyDiagram(
        TypeHierarchy hierarchy, int maxNodes, IReadOnlyDictionary<string, string[]>? derivedBaseChains)
    {
        var diagram = Mermaid.ClassDiagram(hierarchy, maxNodes, derivedBaseChains);
        var result = new
        {
            typeName = hierarchy.TypeName,
            format = "mermaid",
            diagram = diagram.Diagram,
            nodeCount = diagram.NodeCount,
            edgeCount = diagram.EdgeCount,
            truncated = diagram.Truncated,
            note = diagram.Truncated ? Mermaid.TruncationNote(maxNodes) : hierarchy.Note
        };

        var envelope = JsonHelpers.Envelope("type.hierarchy", result);
        return ResponseSizeHelper.ValidateEnvelopeSize(envelope, "get_type_hierarchy") ?? envelope;
    }

    [McpServerTool(Title = "Get Generic Type Info", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Gets generic type parameters, constraints, and variance for generic types. Only useful for types where isGeneric=true. Lightweight response.")]
    public static string GetGenericTypeInfo(
        ITypeAnalysisService typeAnalysis,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.TypeName)] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return target.Error;
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return scope.Error;

            var cacheKey = CacheKeyHelper.Build("type.generic", scope.Stamp, typeName);
            return middleware.Execute(cacheKey, () =>
            {
                var genericInfo = typeAnalysis.GetGenericTypeInfo(assemblyPath, typeName, scope.SearchDirectories);
                if (genericInfo == null) return ToolErrors.TypeNotFound(contexts, assemblyPath, typeName, scope.SearchDirectories);
                var envelope = JsonHelpers.Envelope("type.generic", genericInfo);
                return ResponseSizeHelper.ValidateEnvelopeSize(envelope, "get_generic_type_info") ?? envelope;
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return Elicitation.AmbiguousType(elicitation, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "get generic type info");
        }
    }

    [McpServerTool(Title = "Get Type Attributes", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Gets custom attributes declared on a type (e.g., [Serializable], [Obsolete]). Returns attribute types and values. Lightweight response.")]
    public static string GetTypeAttributes(
        ITypeAnalysisService typeAnalysis,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.TypeName)] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return target.Error;
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return scope.Error;

            var cacheKey = CacheKeyHelper.Build("type.attributes", scope.Stamp, typeName);
            return middleware.Execute(cacheKey, () =>
            {
                var lookup = typeAnalysis.GetTypeAttributes(assemblyPath, typeName, scope.SearchDirectories);
                if (lookup == null) return ToolErrors.TypeNotFound(contexts, assemblyPath, typeName, scope.SearchDirectories);
                var (typeFullName, attributes) = lookup.Value;
                var envelope = JsonHelpers.Envelope("type.attributes", new { typeName = typeFullName, attributeCount = attributes.Length, attributes });
                return ResponseSizeHelper.ValidateEnvelopeSize(envelope, "get_type_attributes") ?? envelope;
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return Elicitation.AmbiguousType(elicitation, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "get attributes");
        }
    }

    [McpServerTool(Title = "Get Nested Types", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Gets nested/inner types declared within a type. Use for types with inner classes, structs, or enums. Lightweight response.")]
    public static string GetNestedTypes(
        ITypeAnalysisService typeAnalysis,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.TypeName)] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return target.Error;
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return scope.Error;

            var cacheKey = CacheKeyHelper.Build("type.nested", scope.Stamp, typeName);
            return middleware.Execute(cacheKey, () =>
            {
                var lookup = typeAnalysis.GetNestedTypes(assemblyPath, typeName, scope.SearchDirectories);
                if (lookup == null) return ToolErrors.TypeNotFound(contexts, assemblyPath, typeName, scope.SearchDirectories);
                var (typeFullName, nested) = lookup.Value;
                var envelope = JsonHelpers.Envelope("type.nested", new { typeName = typeFullName, nestedTypeCount = nested.Length, nested });
                return ResponseSizeHelper.ValidateEnvelopeSize(envelope, "get_nested_types") ?? envelope;
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return Elicitation.AmbiguousType(elicitation, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "get nested types");
        }
    }
}
