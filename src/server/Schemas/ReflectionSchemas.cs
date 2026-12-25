using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Schemas;

public sealed record AssemblyInfoData
{
    [JsonPropertyName("projection")] public required string Projection { get; init; }
    [JsonPropertyName("name")] public required string? Name { get; init; }
    [JsonPropertyName("version")] public required string? Version { get; init; }
    [JsonPropertyName("fullName")] public required string? FullName { get; init; }
    [JsonPropertyName("location")] public required string? Location { get; init; }
    [JsonPropertyName("targetFramework")] public required string? TargetFramework { get; init; }
    [JsonPropertyName("frameworkResolution")] public required FrameworkResolutionData FrameworkResolution { get; init; }
    [JsonPropertyName("referencedAssemblies")] public required IReadOnlyList<string> ReferencedAssemblies { get; init; }
    [JsonPropertyName("attributes")] public IReadOnlyList<AttributeInfoData> Attributes { get; init; } = [];
}

public sealed record FrameworkResolutionData
{
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("targetFramework")] public required string? TargetFramework { get; init; }
    [JsonPropertyName("coreAssembly")] public required string CoreAssembly { get; init; }
    [JsonPropertyName("packs")] public required IReadOnlyList<FrameworkPackData> Packs { get; init; }
    [JsonPropertyName("missingFrameworks")] public required IReadOnlyList<string> MissingFrameworks { get; init; }
}

public sealed record FrameworkPackData
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("path")] public required string Path { get; init; }
}

public sealed record AssemblyHandleData
{
    [JsonPropertyName("handle")] public required string Handle { get; init; }
    [JsonPropertyName("name")] public required string? Name { get; init; }
    [JsonPropertyName("version")] public required string? Version { get; init; }
    [JsonPropertyName("targetFramework")] public required string? TargetFramework { get; init; }
    [JsonPropertyName("assemblyPath")] public required string AssemblyPath { get; init; }
    [JsonPropertyName("additionalAssemblies")] public required IReadOnlyList<string> AdditionalAssemblies { get; init; }
}

public sealed record FindAssemblyData
{
    [JsonPropertyName("searchTerm")] public required string SearchTerm { get; init; }
    [JsonPropertyName("workingDirectory")] public required string WorkingDirectory { get; init; }
    [JsonPropertyName("foundAssembly")] public required string FoundAssembly { get; init; }
    [JsonPropertyName("candidateCount")] public required int CandidateCount { get; init; }
    [JsonPropertyName("candidates")] public required IReadOnlyList<string>? Candidates { get; init; }
}

public sealed record FindAssemblyByNugetData
{
    [JsonPropertyName("packageId")] public required string PackageId { get; init; }
    [JsonPropertyName("requestedVersion")] public required string? RequestedVersion { get; init; }
    [JsonPropertyName("requestedTfm")] public required string? RequestedTfm { get; init; }
    [JsonPropertyName("resolvedVersion")] public required string? ResolvedVersion { get; init; }
    [JsonPropertyName("resolvedTfm")] public required string? ResolvedTfm { get; init; }
    [JsonPropertyName("cacheRoot")] public required string CacheRoot { get; init; }
    [JsonPropertyName("foundAssembly")] public required string? FoundAssembly { get; init; }
    [JsonPropertyName("availableVersions")] public required IReadOnlyList<string> AvailableVersions { get; init; }
    [JsonPropertyName("availableTfms")] public required IReadOnlyList<string> AvailableTfms { get; init; }
}

public sealed record AnalyzeMethodData
{
    [JsonPropertyName("typeName")] public required string TypeName { get; init; }
    [JsonPropertyName("methodName")] public required string MethodName { get; init; }
    [JsonPropertyName("overloads")] public required IReadOnlyList<AnalyzedMethodOverloadData> Overloads { get; init; }
}

public sealed record AnalyzedMethodOverloadData
{
    [JsonPropertyName("signature")] public required string Signature { get; init; }
    [JsonPropertyName("receiver")] public string Receiver { get; init; } = "";
    [JsonPropertyName("accessModifier")] public required string AccessModifier { get; init; }
    [JsonPropertyName("isStatic")] public required bool IsStatic { get; init; }
    [JsonPropertyName("isAbstract")] public required bool IsAbstract { get; init; }
    [JsonPropertyName("isVirtual")] public required bool IsVirtual { get; init; }
    [JsonPropertyName("isSealed")] public required bool IsSealed { get; init; }
    [JsonPropertyName("isOverride")] public required bool IsOverride { get; init; }
    [JsonPropertyName("isGeneric")] public required bool IsGeneric { get; init; }
    [JsonPropertyName("isExtensionMethod")] public required bool IsExtensionMethod { get; init; }
    [JsonPropertyName("genericTypeParameters")] public required IReadOnlyList<string> GenericTypeParameters { get; init; }
    [JsonPropertyName("bodyKind")] public required string? BodyKind { get; init; }
    [JsonPropertyName("returnType")] public required string ReturnType { get; init; }
    [JsonPropertyName("parameters")] public required IReadOnlyList<AnalyzedMethodParameterData> Parameters { get; init; }
    [JsonPropertyName("attributes")] public required IReadOnlyList<AttributeInfoData> Attributes { get; init; }
}

public sealed record AnalyzedMethodParameterData
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("position")] public required int Position { get; init; }
    [JsonPropertyName("hasDefaultValue")] public required bool HasDefaultValue { get; init; }
    [JsonPropertyName("defaultValue")] public required string? DefaultValue { get; init; }
    [JsonPropertyName("isOptional")] public required bool IsOptional { get; init; }
    [JsonPropertyName("isIn")] public required bool IsIn { get; init; }
    [JsonPropertyName("isOut")] public required bool IsOut { get; init; }
    [JsonPropertyName("isRef")] public required bool IsRef { get; init; }
    [JsonPropertyName("isParams")] public required bool IsParams { get; init; }
    [JsonPropertyName("attributes")] public required IReadOnlyList<AttributeInfoData> Attributes { get; init; }
}
