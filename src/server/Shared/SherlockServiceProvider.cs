using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ApiDiff;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Completions;
using Sherlock.MCP.Runtime.Decompilation;
using Sherlock.MCP.Runtime.FrameworkPatterns;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.ProjectEvaluation;
using Sherlock.MCP.Runtime.SourceLink;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Middleware;

namespace Sherlock.MCP.Server.Shared;

// Lightweight singleton service container for the MCP server process.
// Implements IServiceProviderIsService so ModelContextProtocol excludes injected services from
// generated tool input schemas without loading Microsoft.Extensions.DependencyInjection at startup.
internal sealed class SherlockServiceProvider : IServiceProvider, IServiceProviderIsService, IDisposable
{
    private static readonly Dictionary<Type, Func<SherlockServiceProvider, object>> Factories = new()
    {
        [typeof(ILogger<ProjectAnalysisService>)] = sp => sp._loggerFactory.CreateLogger<ProjectAnalysisService>(),
        [typeof(RuntimeOptions)] = _ => new RuntimeOptions(),
        [typeof(IRecentAssemblyRegistry)] = _ => new RecentAssemblyRegistry(),
        [typeof(SharedInspectionContextProvider)] = sp => sp.TrackDisposable(new SharedInspectionContextProvider(sp.GetLocked<RuntimeOptions>())),
        [typeof(IInspectionContextProvider)] = sp => sp.GetLocked<SharedInspectionContextProvider>(),
        [typeof(IMetadataReaderProvider)] = sp => sp.GetLocked<SharedInspectionContextProvider>(),
        [typeof(IToolResponseCache)] = sp => new InMemoryToolResponseCache(sp.GetLocked<RuntimeOptions>()),
        [typeof(ITelemetry)] = _ => new NoopTelemetry(),
        [typeof(IMemberAnalysisService)] = sp => new MemberAnalysisService(sp.GetLocked<IInspectionContextProvider>()),
        [typeof(ITypeAnalysisService)] = sp => new TypeAnalysisService(sp.GetLocked<IInspectionContextProvider>()),
        [typeof(IXmlDocService)] = _ => new XmlDocService(),
        [typeof(IProjectEvaluator)] = _ => new DotnetCliProjectEvaluator(),
        [typeof(IProjectAnalysisService)] = sp => new ProjectAnalysisService(
            sp.GetLocked<RuntimeOptions>(),
            sp.GetLocked<IProjectEvaluator>(),
            sp.GetLocked<ILogger<ProjectAnalysisService>>()),
        [typeof(IReverseLookupService)] = sp => new ReverseLookupService(sp.GetLocked<IInspectionContextProvider>()),
        [typeof(IIlAnalysisService)] = sp => new IlAnalysisService(sp.GetLocked<IInspectionContextProvider>(), sp.GetLocked<IMetadataReaderProvider>()),
        [typeof(IFrameworkPatternService)] = sp => new FrameworkPatternService(sp.GetLocked<IInspectionContextProvider>(), sp.GetLocked<IMetadataReaderProvider>()),
        [typeof(IDecompilerService)] = sp => sp.TrackDisposable(new DecompilerService(sp.GetLocked<RuntimeOptions>())),
        [typeof(ISourceFetcher)] = sp => new SourceFetcher(sp.GetLocked<RuntimeOptions>(), sp.TrackDisposable(SourceFetcher.CreateHttpClient())),
        [typeof(IOriginalSourceService)] = sp => new OriginalSourceService(sp.GetLocked<ISourceFetcher>()),
        [typeof(ISearchService)] = sp => new SearchService(sp.GetLocked<IInspectionContextProvider>()),
        [typeof(IApiDiffService)] = sp => new ApiDiffService(sp.GetLocked<IInspectionContextProvider>()),
        [typeof(ICompletionService)] = sp => new CompletionService(
            sp.GetLocked<IInspectionContextProvider>(),
            sp.GetLocked<IXmlDocService>(),
            sp.GetLocked<IRecentAssemblyRegistry>()),
        [typeof(IAssemblyHandleRegistry)] = sp => new AssemblyHandleRegistry(sp.GetLocked<RuntimeOptions>(), sp.GetLocked<ITelemetry>()),
        [typeof(ToolMiddleware)] = sp => new ToolMiddleware(sp.GetLocked<IToolResponseCache>(), sp.GetLocked<ITelemetry>(), sp.GetLocked<RuntimeOptions>())
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<Type, object> _instances = new();
    private readonly List<IDisposable> _disposables = [];
    private readonly StderrLoggerFactory _loggerFactory;
    private bool _disposed;

    public SherlockServiceProvider(StderrLoggerFactory loggerFactory, ToolGroupRegistry toolGroupRegistry)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(toolGroupRegistry);

        _loggerFactory = loggerFactory;
        _instances[typeof(IServiceProvider)] = this;
        _instances[typeof(IServiceProviderIsService)] = this;
        _instances[typeof(ILoggerFactory)] = loggerFactory;
        _instances[typeof(ToolGroupRegistry)] = toolGroupRegistry;
    }

    public bool IsService(Type serviceType) =>
        serviceType == typeof(IServiceProvider)
        || serviceType == typeof(IServiceProviderIsService)
        || serviceType == typeof(ILoggerFactory)
        || serviceType == typeof(ToolGroupRegistry)
        || Factories.ContainsKey(serviceType);

    public object? GetService(Type serviceType)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_instances.TryGetValue(serviceType, out var existing))
                return existing;

            if (!Factories.TryGetValue(serviceType, out var factory))
                return null;

            var created = factory(this);
            _instances[serviceType] = created;
            return created;
        }
    }

    public void Dispose()
    {
        List<IDisposable> toDispose;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            toDispose = [.. _disposables];
            _disposables.Clear();
            _instances.Clear();
        }

        List<Exception>? exceptions = null;
        for (var i = toDispose.Count - 1; i >= 0; i--)
        {
            try
            {
                toDispose[i].Dispose();
            }
            catch (Exception ex)
            {
                (exceptions ??= []).Add(ex);
            }
        }

        if (exceptions is { Count: 1 })
            throw exceptions[0];
        if (exceptions is { Count: > 1 })
            throw new AggregateException(exceptions);
    }

    private T GetLocked<T>() where T : notnull
    {
        if (_instances.TryGetValue(typeof(T), out var existing))
            return (T)existing;

        if (!Factories.TryGetValue(typeof(T), out var factory))
            throw new InvalidOperationException($"Service '{typeof(T).FullName}' is not registered.");

        var created = factory(this);
        _instances[typeof(T)] = created;
        return (T)created;
    }

    private T TrackDisposable<T>(T instance) where T : IDisposable
    {
        _disposables.Add(instance);
        return instance;
    }
}
