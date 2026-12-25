using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class ReverseLookupTools
{
    private const int MaxFindReferencesHardCap = 10_000;

    [McpServerTool(Title = "Find Implementations Of", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(HintedToolEnvelope<ReverseLookupData<ImplementationItem>>))]
    [Description("Finds types implementing an interface or deriving from a base type across assemblies (simple, full, or open-generic names). projection=full adds assemblyPath, matchedInterfaces, and baseTypeChain.")]
    public static CallToolResult FindImplementationsOf(
        IReverseLookupService reverseLookup,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description("Interface or base type (simple, full, or open-generic)")] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.IncludeNonPublicTypes)] bool includeNonPublic = false,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle, additionalAssemblies);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            additionalAssemblies = target.AdditionalAssemblies;
            var scope = AssemblyScope.BuildAndValidate(assemblyPath, additionalAssemblies);
            if (scope.Error != null) return ToolResponse.Result(scope.Error);

            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            var scopeKey = CacheKeyHelper.AssemblyScopeStamp(scope.Paths);
            var saltSeed = CacheKeyHelper.Build(
                "reverselookup.implementations.salt",
                scopeKey, typeName, caseSensitive, includeNonPublic);
            if (!PageRequest.TryCreate(
                runtimeOptions, "find_implementations_of", saltSeed, maxItems, continuationToken,
                out var paging, out var pagingError, skip: skip))
                return ToolResponse.Result(pagingError!);

            var cacheKey = CacheKeyHelper.Build(
                "reverselookup.implementations",
                scopeKey, typeName, caseSensitive, includeNonPublic, paging.PageSize, paging.Offset, normalizedProjection);

            return middleware.Execute(cacheKey, () =>
            {
                var options = new ReverseLookupOptions(CaseSensitive: caseSensitive, IncludeNonPublic: includeNonPublic);
                var allHits = reverseLookup.FindImplementations(scope.Paths, typeName, options, ProgressAdapter.ForPhase(progress), cancellationToken);

                var page = allHits.Skip(paging.Offset).Take(paging.PageSize).ToArray();
                var nextToken = paging.NextToken(page.Length, allHits.Length);

                object results = normalizedProjection == "summary"
                    ? page.Select(h => new { typeFullName = h.TypeFullName, kind = h.Kind }).ToArray()
                    : page.Select(h => new
                    {
                        typeFullName = h.TypeFullName,
                        kind = h.Kind,
                        assemblyPath = h.AssemblyPath,
                        matchedInterfaces = h.MatchedInterfaces,
                        baseTypeChain = h.BaseTypeChain
                    }).ToArray();

                var serializedResults = RawJson.Serialize(results);
                var result = new
                {
                    typeName,
                    scope = scope.Paths,
                    projection = normalizedProjection,
                    total = allHits.Length,
                    count = page.Length,
                    nextToken,
                    pagination = PaginationMetadata.Create(allHits.Length, page.Length, nextToken, serializedResults.CharCount),
                    results = serializedResults
                };
                var envelope = JsonHelpers.Envelope("reverselookup.implementations", result, ToolHints.ForTypeName(typeName));
                var links = ResourceUris.TypeLinks(page.Select(h => (h.AssemblyPath, h.TypeMetadataName ?? h.TypeFullName)));
                if (ResponseSizeHelper.ValidateEnvelopeSize(envelope, links, "find_implementations_of") is { } sizeError)
                    return sizeError;

                return new ToolResponse(envelope, links);
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "find implementations"));
        }
    }

    [McpServerTool(Title = "Find Methods Returning", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<ReverseLookupData<MethodReturnItem>>))]
    [Description("Finds methods returning a given type across assemblies (supports open generics). projection=full adds assemblyPath, returnType, and isStatic.")]
    public static CallToolResult FindMethodsReturning(
        IReverseLookupService reverseLookup,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description("Return type (simple, full, or open-generic)")] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.IncludeNonPublicTypesAndMembers)] bool includeNonPublic = false,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle, additionalAssemblies);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            additionalAssemblies = target.AdditionalAssemblies;
            var scope = AssemblyScope.BuildAndValidate(assemblyPath, additionalAssemblies);
            if (scope.Error != null) return ToolResponse.Result(scope.Error);

            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            var scopeKey = CacheKeyHelper.AssemblyScopeStamp(scope.Paths);
            var saltSeed = CacheKeyHelper.Build(
                "reverselookup.returning.salt",
                scopeKey, typeName, caseSensitive, includeNonPublic);
            if (!PageRequest.TryCreate(
                runtimeOptions, "find_methods_returning", saltSeed, maxItems, continuationToken,
                out var paging, out var pagingError, skip: skip))
                return ToolResponse.Result(pagingError!);

            var cacheKey = CacheKeyHelper.Build(
                "reverselookup.returning",
                scopeKey, typeName, caseSensitive, includeNonPublic, paging.PageSize, paging.Offset, normalizedProjection);

            return middleware.Execute(cacheKey, () =>
            {
                var options = new ReverseLookupOptions(CaseSensitive: caseSensitive, IncludeNonPublic: includeNonPublic);
                var allHits = reverseLookup.FindMethodsReturning(scope.Paths, typeName, options, ProgressAdapter.ForPhase(progress), cancellationToken);

                var page = allHits.Skip(paging.Offset).Take(paging.PageSize).ToArray();
                var nextToken = paging.NextToken(page.Length, allHits.Length);

                object results = normalizedProjection == "summary"
                    ? page.Select(h => new
                    {
                        declaringType = h.DeclaringTypeFullName,
                        methodName = h.MethodName,
                        signature = h.Signature
                    }).ToArray()
                    : page.Select(h => new
                    {
                        declaringType = h.DeclaringTypeFullName,
                        methodName = h.MethodName,
                        signature = h.Signature,
                        assemblyPath = h.AssemblyPath,
                        returnType = h.ReturnTypeFriendlyName,
                        isStatic = h.IsStatic
                    }).ToArray();

                var serializedResults = RawJson.Serialize(results);
                var result = new
                {
                    typeName,
                    scope = scope.Paths,
                    projection = normalizedProjection,
                    total = allHits.Length,
                    count = page.Length,
                    nextToken,
                    pagination = PaginationMetadata.Create(allHits.Length, page.Length, nextToken, serializedResults.CharCount),
                    results = serializedResults
                };
                var envelope = JsonHelpers.Envelope("reverselookup.returning", result);
                var links = ResourceUris.TypeLinks(page.Select(h => (h.AssemblyPath, h.TypeMetadataName ?? h.DeclaringTypeFullName)));
                if (ResponseSizeHelper.ValidateEnvelopeSize(envelope, links, "find_methods_returning") is { } sizeError)
                    return sizeError;

                return new ToolResponse(envelope, links);
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "find methods by return type"));
        }
    }

    [McpServerTool(Title = "Find Extension Methods For", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(HintedToolEnvelope<ReverseLookupData<ExtensionMethodHitItem>>))]
    [Description("Finds classic extension methods and C# 14 extension-block methods, properties, and indexers targeting a type across assemblies (supports open generics). projection=full adds assemblyPath and extendedType.")]
    public static CallToolResult FindExtensionMethodsFor(
        IReverseLookupService reverseLookup,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description("Target type (simple, full, or open-generic)")] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.IncludeNonPublicTypesAndMembers)] bool includeNonPublic = false,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle, additionalAssemblies);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            additionalAssemblies = target.AdditionalAssemblies;
            var scope = AssemblyScope.BuildAndValidate(assemblyPath, additionalAssemblies);
            if (scope.Error != null) return ToolResponse.Result(scope.Error);

            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            var scopeKey = CacheKeyHelper.AssemblyScopeStamp(scope.Paths);
            var saltSeed = CacheKeyHelper.Build(
                "reverselookup.extensions.salt",
                scopeKey, typeName, caseSensitive, includeNonPublic);
            if (!PageRequest.TryCreate(
                runtimeOptions, "find_extension_methods_for", saltSeed, maxItems, continuationToken,
                out var paging, out var pagingError, skip: skip))
                return ToolResponse.Result(pagingError!);

            var cacheKey = CacheKeyHelper.Build(
                "reverselookup.extensions",
                scopeKey, typeName, caseSensitive, includeNonPublic, paging.PageSize, paging.Offset, normalizedProjection);

            return middleware.Execute(cacheKey, () =>
            {
                var options = new ReverseLookupOptions(CaseSensitive: caseSensitive, IncludeNonPublic: includeNonPublic);
                var allHits = reverseLookup.FindExtensionMethodsFor(scope.Paths, typeName, options, ProgressAdapter.ForPhase(progress), cancellationToken);

                var page = allHits.Skip(paging.Offset).Take(paging.PageSize).ToArray();
                var nextToken = paging.NextToken(page.Length, allHits.Length);

                object results = normalizedProjection == "summary"
                    ? page.Select(ExtensionHitSummary.From).ToArray()
                    : page.Select(ExtensionHitFull.From).ToArray();

                var serializedResults = RawJson.Serialize(results);
                var result = new
                {
                    typeName,
                    scope = scope.Paths,
                    projection = normalizedProjection,
                    total = allHits.Length,
                    count = page.Length,
                    nextToken,
                    pagination = PaginationMetadata.Create(allHits.Length, page.Length, nextToken, serializedResults.CharCount),
                    results = serializedResults
                };
                var envelope = JsonHelpers.Envelope("reverselookup.extensions", result, ToolHints.ForTypeName(typeName));
                var links = ResourceUris.TypeLinks(page.Select(h => (h.AssemblyPath, h.TypeMetadataName ?? h.DeclaringTypeFullName)));
                if (ResponseSizeHelper.ValidateEnvelopeSize(envelope, links, "find_extension_methods_for") is { } sizeError)
                    return sizeError;

                return new ToolResponse(envelope, links);
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "find extension methods"));
        }
    }

    [McpServerTool(Title = "Find References To", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(HintedToolEnvelope<ReferencesData>))]
    [Description("Finds references to a type across assemblies (inheritance, constraints, signatures, attributes, extension blocks). Set analysisDepth=il for inbound IL callers. Bounded by hardCap (check truncated). projection=full adds assemblyPath, signature, and dedupeKey.")]
    public static CallToolResult FindReferencesTo(
        IReverseLookupService reverseLookup,
        IIlAnalysisService ilAnalysis,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description("Target type (simple, full, or open-generic)")] string typeName,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.IncludeNonPublicTypesAndMembers)] bool includeNonPublic = false,
        [Description("signatures (default) or il (also scans method bodies for inbound callers; slower)")] string analysisDepth = "signatures",
        [Description(ParameterDescriptions.MaxItems25)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle, additionalAssemblies);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            additionalAssemblies = target.AdditionalAssemblies;
            var scope = AssemblyScope.BuildAndValidate(assemblyPath, additionalAssemblies);
            if (scope.Error != null) return ToolResponse.Result(scope.Error);

            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            var normalizedDepth = (analysisDepth ?? "signatures").Trim().ToLowerInvariant();
            if (normalizedDepth != "signatures" && normalizedDepth != "il")
                return ToolResponse.Result(JsonHelpers.Error("InvalidAnalysisDepth", "analysisDepth must be 'signatures' or 'il'"));

            var pageSize = PageRequest.ResolvePageSize(runtimeOptions, "find_references_to", maxItems);
            var hardCap = (int)Math.Clamp((long)pageSize * 4, 500, MaxFindReferencesHardCap);
            var scopeKey = CacheKeyHelper.AssemblyScopeStamp(scope.Paths);
            var saltSeed = CacheKeyHelper.Build(
                "reverselookup.references.salt",
                scopeKey, typeName, caseSensitive, includeNonPublic, normalizedDepth, hardCap);
            if (!PageRequest.TryCreate(pageSize, saltSeed, continuationToken, out var paging, out var pagingError, skip: skip))
                return ToolResponse.Result(pagingError!);

            var cacheKey = CacheKeyHelper.Build(
                "reverselookup.references",
                scopeKey, typeName, caseSensitive, includeNonPublic, normalizedDepth, hardCap, paging.PageSize, paging.Offset, normalizedProjection);

            return middleware.Execute(cacheKey, () =>
            {
                var options = new ReverseLookupOptions(
                    CaseSensitive: caseSensitive,
                    IncludeNonPublic: includeNonPublic,
                    HardCap: hardCap);

                var phaseCount = normalizedDepth == "il" ? 2 : 1;
                var scanResult = reverseLookup.FindReferences(
                    scope.Paths, typeName, options, ProgressAdapter.ForPhase(progress, phase: 0, phaseCount), cancellationToken);
                var allHits = scanResult.Hits;
                var truncated = scanResult.Truncated;

                if (normalizedDepth == "il")
                {
                    var inbound = ilAnalysis.FindInboundCallers(
                        scope.Paths, typeName, options, ProgressAdapter.ForPhase(progress, phase: 1, phaseCount), cancellationToken);
                    if (inbound.Hits.Length > 0)
                    {
                        var inboundHits = inbound.Hits.Select(h => new ReferenceHit(
                            AssemblyPath: h.AssemblyPath,
                            DeclaringTypeFullName: h.CallerTypeFullName,
                            MemberKind: "method",
                            MemberName: h.CallerMethod,
                            ReferenceKind: h.ReferenceKind,
                            Signature: $"{h.CallerMethod} -> {h.TargetMember}",
                            DedupeKey: $"{h.CallerTypeFullName}|method|{h.CallerMethod}|{h.ReferenceKind}|{h.TargetMember}",
                            TypeMetadataName: h.CallerTypeFullName));

                        allHits = allHits.Concat(inboundHits)
                            .OrderBy(h => h.AssemblyPath, StringComparer.Ordinal)
                            .ThenBy(h => h.DeclaringTypeFullName, StringComparer.Ordinal)
                            .ThenBy(h => h.MemberKind, StringComparer.Ordinal)
                            .ThenBy(h => h.MemberName, StringComparer.Ordinal)
                            .ThenBy(h => h.ReferenceKind, StringComparer.Ordinal)
                            .ThenBy(h => h.DedupeKey, StringComparer.Ordinal)
                            .ToArray();
                    }
                    truncated = truncated || inbound.Truncated;
                }

                var page = allHits.Skip(paging.Offset).Take(paging.PageSize).ToArray();
                var nextToken = paging.NextToken(page.Length, allHits.Length);

                object results = normalizedProjection == "summary"
                    ? page.Select(h => new
                    {
                        declaringType = h.DeclaringTypeFullName,
                        memberKind = h.MemberKind,
                        memberName = h.MemberName,
                        referenceKind = h.ReferenceKind
                    }).ToArray()
                    : page.Select(h => new
                    {
                        declaringType = h.DeclaringTypeFullName,
                        memberKind = h.MemberKind,
                        memberName = h.MemberName,
                        referenceKind = h.ReferenceKind,
                        assemblyPath = h.AssemblyPath,
                        signature = h.Signature,
                        dedupeKey = h.DedupeKey
                    }).ToArray();

                var serializedResults = RawJson.Serialize(results);
                var result = new
                {
                    typeName,
                    scope = scope.Paths,
                    projection = normalizedProjection,
                    total = allHits.Length,
                    count = page.Length,
                    truncated,
                    hardCap,
                    nextToken,
                    pagination = PaginationMetadata.Create(allHits.Length, page.Length, nextToken, serializedResults.CharCount),
                    results = serializedResults
                };

                var envelope = JsonHelpers.Envelope("reverselookup.references", result, ToolHints.ForTypeName(typeName));
                var links = ResourceUris.TypeLinks(page.Select(h => (h.AssemblyPath, h.TypeMetadataName ?? h.DeclaringTypeFullName)));
                if (ResponseSizeHelper.ValidateEnvelopeSize(envelope, links, "find_references_to") is { } sizeError)
                    return sizeError;

                return new ToolResponse(envelope, links);
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "find references"));
        }
    }

    private sealed record ExtensionHitSummary(
        [property: JsonPropertyName("declaringType")] string DeclaringType,
        [property: JsonPropertyName("methodName")] string MethodName,
        [property: JsonPropertyName("signature")] string Signature,
        [property: JsonPropertyName("memberKind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MemberKind)
    {
        public static ExtensionHitSummary From(ExtensionMethodHit hit) =>
            new(hit.DeclaringTypeFullName, hit.MethodName, hit.Signature, KindOrNull(hit));
    }

    private sealed record ExtensionHitFull(
        [property: JsonPropertyName("declaringType")] string DeclaringType,
        [property: JsonPropertyName("methodName")] string MethodName,
        [property: JsonPropertyName("signature")] string Signature,
        [property: JsonPropertyName("memberKind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MemberKind,
        [property: JsonPropertyName("assemblyPath")] string AssemblyPath,
        [property: JsonPropertyName("extendedType")] string ExtendedType)
    {
        public static ExtensionHitFull From(ExtensionMethodHit hit) =>
            new(hit.DeclaringTypeFullName, hit.MethodName, hit.Signature, KindOrNull(hit), hit.AssemblyPath, hit.ExtendedTypeFriendlyName);
    }

    private static string? KindOrNull(ExtensionMethodHit hit) => hit.MemberKind == "method" ? null : hit.MemberKind;
}
