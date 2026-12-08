using System.Text.Json.Serialization;

namespace Sherlock.MCP.Runtime.Contracts.XmlDocs;

public record XmlDocInfo(
    string? Summary,
    string? Remarks,
    string? Returns,
    XmlParamInfo[] Params,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] XmlParamInfo[]? TypeParams = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] XmlExceptionInfo[]? Exceptions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Examples = null
);
