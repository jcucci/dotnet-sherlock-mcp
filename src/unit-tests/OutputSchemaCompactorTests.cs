using System.Text.Json;
using Json.Schema;
using Sherlock.MCP.Server.Shared;

namespace Sherlock.MCP.Tests;

public class OutputSchemaCompactorTests
{
    [Fact]
    public void Compact_PreservesRootEnvelopeAndDataObjectTypeWhileStrippingNestedBoilerplate()
    {
        using var input = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string" },
                "version": { "type": "string" },
                "data": {
                  "type": "object",
                  "properties": {
                    "items": {
                      "type": "array",
                      "uniqueItems": true,
                      "items": {
                        "type": "object",
                        "properties": {
                          "name": { "type": "string" },
                          "enabled": { "type": "boolean", "default": true, "enum": [true, false] },
                          "tag": { "type": ["string", "null"] },
                          "raw": true,
                          "bag": { "type": "object" }
                        },
                        "required": ["name", "enabled", "tag", "raw", "bag"]
                      }
                    }
                  },
                  "required": ["items"]
                }
              },
              "required": ["kind", "version", "data"]
            }
            """);

        var compacted = OutputSchemaCompactor.Compact(input.RootElement);

        Assert.Equal("object", compacted.GetProperty("type").GetString());
        Assert.Equal(
            ["kind", "version", "data"],
            compacted.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToArray());

        var data = compacted.GetProperty("properties").GetProperty("data");
        Assert.Equal("object", data.GetProperty("type").GetString());
        Assert.False(data.TryGetProperty("required", out _));

        var itemsProp = data.GetProperty("properties").GetProperty("items");
        Assert.False(itemsProp.TryGetProperty("type", out _));
        Assert.True(itemsProp.GetProperty("uniqueItems").GetBoolean());

        var itemSchema = itemsProp.GetProperty("items");
        Assert.False(itemSchema.TryGetProperty("type", out _));
        Assert.False(itemSchema.TryGetProperty("required", out _));

        var itemProps = itemSchema.GetProperty("properties");
        var enabled = itemProps.GetProperty("enabled");
        Assert.True(enabled.GetProperty("default").GetBoolean());
        Assert.Equal([true, false], enabled.GetProperty("enum").EnumerateArray().Select(e => e.GetBoolean()).ToArray());
        Assert.Equal(["string", "null"], itemProps.GetProperty("tag").GetProperty("type").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(JsonValueKind.Object, itemProps.GetProperty("raw").ValueKind);
        Assert.Empty(itemProps.GetProperty("raw").EnumerateObject());
        Assert.Equal("object", itemProps.GetProperty("bag").GetProperty("type").GetString());

        var validator = JsonSchema.Build(compacted);
        using var validPayload = JsonDocument.Parse("""
            {
              "kind": "sample",
              "version": "2.0.0",
              "data": {
                "items": [{ "name": "a", "enabled": true, "tag": null, "raw": 42, "bag": { "x": 1 } }]
              }
            }
            """);
        Assert.True(validator.Evaluate(validPayload.RootElement).IsValid);

        using var nullDataPayload = JsonDocument.Parse("""{"kind":"sample","version":"2.0.0","data":null}""");
        Assert.False(validator.Evaluate(nullDataPayload.RootElement).IsValid);
    }

    [Fact]
    public void Compact_InlinesLongPointersAndHoistsNestedDuplicatesBottomUp()
    {
        using var input = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string" },
                "version": { "type": "string" },
                "data": {
                  "type": "object",
                  "properties": {
                    "attrs": {
                      "type": "array",
                      "items": {
                        "type": "object",
                        "properties": {
                          "attributeType": { "type": "string" },
                          "validOn": { "type": "string" },
                          "allowMultiple": { "type": "boolean" }
                        },
                        "required": ["attributeType", "validOn", "allowMultiple"]
                      }
                    },
                    "params": {
                      "type": "array",
                      "items": {
                        "type": "object",
                        "properties": {
                          "name": { "type": "string" },
                          "typeName": { "type": "string" },
                          "attrs": {
                            "type": "array",
                            "items": { "$ref": "#/properties/data/properties/attrs/items" }
                          }
                        },
                        "required": ["name", "typeName", "attrs"]
                      }
                    },
                    "indexerParams": {
                      "type": "array",
                      "items": { "$ref": "#/properties/data/properties/params/items" }
                    }
                  }
                }
              },
              "required": ["kind", "version", "data"]
            }
            """);

        var compacted = OutputSchemaCompactor.Compact(input.RootElement);
        var raw = compacted.GetRawText();

        Assert.DoesNotContain("#/properties/", raw, StringComparison.Ordinal);
        Assert.True(compacted.TryGetProperty("$defs", out var defs));
        Assert.Equal(2, defs.EnumerateObject().Count());
        Assert.True(raw.Length < input.RootElement.GetRawText().Length);

        var validator = JsonSchema.Build(compacted);
        using var payload = JsonDocument.Parse("""
            {
              "kind": "sample",
              "version": "2.0.0",
              "data": {
                "attrs": [{ "attributeType": "Obsolete", "validOn": "all", "allowMultiple": false }],
                "params": [{ "name": "x", "typeName": "int", "attrs": [{ "attributeType": "In", "validOn": "parameter", "allowMultiple": false }] }],
                "indexerParams": [{ "name": "i", "typeName": "int", "attrs": [] }]
              }
            }
            """);
        Assert.True(validator.Evaluate(payload.RootElement).IsValid);
    }

    [Fact]
    public void Compact_RemovesOrphanedDefsAfterInliningSingleUseRef()
    {
        using var input = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string" },
                "version": { "type": "string" },
                "data": {
                  "type": "object",
                  "properties": {
                    "only": { "$ref": "#/$defs/item" }
                  }
                }
              },
              "required": ["kind", "version", "data"],
              "$defs": {
                "item": {
                  "type": "object",
                  "properties": { "name": { "type": "string" } },
                  "required": ["name"]
                }
              }
            }
            """);

        var compacted = OutputSchemaCompactor.Compact(input.RootElement);

        Assert.False(compacted.TryGetProperty("$defs", out _));
        Assert.DoesNotContain("$ref", compacted.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_ResolvesArrayIndexedPointersAndHandlesCyclesSafely()
    {
        using var arrayPointerInput = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string" },
                "version": { "type": "string" },
                "data": {
                  "type": "object",
                  "properties": {
                    "first": { "anyOf": [{ "type": "object", "properties": { "a": { "type": "string" } } }, { "type": "null" }] },
                    "second": { "$ref": "#/properties/data/properties/first/anyOf/0" }
                  }
                }
              },
              "required": ["kind", "version", "data"]
            }
            """);

        var compactedPointer = OutputSchemaCompactor.Compact(arrayPointerInput.RootElement);
        Assert.DoesNotContain("#/properties/", compactedPointer.GetRawText(), StringComparison.Ordinal);
        Assert.True(JsonSchema.Build(compactedPointer)
            .Evaluate(JsonElement.Parse("""{"kind":"x","version":"2.0.0","data":{"first":{"a":"v"},"second":{"a":"w"}}}"""))
            .IsValid);

        using var cyclicInput = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string" },
                "version": { "type": "string" },
                "data": {
                  "type": "object",
                  "properties": {
                    "node": { "$ref": "#/$defs/tree" }
                  }
                }
              },
              "required": ["kind", "version", "data"],
              "$defs": {
                "tree": {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string" },
                    "child": { "$ref": "#/$defs/tree" }
                  }
                }
              }
            }
            """);

        var compactedCycle = OutputSchemaCompactor.Compact(cyclicInput.RootElement);
        Assert.True(compactedCycle.TryGetProperty("$defs", out _));
        Assert.True(JsonSchema.Build(compactedCycle)
            .Evaluate(JsonElement.Parse("""{"kind":"x","version":"2.0.0","data":{"node":{"name":"root","child":{"name":"leaf"}}}}"""))
            .IsValid);
    }

    [Fact]
    public void Compact_IsIdempotent()
    {
        var first = ToolCatalog.ByMethodName["GetTypeMembers"].ProtocolTool.OutputSchema!.Value;
        var second = OutputSchemaCompactor.Compact(first);

        Assert.Equal(first.GetRawText(), second.GetRawText());
    }
}
