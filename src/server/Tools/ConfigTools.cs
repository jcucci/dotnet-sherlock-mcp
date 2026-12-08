using System.ComponentModel;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ProjectEvaluation;
using Sherlock.MCP.Runtime.SourceLink;
using Sherlock.MCP.Server.Shared;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class ConfigTools
{
    [McpServerTool(Title = "Get Runtime Options", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Gets current runtime configuration (default page sizes, cache TTL, limits, source fetching, project evaluation). Use to understand current settings before update_runtime_options.")]
    public static string GetRuntimeOptions(RuntimeOptions options) =>
        FormatOptions(options.Snapshot());

    [McpServerTool(Title = "Update Runtime Options", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Updates runtime configuration. Reduce defaultMaxItems for smaller responses, increase cacheTtlSeconds for better performance. Omit fields to keep current values.")]
    public static string UpdateRuntimeOptions(
        RuntimeOptions options,
        [Description("Default page size (maxItems), between 1 and 1000")] int? defaultMaxItems = null,
        [Description("Cache TTL in seconds, between 1 and 86400")] int? cacheTtlSeconds = null,
        [Description("Maximum assemblies kept loaded in the inspection cache, between 1 and 1024")] int? maxLoadedAssemblies = null,
        [Description("Maximum cached tool responses kept in memory, between 1 and 10000")] int? maxCachedResponses = null,
        [Description("Maximum estimated bytes of cached tool responses kept in memory, between 1 and 1073741824")] long? maxCachedBytes = null,
        [Description("Maximum assembly handles kept in the on-disk handle registry, between 1 and 10000")] int? maxAssemblyHandles = null,
        [Description("Source Link fetching for get_member_source: 'off', 'known-hosts' (only sourceFetchHosts) or 'any'")] string? sourceFetch = null,
        [Description("Add hosts get_member_source may fetch Source Link files from, e.g. 'git.example.com' or '*.example.com'")] string[]? addSourceFetchHosts = null,
        [Description("Remove hosts from sourceFetchHosts")] string[]? removeSourceFetchHosts = null,
        [Description("Project analysis: 'auto' (evaluate with the installed .NET SDK's MSBuild, falling back to XML parsing) or 'off' (XML parsing only)")] string? projectEvaluation = null)
    {
        if (ValidateRange(defaultMaxItems, nameof(defaultMaxItems), 1, RuntimeOptions.MaxDefaultMaxItems) is { } defaultMaxItemsError)
            return defaultMaxItemsError;
        if (ValidateRange(cacheTtlSeconds, nameof(cacheTtlSeconds), 1, RuntimeOptions.MaxCacheTtlSeconds) is { } cacheTtlError)
            return cacheTtlError;
        if (ValidateRange(maxLoadedAssemblies, nameof(maxLoadedAssemblies), 1, RuntimeOptions.MaxLoadedAssembliesLimit) is { } maxLoadedError)
            return maxLoadedError;
        if (ValidateRange(maxCachedResponses, nameof(maxCachedResponses), 1, RuntimeOptions.MaxCachedResponsesLimit) is { } maxCachedError)
            return maxCachedError;
        if (ValidateRange(maxCachedBytes, nameof(maxCachedBytes), 1L, RuntimeOptions.MaxCachedBytesLimit) is { } maxCachedBytesError)
            return maxCachedBytesError;
        if (ValidateRange(maxAssemblyHandles, nameof(maxAssemblyHandles), 1, RuntimeOptions.MaxAssemblyHandlesLimit) is { } maxHandlesError)
            return maxHandlesError;

        SourceFetchMode? fetchMode = null;
        if (sourceFetch != null)
        {
            if (!RuntimeOptions.TryParseSourceFetch(sourceFetch, out var parsedFetch))
                return JsonHelpers.Error("InvalidArgument", "sourceFetch must be 'off', 'known-hosts' or 'any'");
            fetchMode = parsedFetch;
        }

        ProjectEvaluationMode? evaluationMode = null;
        if (projectEvaluation != null)
        {
            if (!RuntimeOptions.TryParseProjectEvaluation(projectEvaluation, out var parsedEvaluation))
                return JsonHelpers.Error("InvalidArgument", "projectEvaluation must be 'auto' or 'off'");
            evaluationMode = parsedEvaluation;
        }

        var snapshot = options.Update(
            defaultMaxItems: defaultMaxItems,
            cacheTtlSeconds: cacheTtlSeconds,
            maxLoadedAssemblies: maxLoadedAssemblies,
            maxCachedResponses: maxCachedResponses,
            maxCachedBytes: maxCachedBytes,
            maxAssemblyHandles: maxAssemblyHandles,
            sourceFetch: fetchMode,
            addSourceFetchHosts: addSourceFetchHosts,
            removeSourceFetchHosts: removeSourceFetchHosts,
            projectEvaluation: evaluationMode);

        return FormatOptions(snapshot);
    }

    private static string? ValidateRange(int? value, string name, int min, int max) =>
        value is { } v && (v < min || v > max)
            ? JsonHelpers.Error("InvalidArgument", $"{name} must be between {min} and {max}")
            : null;

    private static string? ValidateRange(long? value, string name, long min, long max) =>
        value is { } v && (v < min || v > max)
            ? JsonHelpers.Error("InvalidArgument", $"{name} must be between {min} and {max}")
            : null;

    private static string FormatOptions(RuntimeOptionsSnapshot snapshot)
    {
        var result = new
        {
            defaultMaxItems = snapshot.DefaultMaxItems,
            cacheTtlSeconds = snapshot.CacheTtlSeconds,
            maxLoadedAssemblies = snapshot.MaxLoadedAssemblies,
            maxCachedResponses = snapshot.MaxCachedResponses,
            maxCachedBytes = snapshot.MaxCachedBytes,
            maxAssemblyHandles = snapshot.MaxAssemblyHandles,
            sourceFetch = SourceFetchName(snapshot.SourceFetch),
            sourceFetchHosts = snapshot.SourceFetchHosts,
            projectEvaluation = ProjectEvaluationName(snapshot.ProjectEvaluation)
        };

        return JsonHelpers.Envelope("runtime.options", result);
    }

    private static string SourceFetchName(SourceFetchMode mode) => mode switch
    {
        SourceFetchMode.Off => "off",
        SourceFetchMode.AnyHost => "any",
        _ => "known-hosts"
    };

    private static string ProjectEvaluationName(ProjectEvaluationMode mode) =>
        mode == ProjectEvaluationMode.Off ? "off" : "auto";
}
