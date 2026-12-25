using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ApiDiff;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class ApiDiffTools
{
    private const string ToolName = "compare_api_surface";

    [McpServerTool(Title = "Compare API Surface", ReadOnly = true, Destructive = false, OpenWorld = false, Idempotent = true, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<ApiDiffData>))]
    [Description("Diffs public API between two assembly versions (left=old, right=new) and flags breaking changes. Accepts paths, handles, or cached NuGet Package.Id[@version]. Summary returns counts and breaking changes; projection=full adds all changes with signatures and reasons.")]
    public static async Task<CallToolResult> CompareApiSurface(
        IApiDiffService apiDiff,
        IProjectAnalysisService projects,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description("Old side: assembly path, asm_ handle, or cached Package.Id[@version]")] string left,
        [Description("New side: assembly path, asm_ handle, or cached Package.Id[@version]")] string right,
        [Description("NuGet target framework (e.g. net8.0); defaults to best shared TFM")] string? tfm = null,
        [Description("Namespace prefix filter (case-insensitive)")] string? namespaceFilter = null,
        [Description("With projection=full, return breaking changes only")] bool breakingOnly = false,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.MaxItems100)] int? maxItems = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            var leftResult = await ApiDiffSideResolver.ResolveAsync(nameof(left), left, tfm, handles, projects);
            if (leftResult.Error != null)
                return ToolResponse.Result(leftResult.Error);
            var rightResult = await ApiDiffSideResolver.ResolveAsync(nameof(right), right, tfm, handles, projects);
            if (rightResult.Error != null)
                return ToolResponse.Result(rightResult.Error);
            var (leftSide, rightSide, tfmWarning) = tfm == null
                ? await ApiDiffSideResolver.AlignTfmsAsync(leftResult.Side!, rightResult.Side!, projects)
                : (leftResult.Side!, rightResult.Side!, null);

            var leftScope = DependencyScope.Build(leftSide.AssemblyPath, leftSide.AdditionalAssemblies);
            if (leftScope.Error != null)
                return ToolResponse.Result(leftScope.Error);
            var rightScope = DependencyScope.Build(rightSide.AssemblyPath, rightSide.AdditionalAssemblies);
            if (rightScope.Error != null)
                return ToolResponse.Result(rightScope.Error);

            var normalizedNamespace = string.IsNullOrWhiteSpace(namespaceFilter) ? null : namespaceFilter.Trim();
            var saltSeed = CacheKeyHelper.Build(
                "api.compare.salt", leftScope.Stamp, rightScope.Stamp, normalizedNamespace, breakingOnly, normalizedProjection);
            if (!PageRequest.TryCreate(runtimeOptions, ToolName, saltSeed, maxItems, continuationToken, out var paging, out var pagingError))
                return ToolResponse.Result(pagingError!);

            var diffCacheKey = CacheKeyHelper.Build(
                "api.compare.diff", leftScope.Stamp, rightScope.Stamp, normalizedNamespace);
            var pageCacheKey = CacheKeyHelper.Build(
                "api.compare", leftScope.Stamp, rightScope.Stamp, leftSide.Source, rightSide.Source, leftSide.PackageId, leftSide.PackageVersion,
                rightSide.PackageId, rightSide.PackageVersion, normalizedNamespace, breakingOnly, normalizedProjection, paging.PageSize, paging.Offset);

            return middleware.Execute(pageCacheKey, () =>
            {
                var diff = middleware.GetOrCreate(diffCacheKey, () => apiDiff.Compare(
                    leftSide.AssemblyPath, leftScope.SearchDirectories, rightSide.AssemblyPath, rightScope.SearchDirectories,
                    normalizedNamespace, cancellationToken), noCache);

                var listed = diff.Changes
                    .Where(change => change.Breaking || (normalizedProjection == "full" && !breakingOnly))
                    .ToArray();
                var page = listed.Skip(paging.Offset).Take(paging.PageSize).ToArray();
                var nextToken = paging.NextToken(page.Length, listed.Length);

                object changes = normalizedProjection == "summary"
                    ? page.Select(SummaryItem).ToArray()
                    : page.Select(FullItem).ToArray();
                var serializedChanges = RawJson.Serialize(changes);
                var result = new
                {
                    left = SideInfo(leftSide, diff.Left),
                    right = SideInfo(rightSide, diff.Right),
                    projection = normalizedProjection,
                    breakingOnly,
                    namespaceFilter = normalizedNamespace,
                    counts = Counts(diff.Changes),
                    total = listed.Length,
                    count = page.Length,
                    nextToken,
                    pagination = PaginationMetadata.Create(listed.Length, page.Length, nextToken, serializedChanges.CharCount),
                    warnings = tfmWarning == null ? diff.Warnings : [tfmWarning, .. diff.Warnings],
                    changes = serializedChanges
                };

                var envelope = JsonHelpers.Envelope("api.compare", result);
                return (ToolResponse)(ResponseSizeHelper.ValidateSerializedSize(envelope, ToolName) ?? envelope);
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "compare API surfaces"));
        }
    }

    private static object SideInfo(ApiDiffSide side, ApiAssemblyIdentity identity) => new
    {
        source = side.Source,
        assemblyPath = side.AssemblyPath,
        assemblyName = identity.Name,
        assemblyVersion = identity.Version,
        packageId = side.PackageId,
        packageVersion = side.PackageVersion,
        tfm = side.Tfm
    };

    private static object Counts(IReadOnlyList<ApiChange> changes) => new
    {
        typesAdded = Count(changes, ApiChangeScope.Type, ApiChangeKind.Added),
        typesRemoved = Count(changes, ApiChangeScope.Type, ApiChangeKind.Removed),
        typesChanged = Count(changes, ApiChangeScope.Type, ApiChangeKind.Changed),
        membersAdded = Count(changes, ApiChangeScope.Member, ApiChangeKind.Added),
        membersRemoved = Count(changes, ApiChangeScope.Member, ApiChangeKind.Removed),
        membersChanged = Count(changes, ApiChangeScope.Member, ApiChangeKind.Changed),
        breaking = changes.Count(change => change.Breaking)
    };

    private static int Count(IReadOnlyList<ApiChange> changes, ApiChangeScope scope, ApiChangeKind kind) =>
        changes.Count(change => change.Scope == scope && change.Change == kind);

    private static object SummaryItem(ApiChange change) => new
    {
        change = ChangeName(change.Change),
        scope = ScopeName(change.Scope),
        type = change.TypeName,
        memberKind = change.MemberKind,
        member = change.MemberName,
        breaking = change.Breaking,
        signature = change.RightSignature ?? change.LeftSignature ?? string.Empty,
        reason = Reason(change)
    };

    private static object FullItem(ApiChange change) => new
    {
        change = ChangeName(change.Change),
        scope = ScopeName(change.Scope),
        type = change.TypeName,
        memberKind = change.MemberKind,
        member = change.MemberName,
        breaking = change.Breaking,
        signature = change.RightSignature ?? change.LeftSignature ?? string.Empty,
        reason = Reason(change),
        leftSignature = change.LeftSignature,
        rightSignature = change.RightSignature,
        reasons = change.Reasons.Select(r => new { description = r.Description, breaking = r.Breaking }).ToArray()
    };

    private static string? Reason(ApiChange change)
    {
        var reasons = change.Breaking ? change.Reasons.Where(r => r.Breaking) : change.Reasons;
        var text = string.Join("; ", reasons.Select(r => r.Description));
        return text.Length > 0 ? text : null;
    }

    private static string ChangeName(ApiChangeKind kind) => kind switch
    {
        ApiChangeKind.Added => "added",
        ApiChangeKind.Removed => "removed",
        _ => "changed"
    };

    private static string ScopeName(ApiChangeScope scope) => scope == ApiChangeScope.Type ? "type" : "member";
}
