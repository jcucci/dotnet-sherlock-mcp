using System.Collections.Concurrent;

namespace Sherlock.MCP.Runtime.Caching;

public sealed class InMemoryToolResponseCache : IToolResponseCache
{
    private readonly ConcurrentDictionary<string, CacheEntry> _store = new(StringComparer.Ordinal);
    private readonly RuntimeOptions? _options;
    private readonly TimeProvider _timeProvider;
    private int _entryCount;
    private long _totalBytes;
    private long _accessSequence;
    private int _compacting;

    public InMemoryToolResponseCache()
        : this(options: null, timeProvider: null)
    {
    }

    public InMemoryToolResponseCache(RuntimeOptions options)
        : this(options, timeProvider: null)
    {
    }

    public InMemoryToolResponseCache(RuntimeOptions? options, TimeProvider? timeProvider)
    {
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int EntryCount => Math.Max(0, Volatile.Read(ref _entryCount));

    public long EstimatedBytes => Math.Max(0L, Volatile.Read(ref _totalBytes));

    private int MaxEntries => Math.Clamp(_options?.MaxCachedResponses ?? 256, 1, RuntimeOptions.MaxCachedResponsesLimit);

    private long MaxBytes => Math.Clamp(_options?.MaxCachedBytes ?? RuntimeOptions.DefaultMaxCachedBytes, 1L, RuntimeOptions.MaxCachedBytesLimit);

    public bool TryGet(string key, out string? payload) =>
        TryGet<string>(key, out payload);

    public void Set(string key, string payload, TimeSpan ttl) =>
        Set(key, payload, EstimateStringBytes(payload), ttl);

    public bool TryGet<T>(string key, out T? value) where T : class
    {
        value = null;
        if (!_store.TryGetValue(key, out var entry))
            return false;

        var now = _timeProvider.GetTimestamp();
        if (entry.ExpiresTimestamp > now)
        {
            if (entry.Value is T typed)
            {
                entry.Touch(Interlocked.Increment(ref _accessSequence));
                value = typed;
                return true;
            }

            return false;
        }

        TryRemoveEntry(key, entry);
        return false;
    }

    public void Set<T>(string key, T value, int estimatedBytes, TimeSpan ttl) where T : class
    {
        var sizeBytes = Math.Max(1, estimatedBytes);
        var maxEntries = MaxEntries;
        var maxBytes = MaxBytes;

        if (ttl <= TimeSpan.Zero || sizeBytes > maxBytes)
        {
            if (_store.TryGetValue(key, out var stale))
                TryRemoveEntry(key, stale);
            return;
        }

        var now = _timeProvider.GetTimestamp();
        var expires = ToExpiresTimestamp(_timeProvider, now, ttl);
        var newEntry = new CacheEntry(value, sizeBytes, expires, Interlocked.Increment(ref _accessSequence));

        while (true)
        {
            if (_store.TryAdd(key, newEntry))
            {
                Interlocked.Increment(ref _entryCount);
                Interlocked.Add(ref _totalBytes, sizeBytes);
                break;
            }

            if (_store.TryGetValue(key, out var existing) && _store.TryUpdate(key, newEntry, existing))
            {
                Interlocked.Add(ref _totalBytes, (long)sizeBytes - existing.SizeBytes);
                break;
            }
        }

        if (Volatile.Read(ref _entryCount) > maxEntries || Volatile.Read(ref _totalBytes) > maxBytes)
            Compact(maxEntries, maxBytes);
    }

    public static int EstimateStringBytes(string value) =>
        value.Length == 0 ? 1 : value.Length > int.MaxValue / sizeof(char) ? int.MaxValue : value.Length * sizeof(char);

    private bool TryRemoveEntry(string key, CacheEntry entry)
    {
        if (!_store.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry)))
            return false;

        Interlocked.Decrement(ref _entryCount);
        Interlocked.Add(ref _totalBytes, -entry.SizeBytes);
        return true;
    }

    private void Compact(int maxEntries, long maxBytes)
    {
        if (Interlocked.CompareExchange(ref _compacting, 1, 0) != 0)
            return;

        try
        {
            var now = _timeProvider.GetTimestamp();
            foreach (var pair in _store)
            {
                if (pair.Value.ExpiresTimestamp <= now)
                    TryRemoveEntry(pair.Key, pair.Value);
            }

            if (Volatile.Read(ref _entryCount) <= maxEntries && Volatile.Read(ref _totalBytes) <= maxBytes)
                return;

            var rawSnapshot = _store.ToArray();
            var snapshot = new (string Key, CacheEntry Entry, long LastAccessed)[rawSnapshot.Length];
            for (var i = 0; i < rawSnapshot.Length; i++)
                snapshot[i] = (rawSnapshot[i].Key, rawSnapshot[i].Value, rawSnapshot[i].Value.LastAccessed);

            Array.Sort(snapshot, static (left, right) => left.LastAccessed.CompareTo(right.LastAccessed));

            foreach (var item in snapshot)
            {
                if (Volatile.Read(ref _entryCount) <= maxEntries && Volatile.Read(ref _totalBytes) <= maxBytes)
                    break;

                TryRemoveEntry(item.Key, item.Entry);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _compacting, 0);
        }
    }

    public static long ToExpiresTimestamp(TimeProvider timeProvider, long nowTimestamp, TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
            return nowTimestamp;

        var maxDelta = nowTimestamp >= 0 ? long.MaxValue - nowTimestamp : long.MaxValue;
        var frequency = timeProvider.TimestampFrequency;
        if (frequency == TimeSpan.TicksPerSecond)
            return ttl.Ticks >= maxDelta
                ? (nowTimestamp >= 0 ? long.MaxValue : nowTimestamp + maxDelta)
                : nowTimestamp + ttl.Ticks;

        var delta = ttl.TotalSeconds * frequency;
        if (double.IsNaN(delta) || delta >= (double)maxDelta)
            return nowTimestamp >= 0 ? long.MaxValue : nowTimestamp + maxDelta;

        var deltaTicks = (long)Math.Ceiling(delta);
        if (deltaTicks <= 0)
            deltaTicks = 1;

        return deltaTicks >= maxDelta
            ? (nowTimestamp >= 0 ? long.MaxValue : nowTimestamp + maxDelta)
            : nowTimestamp + deltaTicks;
    }

    private sealed class CacheEntry
    {
        private long _lastAccessed;

        public CacheEntry(object value, int sizeBytes, long expiresTimestamp, long lastAccessed)
        {
            Value = value;
            SizeBytes = sizeBytes;
            ExpiresTimestamp = expiresTimestamp;
            _lastAccessed = lastAccessed;
        }

        public object Value { get; }

        public int SizeBytes { get; }

        public long ExpiresTimestamp { get; }

        public long LastAccessed => Volatile.Read(ref _lastAccessed);

        public void Touch(long sequence) => Volatile.Write(ref _lastAccessed, sequence);
    }
}
