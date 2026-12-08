using ModelContextProtocol.Protocol;

namespace Sherlock.MCP.Server.Shared;

public static class ResponseSizeHelper
{
    /// <summary>
    /// Maximum response size in characters before we consider it too large for MCP.
    /// This is conservative to avoid hitting context limits.
    /// </summary>
    public const int MaxResponseSize = 100_000;

    /// <summary>
    /// Warning threshold where we should start considering pagination.
    /// </summary>
    public const int WarningThreshold = 50_000;

    /// <summary>
    /// Validates an already-serialized JSON response length and returns an error envelope if too large.
    /// </summary>
    public static string? ValidateSerializedSize(string json, string toolName, int extraChars = 0) =>
        ValidateSize((long)json.Length + Math.Max(0, extraChars), toolName);

    public static string? ValidateEnvelopeSize(string envelope, string toolName, int extraChars = 0) =>
        ValidateSerializedSize(envelope, toolName, extraChars);

    public static string? ValidateEnvelopeSize(string envelope, IReadOnlyList<ResourceLinkBlock> links, string toolName) =>
        ValidateSerializedSize(envelope, toolName, EstimateLinksSize(links));

    internal static int EstimateJsonStringLength(ReadOnlySpan<char> value) =>
        2 + EstimateJsonStringContentLength(value);

    internal static int EstimateJsonStringContentLength(ReadOnlySpan<char> value)
    {
        var length = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c >= 0x20 && c <= 0x7E)
            {
                length += c switch
                {
                    '\\' => 2,
                    '"' or '<' or '>' or '&' or '\'' or '+' or '`' => 6,
                    _ => 1
                };
            }
            else if (c is '\b' or '\f' or '\n' or '\r' or '\t')
            {
                length += 2;
            }
            else
            {
                length += 6;
            }
        }

        return length;
    }

    internal static int EstimateLinksSize(IReadOnlyList<ResourceLinkBlock> links)
    {
        if (links.Count == 0)
            return 0;

        var total = 2 + (links.Count - 1);
        for (var i = 0; i < links.Count; i++)
        {
            var link = links[i];
            // {"type":"resource_link","uri":"...","name":"..."}
            total += 43
                + EstimateJsonStringContentLength(link.Uri)
                + EstimateJsonStringContentLength(link.Name);

            if (link.MimeType is { } mimeType)
                total += 14 + EstimateJsonStringContentLength(mimeType);
            if (link.Description is { } description)
                total += 17 + EstimateJsonStringContentLength(description);
            if (link.Title is { } title)
                total += 11 + EstimateJsonStringContentLength(title);
            if (link.Size is { } size)
                total += 8 + CountDigits(size);
        }

        return total;
    }

    private static int CountDigits(long value)
    {
        var digits = value < 0 ? 2 : 1;
        var remaining = value < 0 ? -(value / 10) : value / 10;
        while (remaining > 0)
        {
            digits++;
            remaining /= 10;
        }

        return digits;
    }

    private static string? ValidateSize(long size, string toolName)
    {
        if (size > MaxResponseSize)
        {
            var (suggestion, alternatives, recommended) = GetGuidanceForTool(toolName);

            return JsonHelpers.ErrorWithGuidance(
                "ResponseTooLarge",
                $"Response from {toolName} is too large ({size:N0} characters, max: {MaxResponseSize:N0}).",
                suggestion,
                alternatives,
                recommended
            );
        }

        return null;
    }

    private static (string suggestion, string[] alternatives, object recommended) GetGuidanceForTool(string toolName) =>
        toolName switch
        {
            "get_all_type_members" => (
                "Use get_type_members with kinds and nameContains filters instead of retrieving all members at once.",
                new[] { "get_type_members" },
                new { maxItems = 20, kinds = "method", nameContains = "<filter_pattern>" }
            ),
            "get_type_members" => (
                "Narrow with kinds or nameContains, keep projection='summary', or reduce page size.",
                Array.Empty<string>(),
                new { maxItems = 25, kinds = "method", nameContains = "<member_name_pattern>", projection = "summary" }
            ),
            "get_type_methods" => (
                "Filter by method name or reduce page size for types with many methods.",
                Array.Empty<string>(),
                new { maxItems = 15, nameContains = "<method_name_pattern>" }
            ),
            "get_type_properties" => (
                "Filter by property name or reduce page size.",
                Array.Empty<string>(),
                new { maxItems = 25, nameContains = "<property_name_pattern>" }
            ),
            "analyze_assembly" => (
                "Use smaller page size for assemblies with many types.",
                new[] { "get_types_from_assembly" },
                new { maxItems = 25 }
            ),
            "analyze_type" => (
                "Use get_type_info for type metadata and get_type_members for targeted member queries.",
                new[] { "get_type_info", "get_type_members" },
                new { maxItems = 15 }
            ),
            "decompile_member" or "decompile_type" or "get_member_source" => (
                "Lower maxLines and follow continuationToken, or decompile a single member instead of a whole type.",
                new[] { "decompile_member" },
                new { maxLines = 200 }
            ),
            "get_assembly_info" => (
                "Use the lean projection to avoid returning every assembly attribute.",
                Array.Empty<string>(),
                new { projection = "summary" }
            ),
            _ => (
                "Use pagination parameters to retrieve data in smaller chunks.",
                Array.Empty<string>(),
                new { maxItems = 25 }
            )
        };
}
