using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Decompilation;
using Sherlock.MCP.Runtime.ExtensionMembers;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class XmlDocTools
{
    private static readonly string[] OverloadDiscoveryTools = ["analyze_method", "get_type_members"];

    [McpServerTool(Title = "Get XML Docs for Type", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<XmlTypeDocsData>))]
    [Description("Gets XML documentation (summary, remarks, typeparams, examples) for a type from adjacent .xml file. Requires XML docs to be generated during build. Lightweight response.")]
    public static CallToolResult GetXmlDocsForType(
        IXmlDocService xmlDocs,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description("Type name. Prefer full name")] string typeName,
        [Description("Path to the .NET assembly file (.dll or .exe). Omit when passing assemblyHandle.")] string? assemblyPath = null,
        [Description("Handle returned by open_assembly; pass instead of assemblyPath")] string? assemblyHandle = null,
        [Description("Case sensitive matching (default: false)")] bool caseSensitive = false,
        [Description("Bypass cache for this request")] bool noCache = false,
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

            var cacheKey = CacheKeyHelper.Build("xml.type", CacheKeyHelper.XmlDocStamp(scope.Stamp, assemblyPath), typeName, caseSensitive);
            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath, scope.SearchDirectories);
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var type = TypeNameResolver.Resolve(lease.Assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
                if (type == null) return (ToolResponse)ToolErrors.TypeNotFound(lease.Context, typeName);
                var info = xmlDocs.GetXmlDocsForType(type);
                return (ToolResponse)(info == null
                    ? JsonHelpers.Error("XmlNotFound", "No XML docs found for type")
                    : JsonHelpers.Envelope("xml.type", new { type = type.FullName, docs = info }));
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return ToolResponse.Result(Elicitation.AmbiguousType(elicitation, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "get type XML docs"));
        }
    }

    [McpServerTool(Title = "Get XML Docs for Member", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<XmlMemberDocsData>))]
    [Description("Gets XML documentation (summary, remarks, typeparams, params, returns, exceptions, examples) for a member from adjacent .xml file. Requires XML docs to be generated during build. Lightweight response.")]
    public static CallToolResult GetXmlDocsForMember(
        IXmlDocService xmlDocs,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description("Type name. Prefer full name")] string typeName,
        [Description("Member name. Use '.ctor' for instance constructors, '.cctor' for the static constructor, or 'Item' for indexers.")] string memberName,
        [Description("Comma-separated parameter types selecting a specific overload (e.g. 'string,int' or 'System.String,System.Int32'). Empty string selects the parameterless overload. Omit to use the first match.")] string? parameterTypes = null,
        [Description("Path to the .NET assembly file (.dll or .exe). Omit when passing assemblyHandle.")] string? assemblyPath = null,
        [Description("Handle returned by open_assembly; pass instead of assemblyPath")] string? assemblyHandle = null,
        [Description("Case sensitive matching (default: false)")] bool caseSensitive = false,
        [Description("Bypass cache for this request")] bool noCache = false,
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

            var cacheKey = CacheKeyHelper.Build("xml.member", CacheKeyHelper.XmlDocStamp(scope.Stamp, assemblyPath), typeName, memberName, parameterTypes, caseSensitive);
            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath, scope.SearchDirectories);
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var type = TypeNameResolver.Resolve(lease.Assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
                if (type == null) return (ToolResponse)ToolErrors.TypeNotFound(lease.Context, typeName);

                var (documented, reportedName, error) = ResolveMember(type, memberName, parameterTypes, comparison);
                if (error != null) return (ToolResponse)error;

                var info = xmlDocs.GetXmlDocsForMember(documented!, exactOnly: parameterTypes != null);
                return (ToolResponse)(info == null
                    ? JsonHelpers.Error("XmlNotFound", "No XML docs found for member")
                    : JsonHelpers.Envelope("xml.member", new { type = type.FullName, member = reportedName, docs = info }));
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return ToolResponse.Result(Elicitation.AmbiguousType(elicitation, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "get member XML docs"));
        }
    }

    private static (MemberInfo? Member, string? ReportedName, string? Error) ResolveMember(
        Type type, string memberName, string? parameterTypes, StringComparison comparison)
    {
        var extensionSet = ExtensionMemberReader.CouldHaveExtensions(type)
            ? ExtensionMemberReader.Read(type)
            : ExtensionMemberSet.Empty;

        var declared = DecompilationTargets.SelectMembers(
            type, memberName, parameterTypes: null, comparison, includeNonPublic: true, extensionSet);

        var inherited = IsConstructorAlias(memberName)
            ? []
            : type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => m is MethodInfo or PropertyInfo or FieldInfo or EventInfo)
                .Where(m => m.DeclaringType != type && string.Equals(m.Name, memberName, comparison))
                .ToArray();

        var extensions = extensionSet
            .Named(memberName, comparison)
            .Where(e => e.Implementations.Count > 0)
            .ToArray();

        if (declared.Count == 0 && inherited.Length == 0 && extensions.Length == 0)
            return (null, null, ToolErrors.MemberNotFound(type, memberName, message: $"Member '{memberName}' not found"));

        if (parameterTypes == null)
        {
            if (declared.Count > 0) return (declared[0], ReportedNameFor(declared[0], extensions), null);
            if (inherited.Length > 0) return (inherited[0], inherited[0].Name, null);
            return (extensions[0].Implementations[0], extensions[0].Skeleton.Name, null);
        }

        var matchedDeclared = DecompilationTargets.FilterByParameterTypes(declared, parameterTypes, comparison, extensionSet);
        if (matchedDeclared.Count > 0)
            return (matchedDeclared[0], ReportedNameFor(matchedDeclared[0], extensions), null);

        var matchedInherited = DecompilationTargets.FilterByParameterTypes(inherited, parameterTypes, comparison);
        if (matchedInherited.Count > 0)
            return (matchedInherited[0], matchedInherited[0].Name, null);

        var signatures = FormatCandidateSignatures(declared, inherited, extensions);
        return (null, null, OverloadNotFound(type, memberName, parameterTypes, signatures));
    }

    private static string ReportedNameFor(MemberInfo member, IReadOnlyList<ExtensionMember> extensions)
    {
        if (member is MethodInfo method)
        {
            foreach (var ext in extensions)
            {
                if (ext.Implementations.Any(impl => impl.MetadataToken == method.MetadataToken))
                    return ext.Skeleton.Name;
            }
        }
        return member.Name;
    }

    private static string[] FormatCandidateSignatures(
        IReadOnlyList<MemberInfo> declared,
        IReadOnlyList<MemberInfo> inherited,
        IReadOnlyList<ExtensionMember> extensions)
    {
        var extImplTokens = extensions
            .SelectMany(e => e.Implementations)
            .Select(m => m.MetadataToken)
            .ToHashSet();

        return declared
            .Where(m => m is not MethodInfo mi || !extImplTokens.Contains(mi.MetadataToken))
            .Concat(inherited)
            .Select(DecompilationTargets.FormatSignature)
            .Concat(extensions.Select(e => e.Qualify(DecompilationTargets.FormatSignature(e.Skeleton))))
            .ToArray();
    }

    private static bool IsConstructorAlias(string memberName) =>
        memberName is ".ctor" or "ctor" or ".cctor" or "cctor";

    private static string OverloadNotFound(Type type, string memberName, string parameterTypes, string[] signatures) =>
        JsonHelpers.ErrorWithGuidance(
            "OverloadNotFound",
            $"No overload of '{memberName}' on '{type.FullName ?? type.Name}' takes ({parameterTypes}).",
            suggestion: "Pick parameterTypes from one of the listed overloads, or omit parameterTypes to use the first match.",
            alternativeTools: OverloadDiscoveryTools,
            recommendedParams: new { overloads = signatures });
}
