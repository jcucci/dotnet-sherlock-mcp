using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Sherlock.MCP.Runtime.Il;
using Sherlock.MCP.Runtime.ProjectAssets;

namespace Sherlock.MCP.Runtime.Inspection;

public sealed class SharedInspectionContextProvider : IInspectionContextProvider, IMetadataReaderProvider, IDisposable
{
    internal static readonly TimeSpan DefaultPacksRecheckInterval = TimeSpan.FromSeconds(10);

    private abstract class LeasedEntry
    {
        private readonly object _gate = new();
        private int _refCount;
        private bool _retired;

        protected LeasedEntry(long fileStampTicks, long fileLength)
        {
            FileStampTicks = fileStampTicks;
            FileLength = fileLength;
        }

        public long FileStampTicks { get; }

        public long FileLength { get; }

        public long LastAccess;

        public bool TryAcquire()
        {
            lock (_gate)
            {
                if (_retired) return false;
                _refCount++;
                return true;
            }
        }

        public bool Release()
        {
            bool disposeNow;
            bool nowIdle;
            lock (_gate)
            {
                _refCount--;
                disposeNow = _retired && _refCount == 0;
                nowIdle = !_retired && _refCount == 0;
            }
            if (disposeNow) SafeDispose();
            return nowIdle;
        }

        public void Retire()
        {
            bool disposeNow;
            lock (_gate)
            {
                if (_retired) return;
                _retired = true;
                disposeNow = _refCount == 0;
            }
            if (disposeNow) SafeDispose();
        }

        public bool IsIdle
        {
            get { lock (_gate) return !_retired && _refCount == 0; }
        }

        protected abstract void DisposeResource();

        private void SafeDispose()
        {
            try { DisposeResource(); } catch { }
        }
    }

    private sealed class Entry : LeasedEntry
    {
        private readonly object _packsCheckGate = new();
        private long _lastPacksCheckTimestamp;
        private long _lastPacksCheckGeneration;
        private bool _checkingPacks;

        public Entry(
            IAssemblyInspectionContext context,
            long fileStampTicks,
            long fileLength,
            string assetsStamp,
            string runtimeConfigStamp,
            long packsCheckTimestamp,
            long packsCheckGeneration)
            : base(fileStampTicks, fileLength)
        {
            Context = context;
            AssetsStamp = assetsStamp;
            RuntimeConfigStamp = runtimeConfigStamp;
            _lastPacksCheckTimestamp = packsCheckTimestamp;
            _lastPacksCheckGeneration = packsCheckGeneration;
        }

        public IAssemblyInspectionContext Context { get; }

        public string AssetsStamp { get; }

        public string RuntimeConfigStamp { get; }

        public bool TryBeginPacksCheck(long generation, TimeProvider time, TimeSpan interval)
        {
            lock (_packsCheckGate)
            {
                if (_checkingPacks) return false;
                if (generation == _lastPacksCheckGeneration && time.GetElapsedTime(_lastPacksCheckTimestamp) < interval)
                    return false;

                _checkingPacks = true;
                return true;
            }
        }

        public void EndPacksCheck(long generation, long timestamp)
        {
            lock (_packsCheckGate)
            {
                _lastPacksCheckTimestamp = timestamp;
                _lastPacksCheckGeneration = generation;
                _checkingPacks = false;
            }
        }

        protected override void DisposeResource() => Context.Dispose();
    }

    private sealed class MetadataEntry : LeasedEntry
    {
        public MetadataEntry(PEReader peReader, long fileStampTicks, long fileLength) : base(fileStampTicks, fileLength)
        {
            PEReader = peReader;
            Reader = peReader.GetMetadataReader();
            Resolver = new MetadataTokenResolver(Reader);
            StateMachines = new Lazy<StateMachineMap>(() => Il.StateMachines.BuildMap(Reader), LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public PEReader PEReader { get; }

        public MetadataReader Reader { get; }

        public MetadataTokenResolver Resolver { get; }

        public Lazy<StateMachineMap> StateMachines { get; }

        protected override void DisposeResource() => PEReader.Dispose();
    }

    private sealed class CachePool<TEntry> where TEntry : LeasedEntry
    {
        public ConcurrentDictionary<string, Lazy<TEntry>> Entries { get; } = new(PathComparers.Comparer);

        public int Count;

        public int Evicting;
    }

    private readonly record struct ContextStamp(long Ticks, long Length, string AssetsStamp, string RuntimeConfigStamp);

    private readonly record struct FileStamp(long Ticks, long Length);

    private readonly CachePool<Entry> _entries = new();
    private readonly CachePool<MetadataEntry> _metadataEntries = new();
    private readonly RuntimeOptions _options;
    private readonly IRecentAssemblyRegistry? _recentAssemblies;
    private readonly TimeProvider _time;
    private readonly TimeSpan _packsRecheckInterval;
    private long _accessCounter;
    private int _disposed;

    public SharedInspectionContextProvider(RuntimeOptions options) : this(options, recentAssemblies: null)
    {
    }

    public SharedInspectionContextProvider(RuntimeOptions options, IRecentAssemblyRegistry? recentAssemblies)
        : this(options, recentAssemblies, TimeProvider.System, DefaultPacksRecheckInterval)
    {
    }

    internal SharedInspectionContextProvider(
        RuntimeOptions options,
        IRecentAssemblyRegistry? recentAssemblies,
        TimeProvider time,
        TimeSpan? packsRecheckInterval = null)
    {
        _options = options;
        _recentAssemblies = recentAssemblies;
        _time = time;
        _packsRecheckInterval = packsRecheckInterval ?? DefaultPacksRecheckInterval;
    }

    internal int CachedContextCount => Volatile.Read(ref _entries.Count);

    internal int CachedMetadataCount => Volatile.Read(ref _metadataEntries.Count);

    public InspectionContextLease Acquire(string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        ThrowIfDisposed();

        var fullPath = Path.GetFullPath(assemblyPath);
        var key = fullPath + BuildDepsKey(additionalSearchDirectories);

        var entry = AcquireEntry(
            _entries,
            key,
            () => CreateContextEntry(fullPath, additionalSearchDirectories),
            () => ReadContextStamp(fullPath),
            static (e, s) => e.FileStampTicks == s.Ticks
                && e.FileLength == s.Length
                && e.AssetsStamp == s.AssetsStamp
                && e.RuntimeConfigStamp == s.RuntimeConfigStamp,
            e => ShouldRetireForPacks(fullPath, e));

        _recentAssemblies?.Record(fullPath);
        return new InspectionContextLease(entry.Context, () => ReleaseEntry(_entries, entry));
    }

    public MetadataReaderLease AcquireMetadata(string assemblyPath)
    {
        ThrowIfDisposed();

        var fullPath = Path.GetFullPath(assemblyPath);

        var entry = AcquireEntry(
            _metadataEntries,
            fullPath,
            () => CreateMetadataEntry(fullPath),
            () => ReadFileStamp(fullPath),
            static (e, s) => e.FileStampTicks == s.Ticks && e.FileLength == s.Length,
            shouldRetire: null);

        return new MetadataReaderLease(
            entry.PEReader, entry.Reader, entry.Resolver, entry.StateMachines,
            () => ReleaseEntry(_metadataEntries, entry));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        RetireAll(_entries);
        RetireAll(_metadataEntries);
    }

    private TEntry AcquireEntry<TEntry, TStamp>(
        CachePool<TEntry> pool,
        string key,
        Func<TEntry> create,
        Func<TStamp> readStamp,
        Func<TEntry, TStamp, bool> stampMatches,
        Func<TEntry, bool>? shouldRetire)
        where TEntry : LeasedEntry
    {
        var hasStamp = false;
        TStamp stamp = default!;

        while (true)
        {
            ThrowIfDisposed();

            var createdHere = false;
            if (!pool.Entries.TryGetValue(key, out var lazy))
            {
                var candidate = new Lazy<TEntry>(() => CreateChecked(create), LazyThreadSafetyMode.ExecutionAndPublication);
                if (!pool.Entries.TryAdd(key, candidate))
                    continue;

                Interlocked.Increment(ref pool.Count);
                lazy = candidate;
                createdHere = true;
            }

            TEntry entry;
            try
            {
                entry = lazy.Value;
            }
            catch
            {
                RemoveEntry(pool, key, lazy);
                throw;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                RemoveEntry(pool, key, lazy);
                entry.Retire();
                throw new ObjectDisposedException(nameof(SharedInspectionContextProvider));
            }

            if (!createdHere)
            {
                if (!hasStamp)
                {
                    stamp = readStamp();
                    hasStamp = true;
                }

                if (!stampMatches(entry, stamp))
                {
                    stamp = readStamp();
                    if (!stampMatches(entry, stamp))
                    {
                        if (RemoveEntry(pool, key, lazy))
                            entry.Retire();
                        continue;
                    }
                }

                if (shouldRetire != null && shouldRetire(entry))
                {
                    if (RemoveEntry(pool, key, lazy))
                        entry.Retire();
                    continue;
                }
            }

            if (!entry.TryAcquire())
            {
                RemoveEntry(pool, key, lazy);
                continue;
            }

            Interlocked.Exchange(ref entry.LastAccess, Interlocked.Increment(ref _accessCounter));
            EvictOverflow(pool);
            return entry;
        }
    }

    private TEntry CreateChecked<TEntry>(Func<TEntry> create) where TEntry : LeasedEntry
    {
        ThrowIfDisposed();
        var entry = create();
        if (Volatile.Read(ref _disposed) != 0)
        {
            entry.Retire();
            throw new ObjectDisposedException(nameof(SharedInspectionContextProvider));
        }
        return entry;
    }

    private Entry CreateContextEntry(string fullPath, IReadOnlyList<string>? additionalSearchDirectories)
    {
        var stamp = ReadContextStamp(fullPath);
        var generation = NuGetCacheProbe.InvalidationCount;
        var timestamp = _time.GetTimestamp();
        var context = InspectionContextFactory.Create(fullPath, additionalSearchDirectories);
        return new Entry(context, stamp.Ticks, stamp.Length, stamp.AssetsStamp, stamp.RuntimeConfigStamp, timestamp, generation);
    }

    private bool ShouldRetireForPacks(string fullPath, Entry entry)
    {
        if (entry.Context.Framework.MissingFrameworks.Count == 0)
            return false;

        var generation = NuGetCacheProbe.InvalidationCount;
        if (!entry.TryBeginPacksCheck(generation, _time, _packsRecheckInterval))
            return false;

        try
        {
            return FrameworkReferenceResolver.PacksChanged(fullPath, entry.Context.Framework);
        }
        finally
        {
            entry.EndPacksCheck(generation, _time.GetTimestamp());
        }
    }

    private void ReleaseEntry<TEntry>(CachePool<TEntry> pool, TEntry entry) where TEntry : LeasedEntry
    {
        if (entry.Release() && Volatile.Read(ref _disposed) == 0)
            EvictOverflow(pool);
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static ContextStamp ReadContextStamp(string fullPath)
    {
        var fileInfo = RequireFile(fullPath);
        return new ContextStamp(
            fileInfo.LastWriteTimeUtc.Ticks,
            fileInfo.Length,
            ProjectAssetsLocator.AssetsStamp(fullPath),
            FrameworkReferenceResolver.RuntimeConfigStamp(fullPath));
    }

    private static FileStamp ReadFileStamp(string fullPath)
    {
        var fileInfo = RequireFile(fullPath);
        return new FileStamp(fileInfo.LastWriteTimeUtc.Ticks, fileInfo.Length);
    }

    private static FileInfo RequireFile(string fullPath)
    {
        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException($"Assembly file not found: {fullPath}", fullPath);
        return fileInfo;
    }

    private static MetadataEntry CreateMetadataEntry(string fullPath)
    {
        PEReader peReader;
        long stampTicks;
        long length;
        try
        {
            using var stream = File.OpenRead(fullPath);
            stampTicks = File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks;
            length = stream.Length;
            peReader = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new FileNotFoundException($"Assembly file not found: {fullPath}", fullPath, ex);
        }
        try
        {
            if (!peReader.HasMetadata)
                throw new BadImageFormatException($"File has no .NET metadata: {fullPath}", fullPath);
            return new MetadataEntry(peReader, stampTicks, length);
        }
        catch
        {
            peReader.Dispose();
            throw;
        }
    }

    private static bool RemoveEntry<TEntry>(CachePool<TEntry> pool, string key, Lazy<TEntry> lazy) where TEntry : LeasedEntry
    {
        if (!pool.Entries.TryRemove(new KeyValuePair<string, Lazy<TEntry>>(key, lazy)))
            return false;

        Interlocked.Decrement(ref pool.Count);
        return true;
    }

    private static void RetireAll<TEntry>(CachePool<TEntry> pool) where TEntry : LeasedEntry
    {
        foreach (var pair in pool.Entries.ToArray())
        {
            if (!RemoveEntry(pool, pair.Key, pair.Value)) continue;
            if (pair.Value.IsValueCreated)
                pair.Value.Value.Retire();
        }
    }

    private static string BuildDepsKey(IReadOnlyList<string>? directories)
    {
        if (directories == null || directories.Count == 0) return "";

        var normalized = directories
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(Path.GetFullPath)
            .Distinct(PathComparers.Comparer)
            .OrderBy(d => d, PathComparers.Comparer)
            .ToArray();
        if (normalized.Length == 0) return "";

        var bytes = Encoding.UTF8.GetBytes(string.Join("|", normalized));
        return "|deps:" + Convert.ToHexString(SHA256.HashData(bytes))[..16];
    }

    private void EvictOverflow<TEntry>(CachePool<TEntry> pool) where TEntry : LeasedEntry
    {
        var max = Math.Max(1, _options.MaxLoadedAssemblies);
        if (Volatile.Read(ref pool.Count) <= max) return;
        if (Interlocked.CompareExchange(ref pool.Evicting, 1, 0) != 0) return;

        try
        {
            var overflow = Volatile.Read(ref pool.Count) - max;
            if (overflow <= 0) return;

            var idle = pool.Entries
                .Where(p => p.Value.IsValueCreated && p.Value.Value.IsIdle)
                .OrderBy(p => Interlocked.Read(ref p.Value.Value.LastAccess))
                .Take(overflow)
                .ToArray();

            foreach (var pair in idle)
            {
                if (RemoveEntry(pool, pair.Key, pair.Value))
                    pair.Value.Value.Retire();
            }
        }
        finally
        {
            Volatile.Write(ref pool.Evicting, 0);
        }
    }
}
