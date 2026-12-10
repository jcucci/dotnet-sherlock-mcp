using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;

namespace Sherlock.MCP.Server.Resources;

[McpServerResourceType]
public static class AssemblyResources
{
    [McpServerResource(UriTemplate = ResourceUris.TypeTemplate, Name = "type_info", Title = "Type Info", MimeType = ResourceUris.JsonMimeType)]
    [Description("Metadata for a single type (accessibility, inheritance, interfaces, member counts) - the same payload as get_type_info. path is the percent-encoded absolute assembly path; fullName is the percent-encoded type name.")]
    public static string ReadType(ITypeAnalysisService typeAnalysis, ToolMiddleware middleware, string path, string fullName)
    {
        EnsureAssemblyExists(path);
        var cacheKey = CacheKeyHelper.Build("type.info", CacheKeyHelper.AssemblyStamp(path), fullName);
        var result = middleware.Execute(cacheKey, () =>
        {
            var info = LoadTypeInfo(typeAnalysis, path, fullName)
                ?? throw new McpProtocolException($"Type '{fullName}' not found in assembly '{path}'", McpErrorCode.InvalidParams);
            var envelope = JsonHelpers.Envelope("type.info", info, ToolHints.ForType(info));
            if (ResponseSizeHelper.ValidateSerializedSize(envelope, "get_type_info") is not null)
                throw new McpProtocolException($"Type info for '{fullName}' in assembly '{path}' exceeds the maximum response size.", McpErrorCode.InternalError);
            return (ToolResponse)envelope;
        });
        return result.Content.OfType<TextContentBlock>().Single().Text;
    }

    [McpServerResource(UriTemplate = ResourceUris.DocsTemplate, Name = "xml_docs", Title = "XML Docs", MimeType = ResourceUris.JsonMimeType)]
    [Description("XML documentation for a documentation id (e.g. 'T:Ns.Type', 'M:Ns.Type.Method(System.String)') read from the .xml file next to the assembly. path is the percent-encoded absolute assembly path; memberId is the percent-encoded documentation id.")]
    public static string ReadDocs(IXmlDocService xmlDocs, ToolMiddleware middleware, string path, string memberId)
    {
        EnsureAssemblyExists(path);
        var cacheKey = CacheKeyHelper.Build("resource.xml.docs", CacheKeyHelper.XmlDocStamp(path), memberId);
        return middleware.Execute(cacheKey, () =>
        {
            var docs = xmlDocs.GetXmlDocsById(path, memberId)
                ?? throw new McpProtocolException($"No XML docs found for '{memberId}' in assembly '{path}'", McpErrorCode.InvalidParams);
            return JsonHelpers.Envelope("xml.member", new { id = memberId, docs });
        });
    }

    private static Runtime.Contracts.TypeAnalysis.TypeInfo? LoadTypeInfo(ITypeAnalysisService typeAnalysis, string path, string fullName)
    {
        try
        {
            return typeAnalysis.GetTypeInfo(path, fullName);
        }
        catch (AmbiguousTypeNameException ex)
        {
            throw new McpProtocolException($"{ex.Message} Use one of the candidate full names.", McpErrorCode.InvalidParams);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new McpProtocolException(
                $"Failed to load type '{fullName}' from '{path}': {ex.Message} If the assembly's dependencies are not next to it or in the NuGet cache, use get_type_info with an assembly path from a build-output folder.",
                McpErrorCode.InternalError);
        }
    }

    private static void EnsureAssemblyExists(string path)
    {
        if (!File.Exists(path))
            throw new McpProtocolException($"Assembly file not found: {path}", McpErrorCode.InvalidParams);
    }
}
