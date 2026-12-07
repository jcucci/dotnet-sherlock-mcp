using System.Text.Json.Serialization;

namespace Sherlock.MCP.Runtime.Contracts.TypeAnalysis;

public record TypeSummary(
    string FullName,
    string? Namespace,
    TypeKind Kind,
    [property: JsonIgnore] string? MetadataName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsUnion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsClosed = null
);
