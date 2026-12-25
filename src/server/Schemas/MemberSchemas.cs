using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Schemas;

public sealed record TypeMembersData
{
    [JsonPropertyName("typeName")] public required string TypeName { get; init; }
    [JsonPropertyName("assemblyPath")] public required string AssemblyPath { get; init; }
    [JsonPropertyName("projection")] public required string Projection { get; init; }
    [JsonPropertyName("kinds")] public required IReadOnlyList<string> Kinds { get; init; }
    [JsonPropertyName("total")] public required int Total { get; init; }
    [JsonPropertyName("count")] public required int Count { get; init; }
    [JsonPropertyName("countsByKind")] public required IReadOnlyDictionary<string, int> CountsByKind { get; init; }
    [JsonPropertyName("nextToken")] public required string? NextToken { get; init; }
    [JsonPropertyName("pagination")] public required PaginationInfo Pagination { get; init; }
    [JsonPropertyName("members")] public required IReadOnlyList<MemberSummaryItem> Members { get; init; }
}

public sealed record MemberSummaryItem
{
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("signature")] public required string Signature { get; init; }
    [JsonPropertyName("receiver")] public string Receiver { get; init; } = "";
    [JsonPropertyName("returnType")] public string ReturnType { get; init; } = "";
    [JsonPropertyName("typeName")] public string TypeName { get; init; } = "";
    [JsonPropertyName("eventHandlerTypeName")] public string EventHandlerTypeName { get; init; } = "";
    [JsonPropertyName("accessModifier")] public string AccessModifier { get; init; } = "";
    [JsonPropertyName("isStatic")] public bool IsStatic { get; init; }
    [JsonPropertyName("isVirtual")] public bool IsVirtual { get; init; }
    [JsonPropertyName("isAbstract")] public bool IsAbstract { get; init; }
    [JsonPropertyName("isSealed")] public bool IsSealed { get; init; }
    [JsonPropertyName("isOverride")] public bool IsOverride { get; init; }
    [JsonPropertyName("isOperator")] public bool IsOperator { get; init; }
    [JsonPropertyName("isExtensionMethod")] public bool IsExtensionMethod { get; init; }
    [JsonPropertyName("bodyKind")] public string? BodyKind { get; init; }
    [JsonPropertyName("genericTypeParameters")] public IReadOnlyList<string> GenericTypeParameters { get; init; } = [];
    [JsonPropertyName("canRead")] public bool CanRead { get; init; }
    [JsonPropertyName("canWrite")] public bool CanWrite { get; init; }
    [JsonPropertyName("isIndexer")] public bool IsIndexer { get; init; }
    [JsonPropertyName("getterAccessModifier")] public string? GetterAccessModifier { get; init; }
    [JsonPropertyName("setterAccessModifier")] public string? SetterAccessModifier { get; init; }
    [JsonPropertyName("isReadOnly")] public bool IsReadOnly { get; init; }
    [JsonPropertyName("isConst")] public bool IsConst { get; init; }
    [JsonPropertyName("isVolatile")] public bool IsVolatile { get; init; }
    [JsonPropertyName("isInitOnly")] public bool IsInitOnly { get; init; }
    [JsonPropertyName("constantValue")] public JsonElement? ConstantValue { get; init; }
    [JsonPropertyName("addMethodAccessModifier")] public string? AddMethodAccessModifier { get; init; }
    [JsonPropertyName("removeMethodAccessModifier")] public string? RemoveMethodAccessModifier { get; init; }
    [JsonPropertyName("attributes")] public IReadOnlyList<AttributeInfoData> Attributes { get; init; } = [];
    [JsonPropertyName("parameters")] public IReadOnlyList<MemberParameterItem> Parameters { get; init; } = [];
    [JsonPropertyName("indexerParameters")] public IReadOnlyList<MemberParameterItem> IndexerParameters { get; init; } = [];
}

public sealed record MemberParameterItem
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("typeName")] public required string TypeName { get; init; }
    [JsonPropertyName("defaultValue")] public required string? DefaultValue { get; init; }
    [JsonPropertyName("isOptional")] public required bool IsOptional { get; init; }
    [JsonPropertyName("isOut")] public required bool IsOut { get; init; }
    [JsonPropertyName("isRef")] public required bool IsRef { get; init; }
    [JsonPropertyName("isIn")] public required bool IsIn { get; init; }
    [JsonPropertyName("isParams")] public required bool IsParams { get; init; }
    [JsonPropertyName("attributes")] public required IReadOnlyList<AttributeInfoData> Attributes { get; init; }
}
