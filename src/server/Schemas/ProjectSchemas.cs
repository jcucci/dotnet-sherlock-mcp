using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Schemas;

public sealed record ProjectOutputPathsData
{
    [JsonPropertyName("projectFilePath")] public required string ProjectFilePath { get; init; }
    [JsonPropertyName("configuration")] public required string? Configuration { get; init; }
    [JsonPropertyName("assemblyName")] public required string? AssemblyName { get; init; }
    [JsonPropertyName("outputPaths")] public required IReadOnlyList<string> OutputPaths { get; init; }
    [JsonPropertyName("evaluation")] public required ProjectEvaluationInfoData Evaluation { get; init; }
}

public sealed record ProjectEvaluationInfoData
{
    [JsonPropertyName("mode")] public required string Mode { get; init; }
    [JsonPropertyName("reason")] public required string? Reason { get; init; }
}
