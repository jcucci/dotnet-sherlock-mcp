using System.Collections.Concurrent;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.ProjectAssets;

namespace Sherlock.MCP.Runtime.Decompilation;

public sealed class DecompilerService : IDecompilerService, IDisposable
{
    private readonly record struct DecompilerStamp(long Ticks, long Length, string AssetsStamp, string RuntimeConfigStamp);

    private sealed class Entry
    {
        private readonly object _gate = new();
        private readonly object _packsCheckGate = new();
        private int _refCount;
        private bool _retired;
        private long _lastPacksCheckTimestamp;
        private long _lastPacksCheckGeneration;
        private bool _checkingPacks;

        public Entry(
            PEFile mainModule,
            DecompilerTypeSystem typeSystem,
            MetadataFile[] referencedModules,
            FrameworkResolution framework,
            DecompilerStamp stamp,
            long packsCheckTimestamp,
            long packsCheckGeneration)
        {
            MainModule = mainModule;
            TypeSystem = typeSystem;
            ReferencedModules = referencedModules;
            Framework = framework;
            Stamp = stamp;
            _lastPacksCheckTimestamp = packsCheckTimestamp;
            _lastPacksCheckGeneration = packsCheckGeneration;
        }

        public PEFile MainModule { get; }

        public DecompilerTypeSystem TypeSystem { get; }

        public MetadataFile[] ReferencedModules { get; }

        public FrameworkResolution Framework { get; }

        public DecompilerStamp Stamp { get; }

        public SemaphoreSlim DecompileGate { get; } = new(1, 1);

        public long LastAccess;

        public bool IsIdle
        {
            get { lock (_gate) return !_retired && _refCount == 0; }
        }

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

        private void SafeDispose()
        {
            try { DecompileGate.Dispose(); } catch { }
            try { MainModule.Dispose(); } catch { }
            foreach (var module in ReferencedModules)
            {
                try { module.Dispose(); } catch { }
            }
        }
    }

    private sealed class TrackingAssemblyResolver(
        UniversalAssemblyResolver inner,
        Dictionary<string, string> exactDependencyPaths,
        string[] priorityDirectories) : IAssemblyResolver
    {
        private readonly ConcurrentBag<MetadataFile> _resolved = [];

        public IReadOnlyCollection<MetadataFile> ResolvedModules => _resolved;

        public IDisposable? BeginSnapshot() => inner.BeginSnapshot();

        public MetadataFile? Resolve(IAssemblyReference reference) =>
            TryResolveExact(reference) ?? Track(inner.Resolve(reference));

        public Task<MetadataFile?> ResolveAsync(IAssemblyReference reference) =>
            TryResolveExact(reference) is { } exact
                ? Task.FromResult<MetadataFile?>(exact)
                : ResolveInnerAsync(reference);

        public MetadataFile? ResolveModule(MetadataFile mainModule, string moduleName) =>
            Track(inner.ResolveModule(mainModule, moduleName));

        public async Task<MetadataFile?> ResolveModuleAsync(MetadataFile mainModule, string moduleName) =>
            Track(await inner.ResolveModuleAsync(mainModule, moduleName).ConfigureAwait(false));

        private async Task<MetadataFile?> ResolveInnerAsync(IAssemblyReference reference) =>
            Track(await inner.ResolveAsync(reference).ConfigureAwait(false));

        private MetadataFile? TryResolveExact(IAssemblyReference reference)
        {
            if (reference.IsWindowsRuntime || exactDependencyPaths.Count == 0)
                return null;
            if (!exactDependencyPaths.TryGetValue(reference.Name, out var path))
                return null;
            if (ExistsInPriorityDirectories(reference.Name))
                return null;

            try
            {
                using var stream = File.OpenRead(path);
                return Track(new PEFile(path, stream, PEStreamOptions.PrefetchMetadata | PEStreamOptions.LeaveOpen));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                return null;
            }
        }

        private bool ExistsInPriorityDirectories(string assemblyName)
        {
            foreach (var directory in priorityDirectories)
            {
                if (File.Exists(Path.Combine(directory, assemblyName + ".dll"))
                    || File.Exists(Path.Combine(directory, assemblyName + ".exe")))
                    return true;
            }
            return false;
        }

        private MetadataFile? Track(MetadataFile? module)
        {
            if (module != null) _resolved.Add(module);
            return module;
        }
    }

    private readonly ConcurrentDictionary<string, Lazy<Entry>> _entries = new(PathComparers.Comparer);
    private readonly RuntimeOptions _options;
    private readonly TimeProvider _time;
    private readonly TimeSpan _packsRecheckInterval;
    private int _count;
    private int _evicting;
    private long _accessCounter;
    private int _buildCount;
    private int _disposed;

    public DecompilerService() : this(new RuntimeOptions())
    {
    }

    public DecompilerService(RuntimeOptions options)
        : this(options, TimeProvider.System, SharedInspectionContextProvider.DefaultPacksRecheckInterval)
    {
    }

    internal DecompilerService(RuntimeOptions options, TimeProvider time, TimeSpan? packsRecheckInterval = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time;
        _packsRecheckInterval = packsRecheckInterval ?? SharedInspectionContextProvider.DefaultPacksRecheckInterval;
    }

    internal int CachedTypeSystemCount => Volatile.Read(ref _count);

    internal int BuildCount => Volatile.Read(ref _buildCount);

    public string DecompileType(
        string assemblyPath, int typeMetadataToken, IReadOnlyList<string>? searchDirectories = null,
        CancellationToken cancellationToken = default) =>
        Decompile(assemblyPath, [typeMetadataToken], searchDirectories, cancellationToken)[0];

    public IReadOnlyList<string> DecompileMembers(
        string assemblyPath, IReadOnlyList<int> memberMetadataTokens, IReadOnlyList<string>? searchDirectories = null,
        CancellationToken cancellationToken = default) =>
        Decompile(assemblyPath, memberMetadataTokens, searchDirectories, cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        foreach (var pair in _entries.ToArray())
        {
            if (!RemoveEntry(pair.Key, pair.Value)) continue;
            if (pair.Value.IsValueCreated)
                pair.Value.Value.Retire();
        }
    }

    private string[] Decompile(
        string assemblyPath, IReadOnlyList<int> metadataTokens, IReadOnlyList<string>? searchDirectories,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (metadataTokens.Count == 0) return [];

        var fullPath = Path.GetFullPath(assemblyPath);
        var entry = AcquireEntry(fullPath, searchDirectories);
        try
        {
            entry.DecompileGate.Wait(cancellationToken);
            try
            {
                var decompiler = new CSharpDecompiler(entry.TypeSystem, CreateSettings())
                {
                    CancellationToken = cancellationToken
                };

                return metadataTokens
                    .Select(token =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return decompiler.DecompileAsString(MetadataTokens.EntityHandle(token)).ReplaceLineEndings("\n").Trim();
                    })
                    .ToArray();
            }
            finally
            {
                entry.DecompileGate.Release();
            }
        }
        finally
        {
            ReleaseEntry(entry);
        }
    }

    private Entry AcquireEntry(string fullPath, IReadOnlyList<string>? searchDirectories)
    {
        var key = fullPath + BuildDepsKey(searchDirectories);
        var hasStamp = false;
        DecompilerStamp stamp = default;

        while (true)
        {
            ThrowIfDisposed();

            var createdHere = false;
            if (!_entries.TryGetValue(key, out var lazy))
            {
                var candidate = new Lazy<Entry>(
                    () => CreateChecked(fullPath, searchDirectories),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                if (!_entries.TryAdd(key, candidate))
                    continue;

                Interlocked.Increment(ref _count);
                lazy = candidate;
                createdHere = true;
            }

            Entry entry;
            try
            {
                entry = lazy.Value;
            }
            catch
            {
                RemoveEntry(key, lazy);
                throw;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                RemoveEntry(key, lazy);
                entry.Retire();
                throw new ObjectDisposedException(nameof(DecompilerService));
            }

            if (!createdHere)
            {
                var refreshedThisIteration = false;
                if (!hasStamp)
                {
                    stamp = ReadStampOrRetire(key, lazy, entry, fullPath);
                    hasStamp = true;
                    refreshedThisIteration = true;
                }

                if (entry.Stamp != stamp)
                {
                    if (!refreshedThisIteration)
                        stamp = ReadStampOrRetire(key, lazy, entry, fullPath);

                    if (entry.Stamp != stamp)
                    {
                        if (RemoveEntry(key, lazy))
                            entry.Retire();
                        continue;
                    }
                }

                if (ShouldRetireForPacks(fullPath, entry))
                {
                    if (RemoveEntry(key, lazy))
                        entry.Retire();
                    continue;
                }
            }

            if (!entry.TryAcquire())
            {
                RemoveEntry(key, lazy);
                continue;
            }

            Interlocked.Exchange(ref entry.LastAccess, Interlocked.Increment(ref _accessCounter));
            EvictOverflow();
            return entry;
        }
    }

    private DecompilerStamp ReadStampOrRetire(string key, Lazy<Entry> lazy, Entry entry, string fullPath)
    {
        try
        {
            return ReadStamp(fullPath);
        }
        catch (FileNotFoundException)
        {
            if (RemoveEntry(key, lazy))
                entry.Retire();
            throw;
        }
    }

    private bool ShouldRetireForPacks(string fullPath, Entry entry)
    {
        if (entry.Framework.MissingFrameworks.Count == 0)
            return false;

        var generation = NuGetCacheProbe.InvalidationCount;
        if (!entry.TryBeginPacksCheck(generation, _time, _packsRecheckInterval))
            return false;

        try
        {
            return FrameworkReferenceResolver.PacksChanged(fullPath, entry.Framework);
        }
        finally
        {
            entry.EndPacksCheck(generation, _time.GetTimestamp());
        }
    }

    private Entry CreateChecked(string fullPath, IReadOnlyList<string>? searchDirectories)
    {
        ThrowIfDisposed();
        var entry = CreateEntry(fullPath, searchDirectories);
        if (Volatile.Read(ref _disposed) != 0)
        {
            entry.Retire();
            throw new ObjectDisposedException(nameof(DecompilerService));
        }
        return entry;
    }

    private Entry CreateEntry(string fullPath, IReadOnlyList<string>? searchDirectories)
    {
        var assetsStamp = ProjectAssetsLocator.AssetsStamp(fullPath);
        var runtimeConfigStamp = FrameworkReferenceResolver.RuntimeConfigStamp(fullPath);
        var packsGeneration = NuGetCacheProbe.InvalidationCount;
        var packsTimestamp = _time.GetTimestamp();

        PEFile module;
        long stampTicks;
        long length;
        try
        {
            using var stream = File.OpenRead(fullPath);
            stampTicks = File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks;
            length = stream.Length;
            module = new PEFile(fullPath, stream, PEStreamOptions.PrefetchEntireImage | PEStreamOptions.LeaveOpen);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new FileNotFoundException($"Assembly file not found: {fullPath}", fullPath, ex);
        }

        TrackingAssemblyResolver? trackingResolver = null;
        try
        {
            if (!module.Reader.HasMetadata)
                throw new BadImageFormatException($"File has no .NET metadata: {fullPath}", fullPath);

            var assets = ProjectAssetsLocator.Locate(fullPath);
            var framework = FrameworkReferenceResolver.Resolve(fullPath, assets);
            var (resolver, priorityDirectories) = CreateResolver(fullPath, module, searchDirectories, framework);
            var exactDependencies = BuildExactDependencyMap(assets);
            trackingResolver = new TrackingAssemblyResolver(resolver, exactDependencies, priorityDirectories);

            var typeSystem = new DecompilerTypeSystem(module, trackingResolver, CreateSettings());
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var referenced = trackingResolver.ResolvedModules
                .Where(m => !ReferenceEquals(m, module) && seen.Add(m))
                .ToArray();

            Interlocked.Increment(ref _buildCount);
            return new Entry(
                module,
                typeSystem,
                referenced,
                framework,
                new DecompilerStamp(stampTicks, length, assetsStamp, runtimeConfigStamp),
                packsTimestamp,
                packsGeneration);
        }
        catch
        {
            try { module.Dispose(); } catch { }
            if (trackingResolver != null)
            {
                foreach (var resolved in trackingResolver.ResolvedModules)
                {
                    try { resolved.Dispose(); } catch { }
                }
            }
            throw;
        }
    }

    private void ReleaseEntry(Entry entry)
    {
        if (entry.Release() && Volatile.Read(ref _disposed) == 0)
            EvictOverflow();
    }

    private bool RemoveEntry(string key, Lazy<Entry> lazy)
    {
        if (!_entries.TryRemove(new KeyValuePair<string, Lazy<Entry>>(key, lazy)))
            return false;

        Interlocked.Decrement(ref _count);
        return true;
    }

    private void EvictOverflow()
    {
        var max = Math.Max(1, _options.MaxLoadedAssemblies);
        if (Volatile.Read(ref _count) <= max) return;
        if (Interlocked.CompareExchange(ref _evicting, 1, 0) != 0) return;

        try
        {
            var overflow = Volatile.Read(ref _count) - max;
            if (overflow <= 0) return;

            var idle = _entries
                .Where(p => p.Value.IsValueCreated && p.Value.Value.IsIdle)
                .OrderBy(p => Interlocked.Read(ref p.Value.Value.LastAccess))
                .Take(overflow)
                .ToArray();

            foreach (var pair in idle)
            {
                if (RemoveEntry(pair.Key, pair.Value))
                    pair.Value.Value.Retire();
            }
        }
        finally
        {
            Volatile.Write(ref _evicting, 0);
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static DecompilerStamp ReadStamp(string fullPath)
    {
        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException($"Assembly file not found: {fullPath}", fullPath);

        return new DecompilerStamp(
            fileInfo.LastWriteTimeUtc.Ticks,
            fileInfo.Length,
            ProjectAssetsLocator.AssetsStamp(fullPath),
            FrameworkReferenceResolver.RuntimeConfigStamp(fullPath));
    }

    private static string BuildDepsKey(IReadOnlyList<string>? directories)
    {
        if (directories == null || directories.Count == 0) return "";

        var normalized = directories
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(NormalizeDirectory)
            .Distinct(PathComparers.Comparer)
            .OrderBy(d => d, PathComparers.Comparer)
            .ToArray();
        if (normalized.Length == 0) return "";

        var bytes = Encoding.UTF8.GetBytes(string.Join("|", normalized));
        return "|deps:" + Convert.ToHexString(SHA256.HashData(bytes))[..16];
    }

    private static string NormalizeDirectory(string directory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private static Dictionary<string, string> BuildExactDependencyMap(ProjectAssetsMatch? assets)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (assets == null) return map;

        foreach (var path in assets.ResolveDependencyPaths())
        {
            var assemblyName = Path.GetFileNameWithoutExtension(path);
            if (!string.IsNullOrEmpty(assemblyName))
                map.TryAdd(assemblyName, path);
        }

        return map;
    }

    private static (UniversalAssemblyResolver Resolver, string[] PriorityDirectories) CreateResolver(
        string assemblyPath,
        PEFile module,
        IReadOnlyList<string>? searchDirectories,
        FrameworkResolution framework)
    {
        var resolver = new UniversalAssemblyResolver(
            assemblyPath,
            throwOnError: false,
            targetFramework: module.DetectTargetFrameworkId(),
            streamOptions: PEStreamOptions.PrefetchMetadata);

        var added = new HashSet<string>(PathComparers.Comparer);
        var priorityDirectories = new List<string>();
        if (Path.GetDirectoryName(assemblyPath) is { Length: > 0 } assemblyDirectory)
        {
            var normalizedAssemblyDir = NormalizeDirectory(assemblyDirectory);
            added.Add(normalizedAssemblyDir);
            if (Directory.Exists(normalizedAssemblyDir))
                priorityDirectories.Add(normalizedAssemblyDir);
        }

        void AddDirectory(string? directory, bool isPriority = false)
        {
            if (string.IsNullOrWhiteSpace(directory)) return;
            string fullDirectory;
            try { fullDirectory = NormalizeDirectory(directory); }
            catch { return; }

            if (added.Add(fullDirectory) && Directory.Exists(fullDirectory))
            {
                resolver.AddSearchDirectory(fullDirectory);
                if (isPriority)
                    priorityDirectories.Add(fullDirectory);
            }
        }

        foreach (var directory in searchDirectories ?? [])
            AddDirectory(directory, isPriority: true);

        foreach (var directory in framework.SearchDirectories)
            AddDirectory(directory);

        AddDirectory(FrameworkReferenceResolver.HostRuntimeDirectory());
        return (resolver, priorityDirectories.ToArray());
    }

    private static DecompilerSettings CreateSettings() => new()
    {
        ThrowOnAssemblyResolveErrors = false
    };
}
