using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace Sherlock.MCP.Server.Shared;

public static class OutputSchemaCompactor
{
    // Minimum byte cost of a "$ref" node (`{"$ref":"#/$defs/a"}`) plus the "$defs" wrapper overhead.
    private const int RefNodeOverheadBytes = 20;
    private const int DefsEntryOverheadBytes = 14;

    private static readonly HashSet<string> SchemaMapKeywords = new(StringComparer.Ordinal)
    {
        "properties",
        "patternProperties",
        "$defs",
        "definitions",
        "dependentSchemas"
    };

    private static readonly HashSet<string> SingleSchemaKeywords = new(StringComparer.Ordinal)
    {
        "items",
        "additionalProperties",
        "additionalItems",
        "unevaluatedProperties",
        "unevaluatedItems",
        "contains",
        "propertyNames",
        "not",
        "if",
        "then",
        "else"
    };

    private static readonly HashSet<string> SchemaArrayKeywords = new(StringComparer.Ordinal)
    {
        "allOf",
        "anyOf",
        "oneOf",
        "prefixItems"
    };

    public static void CompactAll(IEnumerable<McpServerTool>? tools)
    {
        if (tools is null) return;

        foreach (var tool in tools)
            Compact(tool);
    }

    public static void Compact(McpServerTool tool)
    {
        if (tool.ProtocolTool.OutputSchema is { } schema)
            tool.ProtocolTool.OutputSchema = Compact(schema);
    }

    public static JsonElement Compact(JsonElement schema)
    {
        var parsed = JsonNode.Parse(schema.GetRawText());
        if (parsed is not JsonObject root)
            return schema;

        var hasUnresolvedInternalRef = false;
        var inlined = (JsonObject)InlineInternalRefs(root, root, [], ref hasUnresolvedInternalRef);

        if (!hasUnresolvedInternalRef)
            inlined.Remove("$defs");

        StripSchemaBoilerplate(inlined, isRoot: true, preserveContainerType: true);

        if (!hasUnresolvedInternalRef)
            HoistRepeatedObjectSchemas(inlined);

        using var document = JsonDocument.Parse(inlined.ToJsonString());
        return document.RootElement.Clone();
    }

    private static JsonNode InlineInternalRefs(
        JsonNode node,
        JsonObject root,
        HashSet<string> activeRefs,
        ref bool hasUnresolvedInternalRef)
    {
        if (node is JsonObject obj)
        {
            if (obj.Count == 1
                && obj.TryGetPropertyValue("$ref", out var refNode)
                && refNode is JsonValue refValue
                && refValue.TryGetValue<string>(out var pointer)
                && pointer.StartsWith("#/", StringComparison.Ordinal))
            {
                if (activeRefs.Add(pointer))
                {
                    try
                    {
                        if (ResolveJsonPointer(root, pointer) is { } target)
                            return InlineInternalRefs(target.DeepClone(), root, activeRefs, ref hasUnresolvedInternalRef);
                    }
                    finally
                    {
                        activeRefs.Remove(pointer);
                    }
                }

                hasUnresolvedInternalRef = true;
                return obj.DeepClone();
            }

            var clone = new JsonObject();
            foreach (var (key, value) in obj)
                clone[key] = value is null ? null : InlineInternalRefs(value, root, activeRefs, ref hasUnresolvedInternalRef);
            return clone;
        }

        if (node is JsonArray array)
        {
            var clone = new JsonArray();
            foreach (var item in array)
                clone.Add(item is null ? null : InlineInternalRefs(item, root, activeRefs, ref hasUnresolvedInternalRef));
            return clone;
        }

        return node.DeepClone();
    }

    private static JsonNode? ResolveJsonPointer(JsonObject root, string pointer)
    {
        JsonNode? current = root;
        foreach (var rawSegment in pointer[2..].Split('/'))
        {
            var segment = Uri.UnescapeDataString(rawSegment)
                .Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal);

            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out var next))
            {
                current = next;
            }
            else if (current is JsonArray arr
                && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < arr.Count)
            {
                current = arr[index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    // Strips nested "required" arrays and container "type" keywords implied by "properties"/
    // "additionalProperties"/"items" while keeping root envelope constraints and root.properties.data
    // as an explicit "type":"object". Boolean wildcard schemas (`true`) are normalized to `{}` only
    // in JSON Schema subschema positions so value keywords (default, const, enum, uniqueItems, etc.)
    // are never altered.
    private static void StripSchemaBoilerplate(JsonObject obj, bool isRoot, bool preserveContainerType)
    {
        if (!isRoot)
        {
            obj.Remove("required");

            if (!preserveContainerType
                && obj.TryGetPropertyValue("type", out var typeNode)
                && HasImpliedType(obj, typeNode))
            {
                obj.Remove("type");
            }
        }

        foreach (var key in obj.Select(kv => kv.Key).ToArray())
        {
            var child = obj[key];
            if (child is null)
                continue;

            if (SchemaMapKeywords.Contains(key) && child is JsonObject map)
            {
                foreach (var entryKey in map.Select(kv => kv.Key).ToArray())
                {
                    var entry = map[entryKey];
                    if (IsBooleanTrue(entry))
                    {
                        map[entryKey] = new JsonObject();
                    }
                    else if (entry is JsonObject entryObj)
                    {
                        var keepDataObjectType = isRoot && key == "properties" && entryKey == "data";
                        StripSchemaBoilerplate(entryObj, isRoot: false, preserveContainerType: keepDataObjectType);
                    }
                }
            }
            else if (SingleSchemaKeywords.Contains(key))
            {
                if (IsBooleanTrue(child))
                    obj[key] = new JsonObject();
                else if (child is JsonObject childObj)
                    StripSchemaBoilerplate(childObj, isRoot: false, preserveContainerType: false);
            }
            else if (SchemaArrayKeywords.Contains(key) && child is JsonArray schemaArray)
            {
                for (var i = 0; i < schemaArray.Count; i++)
                {
                    var item = schemaArray[i];
                    if (IsBooleanTrue(item))
                        schemaArray[i] = new JsonObject();
                    else if (item is JsonObject itemObj)
                        StripSchemaBoilerplate(itemObj, isRoot: false, preserveContainerType: false);
                }
            }
        }
    }

    private static bool IsBooleanTrue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static bool HasImpliedType(JsonObject obj, JsonNode? typeNode)
    {
        var hasObjectKeywords = obj.ContainsKey("properties") || obj.ContainsKey("additionalProperties");
        var hasArrayKeywords = obj.ContainsKey("items");

        if (typeNode is JsonValue scalar && scalar.TryGetValue<string>(out var typeName))
            return (typeName == "object" && hasObjectKeywords) || (typeName == "array" && hasArrayKeywords);

        if (typeNode is JsonArray union)
        {
            var names = union
                .OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var s) ? s : null)
                .Where(s => s is not null)
                .ToArray();

            if (names.Length != union.Count)
                return false;

            var nonNull = names.Where(n => n != "null").ToArray();
            return nonNull.Length == 1
                && ((nonNull[0] == "object" && hasObjectKeywords) || (nonNull[0] == "array" && hasArrayKeywords));
        }

        return false;
    }

    private static void HoistRepeatedObjectSchemas(JsonObject root)
    {
        var defs = new JsonObject();
        var nextIndex = 0;

        while (true)
        {
            var counts = new Dictionary<string, (int Count, JsonObject Sample)>(StringComparer.Ordinal);
            CountCandidateObjects(root, depth: 0, counts);

            // Pick the smallest (deepest/most-nested) profitable duplicate first so nested
            // shared records (e.g., AttributeInfoData inside MemberParameterItem) hoist cleanly
            // before their enclosing record is considered.
            var winner = counts
                .Where(pair => pair.Value.Count >= 2 && IsProfitableToHoist(pair.Key.Length, pair.Value.Count))
                .OrderBy(pair => pair.Key.Length)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .FirstOrDefault();

            if (winner.Key is null)
                break;

            var defName = DefName(nextIndex++);
            var refPointer = $"#/$defs/{defName}";
            defs[defName] = winner.Value.Sample.DeepClone();

            ReplaceMatchingObjects(root, depth: 0, winner.Key, refPointer);
        }

        if (defs.Count > 0)
            root["$defs"] = defs;
    }

    private static bool IsProfitableToHoist(int schemaLength, int count) =>
        (count - 1) * schemaLength > count * RefNodeOverheadBytes + DefsEntryOverheadBytes;

    private static string DefName(int index) =>
        index < 26 ? ((char)('a' + index)).ToString() : $"d{index - 26}";

    private static void CountCandidateObjects(
        JsonNode node,
        int depth,
        Dictionary<string, (int Count, JsonObject Sample)> counts)
    {
        if (node is JsonObject obj)
        {
            if (depth >= 3 && obj.ContainsKey("properties"))
            {
                var key = obj.ToJsonString();
                counts[key] = counts.TryGetValue(key, out var existing)
                    ? (existing.Count + 1, existing.Sample)
                    : (1, obj);
            }

            foreach (var (key, value) in obj)
            {
                if (depth == 0 && key == "$defs")
                    continue;
                if (value is not null)
                    CountCandidateObjects(value, depth + 1, counts);
            }

            return;
        }

        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not null)
                    CountCandidateObjects(item, depth + 1, counts);
            }
        }
    }

    private static void ReplaceMatchingObjects(JsonNode node, int depth, string targetJson, string refPointer)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(kv => kv.Key).ToArray())
            {
                if (depth == 0 && key == "$defs")
                    continue;

                var child = obj[key];
                if (child is JsonObject childObj && depth + 1 >= 3 && childObj.ContainsKey("properties") && childObj.ToJsonString() == targetJson)
                {
                    obj[key] = new JsonObject { ["$ref"] = refPointer };
                    continue;
                }

                if (child is not null)
                    ReplaceMatchingObjects(child, depth + 1, targetJson, refPointer);
            }

            return;
        }

        if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                var item = array[i];
                if (item is JsonObject itemObj && depth + 1 >= 3 && itemObj.ContainsKey("properties") && itemObj.ToJsonString() == targetJson)
                {
                    array[i] = new JsonObject { ["$ref"] = refPointer };
                    continue;
                }

                if (item is not null)
                    ReplaceMatchingObjects(item, depth + 1, targetJson, refPointer);
            }
        }
    }
}
