using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.Telemetry;

namespace Sherlock.MCP.Runtime.Handles;

public sealed class AssemblyHandleRegistry : IAssemblyHandleRegistry
{
    public const string HandlePrefix = "asm_";
    private const string FileName = "handles.json";
    private const string LockFileName = "handles.json.lock";
    private const int StoreVersion = 1;
    private const int IdHexLength = 12;
    private const int LockRetryCount = 40;
    private const int IoRetryCount = 5;
    private static readonly TimeSpan UsagePersistInterval = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions StoreJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly record struct StoreFileStamp(bool Exists, long LastWriteTicks, long Length);

    private readonly RuntimeOptions _options;
    private readonly ITelemetry _telemetry;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, AssemblyHandle> _handles = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly object _persistGate = new();
    private bool _loaded;
    private StoreFileStamp? _diskStamp;
    private int _diskLoadCount;

    public AssemblyHandleRegistry(RuntimeOptions options, ITelemetry telemetry)
        : this(options, telemetry, TimeProvider.System)
    {
    }

    public AssemblyHandleRegistry(RuntimeOptions options, ITelemetry telemetry, TimeProvider time)
    {
        _options = options;
        _telemetry = telemetry;
        _time = time;
    }

    public string StorePath => Path.Combine(_options.StateDirectory, FileName);

    internal int DiskLoadCount => Volatile.Read(ref _diskLoadCount);

    private string LockPath => Path.Combine(_options.StateDirectory, LockFileName);

    public AssemblyHandle Open(string assemblyPath, IReadOnlyList<string>? additionalAssemblies = null)
    {
        var files = StampScope(assemblyPath, additionalAssemblies ?? []);
        var handle = new AssemblyHandle(ComputeId(files), files, _time.GetUtcNow());

        PersistUpdate(handle, preferHandle: true);
        return handle;
    }

    public HandleLookup Resolve(string handleId)
    {
        var id = handleId.Trim();
        AssemblyHandle? handle;
        lock (_gate)
        {
            if (!_loaded || !_handles.ContainsKey(id))
                MergeFromDiskLocked(force: false);
            if (!_handles.TryGetValue(id, out handle))
                return new HandleLookup(HandleStatus.Unknown, Handle: null);
        }

        var (changedFiles, missingFiles) = handle.InspectChanges();
        if (changedFiles.Count > 0)
            return new HandleLookup(HandleStatus.Stale, handle, changedFiles, missingFiles);

        bool persistUsage;
        AssemblyHandle updated;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var current = _handles.TryGetValue(id, out var existing) ? existing : handle;
            persistUsage = now - current.LastUsedUtc >= UsagePersistInterval;
            updated = now > current.LastUsedUtc ? current with { LastUsedUtc = now } : current;
            _handles[id] = updated;
        }

        if (persistUsage)
            PersistUpdate(updated, preferHandle: false);

        return new HandleLookup(HandleStatus.Resolved, updated, ChangedFiles: [], MissingFiles: []);
    }

    internal static string ComputeId(IReadOnlyList<AssemblyFileStamp> files)
    {
        var caseInsensitive = PathComparers.Comparison == StringComparison.OrdinalIgnoreCase;
        var material = string.Join('\n', files.Select(file =>
            $"{(caseInsensitive ? file.Path.ToUpperInvariant() : file.Path)}|{file.LastWriteTicks}|{file.Length}"));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return HandlePrefix + Convert.ToHexString(hash)[..IdHexLength].ToLowerInvariant();
    }

    private void PersistUpdate(AssemblyHandle handle, bool preferHandle)
    {
        lock (_persistGate)
        {
            using var storeLock = TryAcquireStoreLock(out var canPersist);
            if (!canPersist)
            {
                lock (_gate)
                {
                    if (preferHandle || !_handles.TryGetValue(handle.Id, out var existing) || existing.LastUsedUtc < handle.LastUsedUtc)
                        _handles[handle.Id] = handle;
                }
                _telemetry.Increment("handles.persist_failed");
                return;
            }

            var (loaded, readStamp) = Load();

            HandleStore store;
            lock (_gate)
            {
                _loaded = true;
                _diskStamp = readStamp;
                MergeHandlesLocked(loaded);
                if (preferHandle || !_handles.TryGetValue(handle.Id, out var existing) || existing.LastUsedUtc < handle.LastUsedUtc)
                    _handles[handle.Id] = handle;
                store = BuildStoreSnapshotLocked();
            }

            if (WriteStore(store, out var writtenStamp))
            {
                lock (_gate) _diskStamp = writtenStamp;
            }
        }
    }

    private static AssemblyFileStamp[] StampScope(string assemblyPath, IReadOnlyList<string> additionalAssemblies)
    {
        var primary = Stamp(assemblyPath);
        var additional = additionalAssemblies
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Stamp)
            .Where(stamp => !string.Equals(stamp.Path, primary.Path, PathComparers.Comparison))
            .DistinctBy(stamp => stamp.Path, PathComparers.Comparer)
            .OrderBy(stamp => stamp.Path, PathComparers.Comparer);
        return [primary, .. additional];
    }

    private static AssemblyFileStamp Stamp(string path) =>
        AssemblyFileStamp.Read(path) ?? throw new FileNotFoundException($"Assembly file not found: {path}", path);

    private void EvictOverCapacityLocked()
    {
        var capacity = Math.Max(1, _options.MaxAssemblyHandles);
        if (_handles.Count <= capacity) return;

        foreach (var stale in _handles.Values.OrderByDescending(handle => handle.LastUsedUtc).Skip(capacity).ToArray())
            _handles.Remove(stale.Id);
    }

    private void MergeFromDiskLocked(bool force)
    {
        var currentStamp = TryReadStoreStamp();
        if (!force && _loaded && _diskStamp == currentStamp)
            return;

        _loaded = true;
        if (!currentStamp.Exists)
        {
            _diskStamp = currentStamp;
            return;
        }

        var (loaded, readStamp) = Load();
        _diskStamp = readStamp;
        MergeHandlesLocked(loaded);
    }

    private void MergeHandlesLocked(AssemblyHandle[] loaded)
    {
        foreach (var stored in loaded)
        {
            if (!_handles.TryGetValue(stored.Id, out var current) || current.LastUsedUtc < stored.LastUsedUtc)
                _handles[stored.Id] = stored;
        }
    }

    private HandleStore BuildStoreSnapshotLocked()
    {
        EvictOverCapacityLocked();
        return new HandleStore(StoreVersion, _handles.Values
            .OrderByDescending(handle => handle.LastUsedUtc)
            .Select(handle => new StoredHandle(
                handle.Id,
                handle.LastUsedUtc,
                handle.Files.Select(file => new StoredFile(file.Path, file.LastWriteTicks, file.Length)).ToArray()))
            .ToArray());
    }

    private StoreFileStamp TryReadStoreStamp()
    {
        try
        {
            var info = new FileInfo(StorePath);
            return info.Exists
                ? new StoreFileStamp(true, info.LastWriteTimeUtc.Ticks, info.Length)
                : new StoreFileStamp(false, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new StoreFileStamp(false, 0, 0);
        }
    }

    private (AssemblyHandle[] Handles, StoreFileStamp? Stamp) Load()
    {
        for (var attempt = 0; attempt < IoRetryCount; attempt++)
        {
            try
            {
                using var stream = new FileStream(StorePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var stamp = new StoreFileStamp(true, File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks, stream.Length);
                Interlocked.Increment(ref _diskLoadCount);

                var store = JsonSerializer.Deserialize<HandleStore>(stream, StoreJsonOptions);
                if (store is not { Version: StoreVersion, Handles: { } entries })
                    return ([], stamp);

                var handles = entries
                    .Where(IsWellFormed)
                    .Select(entry => new AssemblyHandle(
                        entry.Id,
                        entry.Files.Select(file => new AssemblyFileStamp(file.Path, file.LastWriteTicks, file.Length)).ToArray(),
                        entry.LastUsedUtc))
                    .ToArray();
                return (handles, stamp);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return ([], new StoreFileStamp(false, 0, 0));
            }
            catch (JsonException)
            {
                _telemetry.Increment("handles.load_failed");
                return ([], TryReadStoreStamp());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt + 1 < IoRetryCount)
                {
                    Thread.Sleep(15 * (attempt + 1));
                    continue;
                }
                _telemetry.Increment("handles.load_failed");
                return ([], null);
            }
        }

        return ([], null);
    }

    private static bool IsWellFormed(StoredHandle? entry) =>
        entry is { Id.Length: > 0, Files.Count: > 0 }
        && entry.Files.All(file => file is { Path.Length: > 0 });

    private FileStream? TryAcquireStoreLock(out bool acquired)
    {
        try
        {
            Directory.CreateDirectory(_options.StateDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            acquired = false;
            return null;
        }

        for (var attempt = 0; attempt < LockRetryCount; attempt++)
        {
            try
            {
                var stream = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                acquired = true;
                return stream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt + 1 < LockRetryCount)
                    Thread.Sleep(Math.Min(50, 10 + attempt * 5));
            }
        }

        acquired = false;
        return null;
    }

    private bool WriteStore(HandleStore store, out StoreFileStamp stamp)
    {
        var temporaryPath = $"{StorePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(store, StoreJsonOptions));
            MoveWithRetry(temporaryPath, StorePath);
            stamp = TryReadStoreStamp();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _telemetry.Increment("handles.persist_failed");
            TryDelete(temporaryPath);
            stamp = default;
            return false;
        }
    }

    private static void MoveWithRetry(string sourcePath, string destinationPath)
    {
        for (var attempt = 0; attempt < IoRetryCount; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt + 1 < IoRetryCount)
            {
                Thread.Sleep(15 * (attempt + 1));
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed record HandleStore(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("handles")] IReadOnlyList<StoredHandle>? Handles);

    private sealed record StoredHandle(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("lastUsedUtc")] DateTimeOffset LastUsedUtc,
        [property: JsonPropertyName("files")] IReadOnlyList<StoredFile> Files);

    private sealed record StoredFile(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("lastWriteTicks")] long LastWriteTicks,
        [property: JsonPropertyName("length")] long Length);
}
