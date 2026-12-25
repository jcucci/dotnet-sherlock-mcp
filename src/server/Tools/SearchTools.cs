using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.Search;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;
using System.Text.Json;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class SearchTools
{
    private static readonly HashSet<string> ValidKinds =
        new(StringComparer.OrdinalIgnoreCase) { "method", "property", "field", "event", "type" };

    private static readonly char[] KindSeparators = { ',', '|' };

    [McpServerTool(Title = "Search Members", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<SearchMembersData>))]
    [Description("Searches an assembly for members/types whose name contains a substring when the declaring type is unknown (inverse of get_type_members). Filter with memberKinds; returns declaringType, memberKind, name, and signature.")]
    public static CallToolResult SearchMembers(
        ISearchService searchService,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description("Required name substring to match")] string nameContains,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description("CSV filter: method|property|field|event|type (default: all)")] string? memberKinds = null,
        [Description(ParameterDescriptions.IncludeNonPublicTypesAndMembers)] bool includeNonPublic = false,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            if (string.IsNullOrWhiteSpace(nameContains))
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", "nameContains is required"));

            IReadOnlySet<string>? kinds = null;
            string normalizedKinds = "all";
            if (!string.IsNullOrWhiteSpace(memberKinds))
            {
                var parsed = memberKinds
                    .Split(KindSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(k => k.ToLowerInvariant())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var invalid = parsed.Where(k => !ValidKinds.Contains(k)).ToArray();
                if (invalid.Length > 0)
                    return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", $"Unknown memberKinds: {string.Join(", ", invalid)}. Valid: method, property, field, event, type."));
                if (parsed.Count > 0)
                {
                    kinds = parsed;
                    normalizedKinds = string.Join(",", parsed.OrderBy(k => k, StringComparer.Ordinal));
                }
            }

            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return ToolResponse.Result(scope.Error);

            var saltSeed = CacheKeyHelper.Build(
                "search.members.salt",
                scope.Stamp, nameContains, normalizedKinds, caseSensitive, includeNonPublic);
            if (!PageRequest.TryCreate(
                runtimeOptions, "search_members", saltSeed, maxItems, continuationToken,
                out var paging, out var pagingError, skip: skip))
                return ToolResponse.Result(pagingError!);

            var cacheKey = CacheKeyHelper.Build(
                "search.members",
                scope.Stamp, nameContains, normalizedKinds, caseSensitive, includeNonPublic, paging.PageSize, paging.Offset);

            return middleware.Execute(cacheKey, () =>
            {
                var options = new SearchOptions(
                    CaseSensitive: caseSensitive,
                    IncludeNonPublic: includeNonPublic,
                    MemberKinds: kinds);

                var pageResult = searchService.SearchMembers(assemblyPath, nameContains, options, paging.Offset, paging.PageSize, scope.SearchDirectories, cancellationToken);
                var page = pageResult.Items;
                var nextToken = paging.NextToken(page.Length, pageResult.Total);

                var results = page.Select(h => new
                {
                    declaringType = h.DeclaringType,
                    memberKind = h.MemberKind,
                    name = h.Name,
                    signature = h.Signature
                }).ToArray();

                var serializedResults = RawJson.Serialize(results);
                var result = new
                {
                    assemblyPath,
                    nameContains,
                    total = pageResult.Total,
                    count = page.Length,
                    nextToken,
                    pagination = PaginationMetadata.Create(pageResult.Total, page.Length, nextToken, serializedResults.CharCount),
                    results = serializedResults
                };

                var envelope = JsonHelpers.Envelope("search.members", result);
                var links = ResourceUris.TypeLinks(page.Select(h => (assemblyPath, h.TypeMetadataName)));
                if (ResponseSizeHelper.ValidateEnvelopeSize(envelope, links, "search_members") is { } sizeError)
                    return sizeError;

                return new ToolResponse(envelope, links);
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "search members"));
        }
    }
}
