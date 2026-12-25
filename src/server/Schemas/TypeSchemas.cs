using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Schemas;

public sealed record TypeListData
{
    [JsonPropertyName("assemblyPath")] public required string AssemblyPath { get; init; }
    [JsonPropertyName("projection")] public required string Projection { get; init; }
    [JsonPropertyName("totalTypeCount")] public required int TotalTypeCount { get; init; }
    [JsonPropertyName("returnedTypeCount")] public required int ReturnedTypeCount { get; init; }
    [JsonPropertyName("nextToken")] public required string? NextToken { get; init; }
    [JsonPropertyName("types")] public required IReadOnlyList<TypeSummaryItem> Types { get; init; }
}

public sealed record TypeSummaryItem
{
    [JsonPropertyName("fullName")] public required string FullName { get; init; }
    [JsonPropertyName("namespace")] public required string? Namespace { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("isUnion")] public bool IsUnion { get; init; }
    [JsonPropertyName("isClosed")] public bool IsClosed { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("accessibility")] public string Accessibility { get; init; } = "";
    [JsonPropertyName("isAbstract")] public bool IsAbstract { get; init; }
    [JsonPropertyName("isSealed")] public bool IsSealed { get; init; }
    [JsonPropertyName("isStatic")] public bool IsStatic { get; init; }
    [JsonPropertyName("isGeneric")] public bool IsGeneric { get; init; }
    [JsonPropertyName("isNested")] public bool IsNested { get; init; }
    [JsonPropertyName("assemblyName")] public string? AssemblyName { get; init; }
    [JsonPropertyName("baseType")] public string? BaseType { get; init; }
    [JsonPropertyName("interfaces")] public IReadOnlyList<string> Interfaces { get; init; } = [];
    [JsonPropertyName("attributes")] public IReadOnlyList<AttributeInfoData> Attributes { get; init; } = [];
    [JsonPropertyName("genericParameters")] public IReadOnlyList<GenericParameterInfoData> GenericParameters { get; init; } = [];
    [JsonPropertyName("nestedTypes")] public IReadOnlyList<JsonElement> NestedTypes { get; init; } = [];
    [JsonPropertyName("unionCases")] public IReadOnlyList<string> UnionCases { get; init; } = [];
    [JsonPropertyName("closedDerivedTypes")] public IReadOnlyList<string> ClosedDerivedTypes { get; init; } = [];
}

public sealed record TypeInfoData
{
    [JsonPropertyName("fullName")] public required string FullName { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("namespace")] public required string? Namespace { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("accessibility")] public required string Accessibility { get; init; }
    [JsonPropertyName("isAbstract")] public required bool IsAbstract { get; init; }
    [JsonPropertyName("isSealed")] public required bool IsSealed { get; init; }
    [JsonPropertyName("isStatic")] public required bool IsStatic { get; init; }
    [JsonPropertyName("isGeneric")] public required bool IsGeneric { get; init; }
    [JsonPropertyName("isNested")] public required bool IsNested { get; init; }
    [JsonPropertyName("assemblyName")] public required string? AssemblyName { get; init; }
    [JsonPropertyName("baseType")] public required string? BaseType { get; init; }
    [JsonPropertyName("interfaces")] public required IReadOnlyList<string> Interfaces { get; init; }
    [JsonPropertyName("attributes")] public required IReadOnlyList<AttributeInfoData> Attributes { get; init; }
    [JsonPropertyName("genericParameters")] public required IReadOnlyList<GenericParameterInfoData> GenericParameters { get; init; }
    [JsonPropertyName("nestedTypes")] public required IReadOnlyList<JsonElement> NestedTypes { get; init; }
    [JsonPropertyName("unionCases")] public IReadOnlyList<string> UnionCases { get; init; } = [];
    [JsonPropertyName("closedDerivedTypes")] public IReadOnlyList<string> ClosedDerivedTypes { get; init; } = [];
}

public sealed record AttributeInfoData
{
    [JsonPropertyName("attributeType")] public required string AttributeType { get; init; }
    [JsonPropertyName("constructorArguments")] public required IReadOnlyList<JsonElement> ConstructorArguments { get; init; }
    [JsonPropertyName("namedArguments")] public required IReadOnlyDictionary<string, JsonElement> NamedArguments { get; init; }
    [JsonPropertyName("allowMultiple")] public required bool AllowMultiple { get; init; }
    [JsonPropertyName("validOn")] public required string ValidOn { get; init; }
}

public sealed record GenericParameterInfoData
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("position")] public required int Position { get; init; }
    [JsonPropertyName("constraints")] public required string Constraints { get; init; }
    [JsonPropertyName("typeConstraints")] public required IReadOnlyList<string> TypeConstraints { get; init; }
    [JsonPropertyName("hasReferenceTypeConstraint")] public required bool HasReferenceTypeConstraint { get; init; }
    [JsonPropertyName("hasValueTypeConstraint")] public required bool HasValueTypeConstraint { get; init; }
    [JsonPropertyName("hasDefaultConstructorConstraint")] public required bool HasDefaultConstructorConstraint { get; init; }
}

public sealed record TypeHierarchyData
{
    [JsonPropertyName("typeName")] public required string TypeName { get; init; }
    [JsonPropertyName("inheritanceChain")] public IReadOnlyList<string> InheritanceChain { get; init; } = [];
    [JsonPropertyName("allInterfaces")] public IReadOnlyList<string> AllInterfaces { get; init; } = [];
    [JsonPropertyName("baseTypes")] public IReadOnlyList<TypeInfoData> BaseTypes { get; init; } = [];
    [JsonPropertyName("derivedTypes")] public IReadOnlyList<DerivedTypeRefData>? DerivedTypes { get; init; }
    [JsonPropertyName("format")] public string Format { get; init; } = "";
    [JsonPropertyName("diagram")] public string Diagram { get; init; } = "";
    [JsonPropertyName("nodeCount")] public int NodeCount { get; init; }
    [JsonPropertyName("edgeCount")] public int EdgeCount { get; init; }
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
    [JsonPropertyName("note")] public string? Note { get; init; }
}

public sealed record DerivedTypeRefData
{
    [JsonPropertyName("typeFullName")] public required string TypeFullName { get; init; }
    [JsonPropertyName("assemblyPath")] public required string AssemblyPath { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
}
