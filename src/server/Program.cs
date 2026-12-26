using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Server.Completions;
using Sherlock.MCP.Server.Shared;

// Handle version command before starting the application
if (args.Length > 0 && (args[0] == "--version" || args[0] == "-v"))
{
    var assembly = Assembly.GetExecutingAssembly();
    var version = assembly.GetName().Version?.ToString() ?? "Unknown";
    Console.WriteLine($"Sherlock MCP Server {version}");
    return 0;
}

if (!ToolProfile.TryResolve(args, Environment.GetEnvironmentVariable(ToolProfile.EnvironmentVariable), out var toolProfile, out var profileError))
{
    Console.Error.WriteLine(profileError);
    return 1;
}

// The tool set is narrowed by the active profile at startup. Under the full profile it never
// changes, so clients may cache tools/list for a long time and share it across authorization
// contexts. A restricted profile grows when load_tools adds a group, so its list is private to
// the session and refreshed through notifications/tools/list_changed.
var toolListTimeToLive = TimeSpan.FromHours(1);
var toolListCacheScope = toolProfile.IsRestricted ? CacheScope.Private : CacheScope.Public;

// ttlMs and cacheScope were introduced by the 2026-07-28 revision; earlier revisions reject them
// as unrecognized keys. The SDK only defaults these fields, it does not strip ones we set, so the
// version gate has to live here. Revisions are YYYY-MM-DD, so an ordinal compare is chronological.
static bool SupportsCachingHints<TParams>(RequestContext<TParams> request) =>
    (request.JsonRpcRequest.Context?.ProtocolVersion ?? request.Server.NegotiatedProtocolVersion) is { } version
    && string.CompareOrdinal(version, "2026-07-28") >= 0;

using var loggerFactory = new StderrLoggerFactory();
var toolGroupRegistry = new ToolGroupRegistry(toolProfile);
using var services = new SherlockServiceProvider(loggerFactory, toolGroupRegistry);

var serverOptions = new McpServerOptions
{
    ServerInstructions = ServerInstructions.Text,
    ToolCollection = ServerPrimitiveCatalog.CreateToolCollection(toolGroupRegistry, services),
    ResourceCollection = ServerPrimitiveCatalog.CreateResourceCollection(services),
    PromptCollection = ServerPrimitiveCatalog.CreatePromptCollection(services),
    Capabilities = new ServerCapabilities
    {
        Completions = new CompletionsCapability()
    }
};

serverOptions.Handlers.CompleteHandler = CompletionHandler.HandleAsync;

serverOptions.Filters.Request.CallToolFilters.Add(next => async (request, cancellationToken) =>
    StructuredOutput.Apply(
        ToolErrorFlag.Apply(await next(request, cancellationToken)),
        request.MatchedPrimitive as McpServerTool));

serverOptions.Filters.Request.ListToolsFilters.Add(next => async (request, cancellationToken) =>
{
    if (request.Params?.Cursor is null)
        ServerPrimitiveCatalog.MaterializeTools(serverOptions.ToolCollection, cancellationToken);

    var result = await next(request, cancellationToken);

    if (request.Params?.Cursor is null && result.NextCursor is null)
        result.Tools = [.. result.Tools.OrderBy(tool => tool.Name, StringComparer.Ordinal)];

    if (SupportsCachingHints(request))
    {
        result.TimeToLive = toolListTimeToLive;
        result.CacheScope = toolListCacheScope;
    }

    return result;
});

serverOptions.Filters.Request.ListResourceTemplatesFilters.Add(next => async (request, cancellationToken) =>
{
    var result = await next(request, cancellationToken);

    if (SupportsCachingHints(request))
    {
        result.TimeToLive = toolListTimeToLive;
        result.CacheScope = CacheScope.Public;
    }

    return result;
});

serverOptions.Filters.Request.ListPromptsFilters.Add(next => async (request, cancellationToken) =>
{
    var result = await next(request, cancellationToken);

    if (SupportsCachingHints(request))
    {
        result.TimeToLive = toolListTimeToLive;
        result.CacheScope = CacheScope.Public;
    }

    return result;
});

serverOptions.Filters.Request.ReadResourceFilters.Add(next => async (request, cancellationToken) =>
{
    var result = await next(request, cancellationToken);

    // Resource contents are derived from files on the caller's machine, so they are private
    // and only fresh for as long as the response cache would reuse the same payload.
    if (SupportsCachingHints(request))
    {
        var options = request.Services!.GetRequiredService<RuntimeOptions>();
        result.TimeToLive = TimeSpan.FromSeconds(Math.Max(1, options.CacheTtlSeconds));
        result.CacheScope = CacheScope.Private;
    }

    return result;
});

using var shutdownCts = new CancellationTokenSource();
ConsoleCancelEventHandler cancelHandler = (_, e) =>
{
    e.Cancel = true;
    shutdownCts.Cancel();
};
Console.CancelKeyPress += cancelHandler;

try
{
    using var sigterm = TryRegisterSigterm(shutdownCts);
    await using var transport = new StdioServerTransport(serverOptions, loggerFactory);
    await using var server = McpServer.Create(transport, serverOptions, loggerFactory, services);

    try
    {
        await server.RunAsync(shutdownCts.Token);
    }
    catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested)
    {
    }
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
}

return 0;

static PosixSignalRegistration? TryRegisterSigterm(CancellationTokenSource shutdownCts)
{
    try
    {
        return PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            shutdownCts.Cancel();
        });
    }
    catch (PlatformNotSupportedException)
    {
        return null;
    }
}
