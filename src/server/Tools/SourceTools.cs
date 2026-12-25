using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Decompilation;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.SourceLink;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;
using System.Reflection;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class SourceTools
{
    private const string MixedOrigin = "mixed";

    [McpServerTool(Title = "Get Member Source", ReadOnly = true, Destructive = false, OpenWorld = true, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<MemberSourceData>))]
    [Description("Returns a member's original source from its portable PDB (embedded, local file, or known-host Source Link), falling back to decompiled C# per overload (origin reports which). Returns all overloads unless parameterTypes narrows it; paged by line. Prefer over decompile_member.")]
    public static async Task<CallToolResult> GetMemberSource(
        IOriginalSourceService sources,
        IDecompilerService decompiler,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.DeclaringTypeName)] string typeName,
        [Description("Member name (.ctor or .cctor for constructors)")] string memberName,
        [Description(ParameterDescriptions.ParameterTypes)] string? parameterTypes = null,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalDependencyAssemblies)] string[]? additionalAssemblies = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.IncludeNonPublicMembers)] bool includeNonPublic = true,
        [Description(ParameterDescriptions.MaxLines)] int maxLines = SourcePager.DefaultMaxLines,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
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
            if (string.IsNullOrWhiteSpace(typeName))
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", "typeName is required"));
            if (string.IsNullOrWhiteSpace(memberName))
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", "memberName is required"));
            if (DecompilationTools.MaxLinesError(maxLines) is { } maxLinesError)
                return ToolResponse.Result(maxLinesError);
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return ToolResponse.Result(scope.Error);

            var cacheKey = CacheKeyHelper.Build(
                "source.member", CacheKeyHelper.PdbStamp(scope.Stamp, assemblyPath), sources.PolicyStamp,
                typeName, memberName, parameterTypes, caseSensitive, includeNonPublic);
            var salt = TokenHelper.MakeSalt(cacheKey);
            if (!SourcePager.TryReadOffset(continuationToken, salt, out var offset))
                return ToolResponse.Result(SourcePager.InvalidToken());

            var document = await middleware.ExecuteCachedAsync(cacheKey, async () =>
            {
                using var lease = contexts.Acquire(assemblyPath, scope.SearchDirectories);
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var type = TypeNameResolver.Resolve(lease.Assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
                if (type == null) return (PagedSourceDocument.Error(ToolErrors.TypeNotFound(lease.Context, typeName)), 0, false);
                if (!Equals(type.Assembly, lease.Assembly)) return (PagedSourceDocument.Error(DecompilationTools.TypeForwarded(type, assemblyPath)), 0, false);

                var named = DecompilationTargets.SelectMembers(type, memberName, parameterTypes: null, comparison, includeNonPublic);
                if (named.Count == 0) return (PagedSourceDocument.Error(ToolErrors.MemberNotFound(type, memberName)), 0, false);

                var members = parameterTypes == null
                    ? named
                    : DecompilationTargets.SelectMembers(type, memberName, parameterTypes, comparison, includeNonPublic);
                if (members.Count == 0) return (PagedSourceDocument.Error(DecompilationTools.OverloadNotFound(type, memberName, parameterTypes!, named)), 0, false);

                var originals = await sources.GetSourcesAsync(assemblyPath, members, cancellationToken);
                var texts = FillWithDecompiled(originals, members, assemblyPath, scope.SearchDirectories, decompiler, cancellationToken);
                var origins = originals.Select(o => o.Origin).Distinct(StringComparer.Ordinal).ToArray();
                var notes = originals.Select(o => o.Note).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
                var doc = SourcePager.CreateDocument("source.member", new
                {
                    typeName = type.FullName ?? type.Name,
                    memberName = members[0].Name,
                    origin = origins.Length == 1 ? origins[0] : MixedOrigin,
                    overloads = members.Zip(originals, (m, o) => new
                    {
                        signature = DecompilationTargets.FormatSignature(m),
                        origin = o.Origin,
                        document = o.Document,
                        url = o.Url,
                        lines = o.StartLine is { } start && o.EndLine is { } end ? new { start, end } : null
                    }).ToArray(),
                    note = notes.Length == 0 ? null : string.Join(" ", notes)
                }, DecompilationTools.CombineOverloads(members, texts));
                return (doc, doc.EstimatedBytes, !originals.Any(o => o.Transient));
            }, noCache);

            return ToolResponse.Result(SourcePager.Page(document, offset, maxLines, salt, "get_member_source"));
        }
        catch (AmbiguousTypeNameException ex)
        {
            return ToolResponse.Result(Elicitation.AmbiguousType(elicitation, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "get member source"));
        }
    }

    private static string[] FillWithDecompiled(
        IReadOnlyList<OriginalSource> originals, IReadOnlyList<MemberInfo> members, string assemblyPath,
        string[]? searchDirectories, IDecompilerService decompiler, CancellationToken cancellationToken)
    {
        var missing = Enumerable.Range(0, originals.Count).Where(i => originals[i].Text == null).ToArray();
        var decompiled = missing.Length == 0
            ? []
            : decompiler.DecompileMembers(assemblyPath, missing.Select(i => members[i].MetadataToken).ToArray(), searchDirectories, cancellationToken);

        var texts = originals.Select(o => o.Text ?? "").ToArray();
        for (var i = 0; i < missing.Length; i++)
            texts[missing[i]] = decompiled[i];
        return texts;
    }
}
