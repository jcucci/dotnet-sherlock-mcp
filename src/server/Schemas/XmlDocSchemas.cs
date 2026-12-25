using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Schemas;

public sealed record XmlTypeDocsData
{
    [JsonPropertyName("type")] public required string? Type { get; init; }
    [JsonPropertyName("docs")] public required XmlDocInfoData Docs { get; init; }
}

public sealed record XmlMemberDocsData
{
    [JsonPropertyName("type")] public required string? Type { get; init; }
    [JsonPropertyName("member")] public required string Member { get; init; }
    [JsonPropertyName("docs")] public required XmlDocInfoData Docs { get; init; }
}

public sealed record XmlDocInfoData
{
    [JsonPropertyName("summary")] public required string? Summary { get; init; }
    [JsonPropertyName("remarks")] public required string? Remarks { get; init; }
    [JsonPropertyName("returns")] public required string? Returns { get; init; }
    [JsonPropertyName("params")] public required IReadOnlyList<XmlParamInfoData> Params { get; init; }
    [JsonPropertyName("typeParams")] public IReadOnlyList<XmlParamInfoData> TypeParams { get; init; } = [];
    [JsonPropertyName("exceptions")] public IReadOnlyList<XmlExceptionInfoData> Exceptions { get; init; } = [];
    [JsonPropertyName("examples")] public IReadOnlyList<string> Examples { get; init; } = [];
}

public sealed record XmlParamInfoData
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("text")] public required string Text { get; init; }
}

public sealed record XmlExceptionInfoData
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("text")] public required string Text { get; init; }
}
