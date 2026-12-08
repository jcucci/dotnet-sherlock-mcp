using System.Text.Json;
using ModelContextProtocol.Protocol;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Shared;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Tests;

public class ResponseCacheAndSerializationTests
{
    [Fact]
    public void InMemoryToolResponseCache_ByteBoundedLru_EvictsLeastRecentlyUsed()
    {
        var time = new ManualTimeProvider();
        var options = new RuntimeOptions { MaxCachedResponses = 100, MaxCachedBytes = 100 };
        var cache = new InMemoryToolResponseCache(options, time);

        // Each 20-char string is 40 bytes. Two fit (80 <= 100), three overflow (120 > 100).
        cache.Set("a", new string('a', 20), TimeSpan.FromMinutes(5));
        cache.Set("b", new string('b', 20), TimeSpan.FromMinutes(5));

        // Touch "a" so "b" becomes least recently used.
        Assert.True(cache.TryGet("a", out _));

        cache.Set("c", new string('c', 20), TimeSpan.FromMinutes(5));

        Assert.True(cache.EstimatedBytes <= options.MaxCachedBytes);
        Assert.Equal(2, cache.EntryCount);
        Assert.True(cache.TryGet("a", out _));
        Assert.True(cache.TryGet("c", out _));
        Assert.False(cache.TryGet("b", out _));
    }

    [Fact]
    public void InMemoryToolResponseCache_OversizedSingleEntry_IsNotCachedAndEvictsStaleSameKey()
    {
        var time = new ManualTimeProvider();
        var options = new RuntimeOptions { MaxCachedResponses = 10, MaxCachedBytes = 50 };
        var cache = new InMemoryToolResponseCache(options, time);

        cache.Set("small", new string('s', 10), TimeSpan.FromMinutes(5)); // 20 bytes
        cache.Set("other", new string('o', 10), TimeSpan.FromMinutes(5)); // 20 bytes
        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(40, cache.EstimatedBytes);

        // 30-char string = 60 bytes > MaxCachedBytes (50). Must not evict working set.
        cache.Set("huge", new string('h', 30), TimeSpan.FromMinutes(5));
        Assert.False(cache.TryGet("huge", out _));
        Assert.True(cache.TryGet("small", out _));
        Assert.True(cache.TryGet("other", out _));
        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(40, cache.EstimatedBytes);

        // Overwriting an existing key with an oversized payload removes the stale value.
        cache.Set("small", new string('x', 30), TimeSpan.FromMinutes(5));
        Assert.False(cache.TryGet("small", out _));
        Assert.True(cache.TryGet("other", out _));
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(20, cache.EstimatedBytes);
    }

    [Theory]
    [InlineData(10_000_000L)]     // 100ns ticks (Windows / TimeSpan frequency)
    [InlineData(1_000_000_000L)]  // 1ns ticks (Linux Stopwatch frequency)
    public void InMemoryToolResponseCache_UsesMonotonicTimeProviderForExpiration(long timestampFrequency)
    {
        var time = new ManualTimeProvider(timestampFrequency);
        var cache = new InMemoryToolResponseCache(new RuntimeOptions(), time);

        cache.Set("k", "payload", TimeSpan.FromSeconds(10));

        time.Advance(TimeSpan.FromSeconds(9.5));
        Assert.True(cache.TryGet("k", out var hit));
        Assert.Equal("payload", hit);

        time.Advance(TimeSpan.FromSeconds(0.5));
        Assert.False(cache.TryGet("k", out _));
        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, cache.EstimatedBytes);
    }

    [Fact]
    public void InMemoryToolResponseCache_OverwriteTracksByteCounterAccurately()
    {
        var cache = new InMemoryToolResponseCache(new RuntimeOptions(), new ManualTimeProvider());

        cache.Set("k", new string('a', 10), TimeSpan.FromMinutes(5));
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(20, cache.EstimatedBytes);

        cache.Set("k", new string('b', 30), TimeSpan.FromMinutes(5));
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(60, cache.EstimatedBytes);

        cache.Set("k", new string('c', 5), TimeSpan.FromMinutes(5));
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(10, cache.EstimatedBytes);
    }

    [Fact]
    public void InMemoryToolResponseCache_ConcurrentSetsAndExpirations_MaintainAccurateCounters()
    {
        var time = new ManualTimeProvider();
        var options = new RuntimeOptions { MaxCachedResponses = 32, MaxCachedBytes = 4096 };
        var cache = new InMemoryToolResponseCache(options, time);

        Parallel.For(0, 500, i =>
        {
            var key = $"k-{i % 40}";
            cache.Set(key, new string('v', 10 + (i % 20)), TimeSpan.FromSeconds(5));
            cache.TryGet(key, out _);
            if (i % 50 == 0)
                time.Advance(TimeSpan.FromSeconds(1));
        });

        Assert.InRange(cache.EntryCount, 0, options.MaxCachedResponses + 8);
        Assert.True(cache.EstimatedBytes >= 0);

        time.Advance(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 40; i++)
            Assert.False(cache.TryGet($"k-{i}", out _));

        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, cache.EstimatedBytes);
    }

    [Fact]
    public void InMemoryToolResponseCache_TypedValues_ReturnSameReferenceWithoutClobberingOtherTypes()
    {
        var cache = new InMemoryToolResponseCache(new RuntimeOptions(), new ManualTimeProvider());
        var boxed = new List<string> { "one", "two" };

        cache.Set("obj", boxed, estimatedBytes: 128, TimeSpan.FromMinutes(5));

        Assert.False(cache.TryGet("obj", out _));
        Assert.True(cache.TryGet<List<string>>("obj", out var retrieved));
        Assert.Same(boxed, retrieved);
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(128, cache.EstimatedBytes);
    }

    [Fact]
    public void ToolMiddleware_CachesStructuredToolResponseWithoutReparsingOrDeserializing()
    {
        var cache = new InMemoryToolResponseCache(new RuntimeOptions(), new ManualTimeProvider());
        var middleware = new ToolMiddleware(cache, new NoopTelemetry(), new RuntimeOptions());
        var tool = ToolCatalog.ByMethodName[nameof(SearchTools.SearchMembers)];
        var links = new[] { ResourceUris.TypeLink("/tmp/Sample.dll", "Sample.Widget") };
        var payload = JsonHelpers.Envelope("search.members", new { value = 42 });
        var calls = 0;

        var first = middleware.Execute("k", () =>
        {
            calls++;
            return new ToolResponse(payload, links);
        });
        first = StructuredOutput.Apply(first, tool);

        var second = middleware.Execute("k", () =>
        {
            calls++;
            return new ToolResponse(payload, links);
        });

        Assert.Equal(1, calls);
        Assert.NotNull(first.StructuredContent);
        Assert.NotNull(second.StructuredContent);
        Assert.Same(first.Content[0], second.Content[0]);
        Assert.Same(first.Content[1], second.Content[1]);
        Assert.True(JsonElement.DeepEquals(first.StructuredContent!.Value, second.StructuredContent!.Value));

        var afterApply = StructuredOutput.Apply(second, tool);
        Assert.Same(second, afterApply);
        Assert.True(JsonElement.DeepEquals(first.StructuredContent!.Value, afterApply.StructuredContent!.Value));
    }

    [Fact]
    public void ToolMiddleware_GetOrCreate_ExpiresWithMonotonicTimeProvider()
    {
        var time = new ManualTimeProvider();
        var options = new RuntimeOptions { CacheTtlSeconds = 5 };
        var middleware = new ToolMiddleware(new InMemoryToolResponseCache(options, time), new NoopTelemetry(), options, time);
        var calls = 0;

        var first = middleware.GetOrCreate("scan", () => new object[] { ++calls });
        var second = middleware.GetOrCreate("scan", () => new object[] { ++calls });
        Assert.Same(first, second);
        Assert.Equal(1, calls);

        time.Advance(TimeSpan.FromSeconds(5));
        var third = middleware.GetOrCreate("scan", () => new object[] { ++calls });
        Assert.NotSame(first, third);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ResponseSizeHelper_EstimateJsonStringLength_MatchesJsonSerializerExactly()
    {
        // Every single ASCII character (0..127)
        for (var code = 0; code < 128; code++)
        {
            var single = ((char)code).ToString();
            var expected = JsonSerializer.Serialize(single, JsonHelpers.DefaultOptions).Length;
            Assert.Equal(expected, ResponseSizeHelper.EstimateJsonStringLength(single));
        }

        string[] samples =
        [
            "",
            "public static List<Dictionary<string, int>> Parse(string input = \"a+b&c'd\") => null;",
            "line1\r\n\tline2\b\f\\path",
            "unicode: café 日本語 🚀🎉",
            new string('<', 500) + new string('x', 500)
        ];

        foreach (var sample in samples)
        {
            var expected = JsonSerializer.Serialize(sample, JsonHelpers.DefaultOptions).Length;
            Assert.Equal(expected, ResponseSizeHelper.EstimateJsonStringLength(sample));
        }
    }

    [Fact]
    public void ResponseSizeHelper_EstimateLinksSize_MatchesSerializedLinks()
    {
        Assert.Equal(0, ResponseSizeHelper.EstimateLinksSize([]));

        var links = new[]
        {
            ResourceUris.TypeLink("/tmp/Sample.dll", "Sample.Alpha"),
            new ResourceLinkBlock
            {
                Uri = "sherlock://assembly/test/type/Beta%3Cint%3E",
                Name = "Beta<int>",
                MimeType = ResourceUris.JsonMimeType,
                Description = "A <generic> & \"quoted\" type",
                Title = "Beta",
                Size = 123456
            }
        };

        var estimated = ResponseSizeHelper.EstimateLinksSize(links);
        var serialized = JsonSerializer.Serialize(links, ModelContextProtocol.McpJsonUtilities.DefaultOptions).Length;

        Assert.InRange(Math.Abs(estimated - serialized), 0, 16);
    }

    [Fact]
    public void SourcePager_HeavilyEscapedLines_StayWithinResponseBudget()
    {
        // Every '<' expands to 6 chars (\u003C) in JSON, so 1000 '<' chars = 6000 JSON chars per line.
        var lines = Enumerable.Range(0, 40).Select(i => $"{i:D2}:" + new string('<', 1000)).ToArray();
        var doc = SourcePager.CreateDocument("decompile.type", new { typeName = "T" }, string.Join('\n', lines));

        var reconstructed = new List<string>();
        var offset = 0;
        while (true)
        {
            var json = SourcePager.Page(doc, offset, maxLines: SourcePager.MaxLinesLimit, salt: "s", toolName: "decompile_type");
            Assert.True(json.Length <= ResponseSizeHelper.MaxResponseSize, $"page of {json.Length} chars");

            using var parsed = JsonDocument.Parse(json);
            var data = parsed.RootElement.GetProperty("data");
            reconstructed.Add(data.GetProperty("source").GetString()!);
            if (!data.GetProperty("truncated").GetBoolean())
                break;

            offset += data.GetProperty("lineCount").GetInt32();
        }

        Assert.True(reconstructed.Count > 1);
        Assert.Equal(string.Join('\n', lines), string.Join('\n', reconstructed));
    }

    [Fact]
    public void SourcePager_PagedSourceDocument_MatchesStringEnvelopeParity()
    {
        var source = string.Join('\n', Enumerable.Range(1, 12).Select(i => $"var line{i} = \"<value & {i}>\";"));
        var metadata = new { typeName = "Sample.Foo", memberName = "Bar" };
        var hints = ToolHints.ForDecompiledMember();

        var doc = SourcePager.CreateDocument("decompile.member", metadata, source, hints);
        var envelope = JsonHelpers.Envelope("decompile.member", new { typeName = "Sample.Foo", memberName = "Bar", source }, hints);

        var fromDocPage1 = SourcePager.Page(doc, offset: 0, maxLines: 5, salt: "salt", toolName: "decompile_member");
        var fromStrPage1 = SourcePager.Page(envelope, offset: 0, maxLines: 5, salt: "salt", toolName: "decompile_member");
        Assert.Equal(fromStrPage1, fromDocPage1);

        var fromDocPage3 = SourcePager.Page(doc, offset: 10, maxLines: 5, salt: "salt", toolName: "decompile_member");
        var fromStrPage3 = SourcePager.Page(envelope, offset: 10, maxLines: 5, salt: "salt", toolName: "decompile_member");
        Assert.Equal(fromStrPage3, fromDocPage3);
    }

    [Fact]
    public void RawJson_EmbedsVerbatimAndReportsExactCharCount()
    {
        var items = new[]
        {
            new { name = "Alpha<T>", value = "café & \"quotes\"" },
            new { name = "Beta", value = "plain" }
        };

        var directEnvelope = JsonHelpers.Envelope("test.raw", new { count = items.Length, items });
        var rawItems = RawJson.Serialize(items);
        var rawEnvelope = JsonHelpers.Envelope("test.raw", new { count = items.Length, items = rawItems });

        Assert.Equal(directEnvelope, rawEnvelope);
        Assert.Equal(JsonHelpers.Serialize(items).Length, rawItems.CharCount);
    }

    [Fact]
    public void RawJson_DefaultValue_SerializesAsNull()
    {
        var json = JsonHelpers.Serialize(new { value = default(RawJson) });
        Assert.Equal("{\"value\":null}", json);
    }

    [Fact]
    public void InMemoryToolResponseCache_NegativeStartTimestamp_DoesNotOverflow()
    {
        var time = new ManualTimeProvider(timestampFrequency: 1_000_000_000L, initialTimestamp: -5_000_000_000L);
        var cache = new InMemoryToolResponseCache(new RuntimeOptions(), time);

        cache.Set("k", "payload", TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.True(cache.TryGet("k", out var hit));
        Assert.Equal("payload", hit);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(cache.TryGet("k", out _));
    }

    [Fact]
    public void ConfigTools_UpdateRuntimeOptions_UpdatesMaxCachedBytes()
    {
        var options = new RuntimeOptions();
        var json = ConfigTools.UpdateRuntimeOptions(options, maxCachedBytes: 4 * 1024 * 1024);

        var data = JsonElement.Parse(json).GetProperty("data");
        Assert.Equal(4L * 1024 * 1024, data.GetProperty("maxCachedBytes").GetInt64());
        Assert.Equal(4L * 1024 * 1024, options.MaxCachedBytes);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public ManualTimeProvider(long timestampFrequency = TimeSpan.TicksPerSecond, long? initialTimestamp = null)
        {
            TimestampFrequency = timestampFrequency;
            _timestamp = initialTimestamp ?? timestampFrequency;
        }

        public override long TimestampFrequency { get; }

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public void Advance(TimeSpan delta)
        {
            var ticks = (long)Math.Round(delta.TotalSeconds * TimestampFrequency);
            Interlocked.Add(ref _timestamp, ticks);
        }
    }
}
