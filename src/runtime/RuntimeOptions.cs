using System.Collections.Concurrent;
using Sherlock.MCP.Runtime.ProjectEvaluation;
using Sherlock.MCP.Runtime.SourceLink;

namespace Sherlock.MCP.Runtime;

public class RuntimeOptions
{
    public const int InitialDefaultMaxItems = 50;
    public const int MaxDefaultMaxItems = 1_000;
    public const int MaxCacheTtlSeconds = 86_400;
    public const int MaxLoadedAssembliesLimit = 1_024;
    public const int MaxCachedResponsesLimit = 10_000;
    public const long DefaultMaxCachedBytes = 32L * 1024 * 1024;
    public const long MaxCachedBytesLimit = 1_024L * 1024 * 1024;
    public const int MaxAssemblyHandlesLimit = 10_000;

    private readonly Lock _gate = new();
    private int _defaultMaxItems = InitialDefaultMaxItems;
    private int _cacheTtlSeconds = 300;
    private int _maxLoadedAssemblies = 64;
    private int _maxCachedResponses = 256;
    private long _maxCachedBytes = DefaultMaxCachedBytes;
    private int _maxAssemblyHandles = 256;
    private string _stateDirectory;
    private SourceFetchMode _sourceFetch;
    private IReadOnlyList<string> _sourceFetchHosts;
    private ProjectEvaluationMode _projectEvaluation;

    public RuntimeOptions()
    {
        _stateDirectory = DefaultStateDirectory();
        _sourceFetch = DefaultSourceFetch();
        _sourceFetchHosts = KnownSourceHosts;
        _projectEvaluation = DefaultProjectEvaluation();

        ToolSpecificMaxItems = new ConcurrentDictionary<string, int>(ToolNameComparer.Instance)
        {
            ["get_type_members"] = 50,       // Mixed kinds; summary items are small
            ["get_type_methods"] = 25,       // Methods have parameters, large payloads
            ["get_type_properties"] = 40,    // Properties moderately sized
            ["get_type_fields"] = 75,        // Fields are compact
            ["get_type_events"] = 50,        // Events moderately sized
            ["get_type_constructors"] = 30,  // Constructors have parameters
            ["get_all_type_members"] = 20,   // Combined view, keep small
            ["analyze_assembly"] = 50,       // Type summaries
            ["analyze_type"] = 25,           // Combined members
            ["get_types_from_assembly"] = 50, // Type summaries
            ["find_implementations_of"] = 50,
            ["find_methods_returning"] = 50,
            ["find_references_to"] = 25,     // Broader sweep, keep smaller
            ["search_members"] = 50,
            ["compare_api_surface"] = 100    // Change rows are compact
        };
    }

    public int DefaultMaxItems
    {
        get { lock (_gate) return _defaultMaxItems; }
        set { lock (_gate) _defaultMaxItems = Math.Clamp(value, 1, MaxDefaultMaxItems); }
    }

    public int CacheTtlSeconds
    {
        get { lock (_gate) return _cacheTtlSeconds; }
        set { lock (_gate) _cacheTtlSeconds = Math.Clamp(value, 1, MaxCacheTtlSeconds); }
    }

    public int MaxLoadedAssemblies
    {
        get { lock (_gate) return _maxLoadedAssemblies; }
        set { lock (_gate) _maxLoadedAssemblies = Math.Clamp(value, 1, MaxLoadedAssembliesLimit); }
    }

    public int MaxCachedResponses
    {
        get { lock (_gate) return _maxCachedResponses; }
        set { lock (_gate) _maxCachedResponses = Math.Clamp(value, 1, MaxCachedResponsesLimit); }
    }

    public long MaxCachedBytes
    {
        get { lock (_gate) return _maxCachedBytes; }
        set { lock (_gate) _maxCachedBytes = Math.Clamp(value, 1L, MaxCachedBytesLimit); }
    }

    public int MaxAssemblyHandles
    {
        get { lock (_gate) return _maxAssemblyHandles; }
        set { lock (_gate) _maxAssemblyHandles = Math.Clamp(value, 1, MaxAssemblyHandlesLimit); }
    }

    public string StateDirectory
    {
        get { lock (_gate) return _stateDirectory; }
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            lock (_gate) _stateDirectory = value;
        }
    }

    public SourceFetchMode SourceFetch
    {
        get { lock (_gate) return _sourceFetch; }
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            lock (_gate) _sourceFetch = value;
        }
    }

    public IReadOnlyList<string> SourceFetchHosts
    {
        get { lock (_gate) return _sourceFetchHosts; }
        set
        {
            var copy = value is null
                ? []
                : value.Where(host => !string.IsNullOrWhiteSpace(host)).Select(host => host.Trim()).ToArray();
            lock (_gate) _sourceFetchHosts = copy;
        }
    }

    public ProjectEvaluationMode ProjectEvaluation
    {
        get { lock (_gate) return _projectEvaluation; }
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            lock (_gate) _projectEvaluation = value;
        }
    }

    public static readonly IReadOnlyList<string> KnownSourceHosts =
    [
        "raw.githubusercontent.com",
        "gitlab.com",
        "bitbucket.org",
        "api.bitbucket.org",
        "dev.azure.com",
        "*.visualstudio.com"
    ];

    public static bool TryParseSourceFetch(string? value, out SourceFetchMode mode)
    {
        mode = value?.Trim().ToLowerInvariant() switch
        {
            "off" or "false" or "0" or "none" => SourceFetchMode.Off,
            "known-hosts" or "knownhosts" or "known" => SourceFetchMode.KnownHosts,
            "any" or "anyhost" or "any-host" or "true" or "1" => SourceFetchMode.AnyHost,
            _ => (SourceFetchMode)(-1)
        };
        return Enum.IsDefined(mode);
    }

    public static bool TryParseProjectEvaluation(string? value, out ProjectEvaluationMode mode)
    {
        mode = value?.Trim().ToLowerInvariant() switch
        {
            "auto" or "on" or "msbuild" or "true" or "1" => ProjectEvaluationMode.Auto,
            "off" or "xml" or "false" or "0" or "none" => ProjectEvaluationMode.Off,
            _ => (ProjectEvaluationMode)(-1)
        };
        return Enum.IsDefined(mode);
    }

    public ConcurrentDictionary<string, int> ToolSpecificMaxItems { get; }

    public int GetMaxItemsForTool(string toolName)
    {
        var defaultMax = DefaultMaxItems;
        if (ToolSpecificMaxItems.TryGetValue(toolName, out var specific))
        {
            var boundedSpecific = Math.Clamp(specific, 1, MaxDefaultMaxItems);
            return defaultMax switch
            {
                < InitialDefaultMaxItems => Math.Min(defaultMax, boundedSpecific),
                > InitialDefaultMaxItems => Math.Max(defaultMax, boundedSpecific),
                _ => boundedSpecific
            };
        }

        return defaultMax;
    }

    public RuntimeOptionsSnapshot Snapshot()
    {
        lock (_gate)
        {
            return SnapshotLocked();
        }
    }

    public RuntimeOptionsSnapshot Update(
        int? defaultMaxItems = null,
        int? cacheTtlSeconds = null,
        int? maxLoadedAssemblies = null,
        int? maxCachedResponses = null,
        long? maxCachedBytes = null,
        int? maxAssemblyHandles = null,
        SourceFetchMode? sourceFetch = null,
        string?[]? addSourceFetchHosts = null,
        string?[]? removeSourceFetchHosts = null,
        ProjectEvaluationMode? projectEvaluation = null)
    {
        lock (_gate)
        {
            if (defaultMaxItems.HasValue) _defaultMaxItems = Math.Clamp(defaultMaxItems.Value, 1, MaxDefaultMaxItems);
            if (cacheTtlSeconds.HasValue) _cacheTtlSeconds = Math.Clamp(cacheTtlSeconds.Value, 1, MaxCacheTtlSeconds);
            if (maxLoadedAssemblies.HasValue) _maxLoadedAssemblies = Math.Clamp(maxLoadedAssemblies.Value, 1, MaxLoadedAssembliesLimit);
            if (maxCachedResponses.HasValue) _maxCachedResponses = Math.Clamp(maxCachedResponses.Value, 1, MaxCachedResponsesLimit);
            if (maxCachedBytes.HasValue) _maxCachedBytes = Math.Clamp(maxCachedBytes.Value, 1L, MaxCachedBytesLimit);
            if (maxAssemblyHandles.HasValue) _maxAssemblyHandles = Math.Clamp(maxAssemblyHandles.Value, 1, MaxAssemblyHandlesLimit);
            if (sourceFetch.HasValue) _sourceFetch = sourceFetch.Value;
            if (projectEvaluation.HasValue) _projectEvaluation = projectEvaluation.Value;

            if (addSourceFetchHosts is { Length: > 0 } || removeSourceFetchHosts is { Length: > 0 })
                _sourceFetchHosts = UpdatedHosts(_sourceFetchHosts, addSourceFetchHosts ?? [], removeSourceFetchHosts ?? []);

            return SnapshotLocked();
        }
    }

    private RuntimeOptionsSnapshot SnapshotLocked() =>
        new(
            _defaultMaxItems,
            _cacheTtlSeconds,
            _maxLoadedAssemblies,
            _maxCachedResponses,
            _maxCachedBytes,
            _maxAssemblyHandles,
            _sourceFetch,
            _sourceFetchHosts.ToArray(),
            _projectEvaluation);

    private static string[] UpdatedHosts(IReadOnlyList<string> current, string?[] add, string?[] remove)
    {
        var removed = remove
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .Select(host => host!.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return current
            .Concat(add.Where(host => !string.IsNullOrWhiteSpace(host)).Select(host => host!.Trim()))
            .Where(host => !removed.Contains(host))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static SourceFetchMode DefaultSourceFetch() =>
        TryParseSourceFetch(Environment.GetEnvironmentVariable("SHERLOCK_SOURCE_FETCH"), out var mode)
            ? mode
            : SourceFetchMode.KnownHosts;

    private static ProjectEvaluationMode DefaultProjectEvaluation() =>
        TryParseProjectEvaluation(Environment.GetEnvironmentVariable("SHERLOCK_PROJECT_EVALUATION"), out var mode)
            ? mode
            : ProjectEvaluationMode.Auto;

    private static string DefaultStateDirectory() =>
        Environment.GetEnvironmentVariable("SHERLOCK_STATE_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(LocalApplicationDataOrTemp(), "sherlock");

    private static string LocalApplicationDataOrTemp() =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } localData
            ? localData
            : Path.GetTempPath();
}
