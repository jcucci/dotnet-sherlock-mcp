using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Schemas;

public sealed record LoadToolsData
{
    [JsonPropertyName("profile")] public string? Profile { get; init; }
    [JsonPropertyName("groups")] public IReadOnlyList<ToolGroupSummaryItem>? Groups { get; init; }
    [JsonPropertyName("loaded")] public IReadOnlyList<LoadedToolItem>? Loaded { get; init; }
    [JsonPropertyName("alreadyLoaded")] public IReadOnlyList<string>? AlreadyLoaded { get; init; }
    [JsonPropertyName("note")] public string? Note { get; init; }
}

public sealed record ToolGroupSummaryItem
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("summary")] public required string Summary { get; init; }
    [JsonPropertyName("tools")] public required IReadOnlyList<string> Tools { get; init; }
    [JsonPropertyName("loaded")] public required bool Loaded { get; init; }
}

public sealed record LoadedToolItem
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("description")] public required string? Description { get; init; }
    [JsonPropertyName("inputSchema")] public required JsonElement InputSchema { get; init; }
}
