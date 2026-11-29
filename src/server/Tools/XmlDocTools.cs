using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;
using System.Reflection;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class XmlDocTools
{
    [McpServerTool(Title = "Get XML Docs for Type", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Gets XML documentation (summary, remarks, examples) for a type from adjacent .xml file. Requires XML docs to be generated during build. Lightweight response.")]
    public static string GetXmlDocsForType(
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
                return target.Error;
            assemblyPath = target.Path;

            var cacheKey = CacheKeyHelper.Build("xml.type", CacheKeyHelper.XmlDocStamp(assemblyPath), typeName, caseSensitive);
            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath);
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var type = TypeNameResolver.Resolve(lease.Assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
                if (type == null) return ToolErrors.TypeNotFound(lease.Context, typeName);
                var info = xmlDocs.GetXmlDocsForType(type);
                return info == null
                    ? JsonHelpers.Error("XmlNotFound", "No XML docs found for type")
                    : JsonHelpers.Envelope("xml.type", new { type = type.FullName, docs = info });
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return Elicitation.AmbiguousType(elicitation, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "get type XML docs");
        }
    }

    [McpServerTool(Title = "Get XML Docs for Member", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Gets XML documentation (summary, params, returns, exceptions) for a member from adjacent .xml file. Requires XML docs to be generated during build. Lightweight response.")]
    public static string GetXmlDocsForMember(
        IXmlDocService xmlDocs,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description("Type name. Prefer full name")] string typeName,
        [Description("Member name (simple; if overloaded, first match used)")] string memberName,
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
                return target.Error;
            assemblyPath = target.Path;

            var cacheKey = CacheKeyHelper.Build("xml.member", CacheKeyHelper.XmlDocStamp(assemblyPath), typeName, memberName, caseSensitive);
            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath);
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var type = TypeNameResolver.Resolve(lease.Assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
                if (type == null) return ToolErrors.TypeNotFound(lease.Context, typeName);
                var member = (MemberInfo?) type.GetMembers(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static)
                    .FirstOrDefault(m => string.Equals(m.Name, memberName, comparison));
                var documented = member
                    ?? ExtensionMemberReader.Read(type).Named(memberName, comparison).SelectMany(e => e.Implementations).FirstOrDefault();
                if (documented == null) return ToolErrors.MemberNotFound(type, memberName, message: $"Member '{memberName}' not found");
                var info = xmlDocs.GetXmlDocsForMember(documented);
                return info == null
                    ? JsonHelpers.Error("XmlNotFound", "No XML docs found for member")
                    : JsonHelpers.Envelope("xml.member", new { type = type.FullName, member = member?.Name ?? memberName, docs = info });
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return Elicitation.AmbiguousType(elicitation, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "get member XML docs");
        }
    }
}

