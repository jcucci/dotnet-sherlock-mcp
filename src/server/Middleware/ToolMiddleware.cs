using System.Collections.Concurrent;
using System.Diagnostics;
using ModelContextProtocol.Protocol;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Shared;

namespace Sherlock.MCP.Server.Middleware;

// Lightweight wrapper to add caching + timing around tool execution.
public sealed class ToolMiddleware
{
    private readonly IToolResponseCache _cache;
    private readonly ITelemetry _telemetry;
    private readonly RuntimeOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, ObjectCacheEntry> _objects = new(StringComparer.Ordinal);
    private int _objectCount;
    private long _objectAccessSequence;
    private int _compactingObjects;

    public ToolMiddleware(IToolResponseCache cache, ITelemetry telemetry, RuntimeOptions options)
        : this(cache, telemetry, options, timeProvider: null)
    {
    }

    public ToolMiddleware(IToolResponseCache cache, ITelemetry telemetry, RuntimeOptions options, TimeProvider? timeProvider)
    {
        _cache = cache;
        _telemetry = telemetry;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Execute(string cacheKey, Func<string> action, bool noCache = false)
    {
        if (TryGetCached(cacheKey, noCache, out var cached))
            return cached;

        var sw = Stopwatch.StartNew();
        var result = action();
        return Store(cacheKey, result, sw, noCache);
    }

    public async Task<string> ExecuteAsync(string cacheKey, Func<Task<string>> action, bool noCache = false)
    {
        if (TryGetCached(cacheKey, noCache, out var cached))
            return cached;

        var sw = Stopwatch.StartNew();
        var result = await action();
        return Store(cacheKey, result, sw, noCache);
    }

    public async Task<string> ExecuteWhenCacheableAsync(string cacheKey, Func<Task<(string Result, bool Cacheable)>> action, bool noCache = false)
    {
        if (TryGetCached(cacheKey, noCache, out var cached))
            return cached;

        var sw = Stopwatch.StartNew();
        var (result, cacheable) = await action();
        return Store(cacheKey, result, sw, noCache || !cacheable);
    }

    public CallToolResult Execute(string cacheKey, Func<ToolResponse> action, bool noCache = false)
    {
        if (TryGetCachedValue<CachedToolResponse>(cacheKey, noCache, out var cached))
            return cached.ToCallToolResult();

        var sw = Stopwatch.StartNew();
        var response = action();
        sw.Stop();
        _telemetry.TrackDuration("tool.duration", sw.Elapsed);

        if (!noCache && !ToolErrorFlag.IsErrorPayload(response.Text))
        {
            var entry = new CachedToolResponse(response);
            _cache.Set(cacheKey, entry, entry.EstimatedBytes, CacheTtl());
            return entry.ToCallToolResult();
        }

        return response.ToCallToolResult();
    }

    internal T ExecuteCached<T>(string cacheKey, Func<(T Value, int EstimatedBytes, bool Cacheable)> action, bool noCache = false) where T : class
    {
        if (TryGetCachedValue<T>(cacheKey, noCache, out var cached))
            return cached;

        var sw = Stopwatch.StartNew();
        var (value, estimatedBytes, cacheable) = action();
        sw.Stop();
        _telemetry.TrackDuration("tool.duration", sw.Elapsed);

        if (!noCache && cacheable)
            _cache.Set(cacheKey, value, estimatedBytes, CacheTtl());

        return value;
    }

    internal async Task<T> ExecuteCachedAsync<T>(string cacheKey, Func<Task<(T Value, int EstimatedBytes, bool Cacheable)>> action, bool noCache = false) where T : class
    {
        if (TryGetCachedValue<T>(cacheKey, noCache, out var cached))
            return cached;

        var sw = Stopwatch.StartNew();
        var (value, estimatedBytes, cacheable) = await action();
        sw.Stop();
        _telemetry.TrackDuration("tool.duration", sw.Elapsed);

        if (!noCache && cacheable)
            _cache.Set(cacheKey, value, estimatedBytes, CacheTtl());

        return value;
    }

    public T GetOrCreate<T>(string cacheKey, Func<T> factory, bool noCache = false) where T : class
    {
        if (noCache)
        {
            InvalidateNuGetProbeIfNeeded(cacheKey);
            return factory();
        }

        if (_objects.TryGetValue(cacheKey, out var entry))
        {
            var now = _timeProvider.GetTimestamp();
            if (entry.ExpiresTimestamp > now && entry.Value is T typed)
            {
                entry.Touch(Interlocked.Increment(ref _objectAccessSequence));
                _telemetry.Increment("cache.hit");
                return typed;
            }

            if (entry.ExpiresTimestamp <= now)
                TryRemoveObjectEntry(cacheKey, entry);
        }

        var value = factory();
        var nowTicks = _timeProvider.GetTimestamp();
        var newEntry = new ObjectCacheEntry(
            value,
            InMemoryToolResponseCache.ToExpiresTimestamp(_timeProvider, nowTicks, CacheTtl()),
            Interlocked.Increment(ref _objectAccessSequence));

        while (true)
        {
            if (_objects.TryAdd(cacheKey, newEntry))
            {
                Interlocked.Increment(ref _objectCount);
                break;
            }

            if (_objects.TryGetValue(cacheKey, out var existing) && _objects.TryUpdate(cacheKey, newEntry, existing))
                break;
        }

        var maxEntries = Math.Clamp(_options.MaxCachedResponses, 1, RuntimeOptions.MaxCachedResponsesLimit);
        if (Volatile.Read(ref _objectCount) > maxEntries)
            CompactObjects(maxEntries);

        return value;
    }

    private TimeSpan CacheTtl() => TimeSpan.FromSeconds(Math.Max(1, _options.CacheTtlSeconds));

    private static void InvalidateNuGetProbeIfNeeded(string cacheKey)
    {
        if (!cacheKey.StartsWith("project.", StringComparison.Ordinal))
            NuGetCacheProbe.InvalidateCache();
    }

    private bool TryGetCached(string cacheKey, bool noCache, out string cached)
    {
        if (noCache)
        {
            InvalidateNuGetProbeIfNeeded(cacheKey);
            cached = string.Empty;
            return false;
        }

        if (_cache.TryGet(cacheKey, out var hit) && hit != null)
        {
            _telemetry.Increment("cache.hit");
            cached = hit;
            return true;
        }

        cached = string.Empty;
        return false;
    }

    private bool TryGetCachedValue<T>(string cacheKey, bool noCache, out T cached) where T : class
    {
        if (noCache)
        {
            InvalidateNuGetProbeIfNeeded(cacheKey);
            cached = null!;
            return false;
        }

        if (_cache.TryGet<T>(cacheKey, out var hit) && hit != null)
        {
            _telemetry.Increment("cache.hit");
            cached = hit;
            return true;
        }

        cached = null!;
        return false;
    }

    private string Store(string cacheKey, string result, Stopwatch sw, bool noCache)
    {
        sw.Stop();
        _telemetry.TrackDuration("tool.duration", sw.Elapsed);

        if (!noCache && !ToolErrorFlag.IsErrorPayload(result))
            _cache.Set(cacheKey, result, CacheTtl());

        return result;
    }

    private bool TryRemoveObjectEntry(string key, ObjectCacheEntry entry)
    {
        if (!_objects.TryRemove(new KeyValuePair<string, ObjectCacheEntry>(key, entry)))
            return false;

        Interlocked.Decrement(ref _objectCount);
        return true;
    }

    private void CompactObjects(int maxEntries)
    {
        if (Interlocked.CompareExchange(ref _compactingObjects, 1, 0) != 0)
            return;

        try
        {
            var now = _timeProvider.GetTimestamp();
            foreach (var pair in _objects)
            {
                if (pair.Value.ExpiresTimestamp <= now)
                    TryRemoveObjectEntry(pair.Key, pair.Value);
            }

            if (Volatile.Read(ref _objectCount) <= maxEntries)
                return;

            var rawSnapshot = _objects.ToArray();
            var snapshot = new (string Key, ObjectCacheEntry Entry, long LastAccessed)[rawSnapshot.Length];
            for (var i = 0; i < rawSnapshot.Length; i++)
                snapshot[i] = (rawSnapshot[i].Key, rawSnapshot[i].Value, rawSnapshot[i].Value.LastAccessed);

            Array.Sort(snapshot, static (left, right) => left.LastAccessed.CompareTo(right.LastAccessed));

            foreach (var item in snapshot)
            {
                if (Volatile.Read(ref _objectCount) <= maxEntries)
                    break;

                TryRemoveObjectEntry(item.Key, item.Entry);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _compactingObjects, 0);
        }
    }

    private sealed class ObjectCacheEntry(object value, long expiresTimestamp, long lastAccessed)
    {
        private long _lastAccessed = lastAccessed;

        public object Value { get; } = value;

        public long ExpiresTimestamp { get; } = expiresTimestamp;

        public long LastAccessed => Volatile.Read(ref _lastAccessed);

        public void Touch(long sequence) => Volatile.Write(ref _lastAccessed, sequence);
    }
}
