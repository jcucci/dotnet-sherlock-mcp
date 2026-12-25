using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.FrameworkPatterns;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;
using System.Text.Json;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class FrameworkPatternTools
{
    private sealed record ScanRequest(
        string ToolName,
        string Kind,
        string? AssemblyPath,
        string? AssemblyHandle,
        string[]? AdditionalAssemblies,
        int? MaxItems,
        int? Skip,
        string? ContinuationToken,
        string Projection,
        bool NoCache,
        object Filters);

    [McpServerTool(Title = "Find Endpoints", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Finds ASP.NET Core MVC/API controller routes and minimal-API Map* calls from IL across assemblies (dynamic routes report null). projection=full adds assemblyPath, handlerType, handlerMethod, and registeredIn.")]
    public static CallToolResult FindEndpoints(
        IFrameworkPatternService patterns,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description("Route substring filter (case-insensitive)")] string? routeContains = null,
        [Description("HTTP method filter (e.g. GET)")] string? httpMethod = null,
        [Description("Include non-public controllers (minimal APIs always scanned)")] bool includeNonPublic = false,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        Run(
            middleware, runtimeOptions, handles,
            new ScanRequest("find_endpoints", "frameworkpatterns.endpoints", assemblyPath, assemblyHandle, additionalAssemblies,
                maxItems, skip, continuationToken, projection, noCache, new { routeContains, httpMethod, includeNonPublic }),
            paths => patterns.FindEndpoints(paths, new EndpointFilter(routeContains, httpMethod), Options(includeNonPublic), ProgressAdapter.ForPhase(progress), cancellationToken),
            h => new { kind = h.Kind, httpMethods = h.HttpMethods, route = h.RouteTemplate, handler = Handler(h) },
            h => new
            {
                kind = h.Kind,
                httpMethods = h.HttpMethods,
                route = h.RouteTemplate,
                handler = Handler(h),
                assemblyPath = h.AssemblyPath,
                handlerType = h.HandlerTypeFullName,
                handlerMethod = h.HandlerMethod,
                registeredIn = h.RegisteredIn
            },
            h => (h.AssemblyPath, h.TypeMetadataName),
            "find endpoints");

    [McpServerTool(Title = "Find Service Registrations", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Finds Microsoft.Extensions.DependencyInjection registrations (Add*/TryAdd*/AddKeyed*/AddHostedService/ServiceDescriptor) by scanning IL across all methods in assemblies. Factory/instance registrations report implementation=null. projection=full adds method, kind, keyed, and tryAdd metadata.")]
    public static CallToolResult FindServiceRegistrations(
        IFrameworkPatternService patterns,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description("Service type filter (simple, full, or open-generic name)")] string? serviceType = null,
        [Description("Implementation type filter (simple or full name)")] string? implementationType = null,
        [Description("Lifetime filter: singleton, scoped, or transient")] string? lifetime = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        Run(
            middleware, runtimeOptions, handles,
            new ScanRequest("find_service_registrations", "frameworkpatterns.services", assemblyPath, assemblyHandle, additionalAssemblies,
                maxItems, skip, continuationToken, projection, noCache, new { serviceType, implementationType, lifetime, caseSensitive }),
            paths => patterns.FindServiceRegistrations(paths, new ServiceRegistrationFilter(serviceType, implementationType, lifetime),
                new ReverseLookupOptions(CaseSensitive: caseSensitive), ProgressAdapter.ForPhase(progress), cancellationToken),
            h => new { lifetime = h.Lifetime, service = h.ServiceTypeFullName, implementation = h.ImplementationTypeFullName, registeredIn = RegisteredIn(h) },
            h => new
            {
                lifetime = h.Lifetime,
                service = h.ServiceTypeFullName,
                implementation = h.ImplementationTypeFullName,
                registeredIn = RegisteredIn(h),
                assemblyPath = h.AssemblyPath,
                registrationMethod = h.RegistrationMethod,
                registrationKind = h.RegistrationKind,
                isTryAdd = h.IsTryAdd,
                isKeyed = h.IsKeyed
            },
            h => (h.AssemblyPath, h.TypeMetadataName),
            "find service registrations");

    [McpServerTool(Title = "Find EF Entities", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Finds EF Core DbSet properties on DbContext subclasses across assemblies (excludes OnModelCreating-only entities). projection=full adds assemblyPath.")]
    public static CallToolResult FindEfEntities(
        IFrameworkPatternService patterns,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description("DbContext type filter (simple or full name)")] string? contextType = null,
        [Description("Entity type filter (simple or full name)")] string? entityType = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.IncludeNonPublicTypesAndMembers)] bool includeNonPublic = false,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        Run(
            middleware, runtimeOptions, handles,
            new ScanRequest("find_ef_entities", "frameworkpatterns.efentities", assemblyPath, assemblyHandle, additionalAssemblies,
                maxItems, skip, continuationToken, projection, noCache, new { contextType, entityType, caseSensitive, includeNonPublic }),
            paths => patterns.FindEfEntities(paths, new EfEntityFilter(contextType, entityType),
                new ReverseLookupOptions(CaseSensitive: caseSensitive, IncludeNonPublic: includeNonPublic), ProgressAdapter.ForPhase(progress), cancellationToken),
            h => new { context = h.ContextTypeFullName, property = h.PropertyName, entity = h.EntityTypeFullName },
            h => new { context = h.ContextTypeFullName, property = h.PropertyName, entity = h.EntityTypeFullName, assemblyPath = h.AssemblyPath },
            h => (h.AssemblyPath, h.TypeMetadataName),
            "find EF entities");

    [McpServerTool(Title = "Find Handlers", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Finds MediatR/Mediator request, command, query, notification, stream handlers, and pipeline behaviors across assemblies. projection=full adds assemblyPath and interface.")]
    public static CallToolResult FindHandlers(
        IFrameworkPatternService patterns,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description(ParameterDescriptions.AssemblyPath)] string? assemblyPath = null,
        [Description(ParameterDescriptions.AssemblyHandle)] string? assemblyHandle = null,
        [Description(ParameterDescriptions.AdditionalSearchAssemblies)] string[]? additionalAssemblies = null,
        [Description("Request/notification type filter (simple or full name)")] string? messageType = null,
        [Description("Handler kind: request|command|query|notification|stream|behavior")] string? kind = null,
        [Description(ParameterDescriptions.CaseSensitive)] bool caseSensitive = false,
        [Description(ParameterDescriptions.IncludeNonPublicTypes)] bool includeNonPublic = false,
        [Description(ParameterDescriptions.MaxItems)] int? maxItems = null,
        [Description(ParameterDescriptions.Skip)] int? skip = null,
        [Description(ParameterDescriptions.ContinuationToken)] string? continuationToken = null,
        [Description(ParameterDescriptions.Projection)] string projection = "summary",
        [Description(ParameterDescriptions.NoCache)] bool noCache = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        Run(
            middleware, runtimeOptions, handles,
            new ScanRequest("find_handlers", "frameworkpatterns.handlers", assemblyPath, assemblyHandle, additionalAssemblies,
                maxItems, skip, continuationToken, projection, noCache, new { messageType, kind, caseSensitive, includeNonPublic }),
            paths => patterns.FindHandlers(paths, new HandlerFilter(messageType, kind),
                new ReverseLookupOptions(CaseSensitive: caseSensitive, IncludeNonPublic: includeNonPublic), ProgressAdapter.ForPhase(progress), cancellationToken),
            h => new { kind = h.Kind, handler = h.HandlerTypeFullName, message = h.MessageTypeFullName, response = h.ResponseTypeFullName },
            h => new
            {
                kind = h.Kind,
                handler = h.HandlerTypeFullName,
                message = h.MessageTypeFullName,
                response = h.ResponseTypeFullName,
                assemblyPath = h.AssemblyPath,
                @interface = h.InterfaceFullName
            },
            h => (h.AssemblyPath, h.TypeMetadataName),
            "find handlers");

    private static ReverseLookupOptions Options(bool includeNonPublic) => new(IncludeNonPublic: includeNonPublic);

    private static string? Handler(EndpointHit hit) =>
        hit.HandlerTypeFullName is null ? null : $"{hit.HandlerTypeFullName}.{hit.HandlerMethod}";

    private static string RegisteredIn(ServiceRegistrationHit hit) => $"{hit.RegisteringTypeFullName}.{hit.RegisteringMethod}";

    private static CallToolResult Run<THit>(
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        ScanRequest request,
        Func<string[], THit[]> scan,
        Func<THit, object> summary,
        Func<THit, object> full,
        Func<THit, (string AssemblyPath, string? TypeName)> link,
        string operation)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, request.AssemblyPath, request.AssemblyHandle, request.AdditionalAssemblies);
            if (target.Error != null) return ToolResponse.Result(target.Error);
            var scope = AssemblyScope.BuildAndValidate(target.Path, target.AdditionalAssemblies);
            if (scope.Error != null) return ToolResponse.Result(scope.Error);

            var projection = (request.Projection ?? "summary").Trim().ToLowerInvariant();
            if (projection != "summary" && projection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            var scopeKey = CacheKeyHelper.AssemblyScopeStamp(scope.Paths);
            var filtersKey = JsonSerializer.Serialize(request.Filters, JsonHelpers.DefaultOptions);
            var saltSeed = CacheKeyHelper.Build($"{request.Kind}.salt", scopeKey, filtersKey);
            if (!PageRequest.TryCreate(
                runtimeOptions, request.ToolName, saltSeed, request.MaxItems, request.ContinuationToken,
                out var paging, out var pagingError, skip: request.Skip))
                return ToolResponse.Result(pagingError!);

            var scanCacheKey = CacheKeyHelper.Build($"{request.Kind}.scan", scopeKey, filtersKey);
            var cacheKey = CacheKeyHelper.Build(request.Kind, scopeKey, filtersKey, paging.PageSize, paging.Offset, projection);

            return middleware.Execute(cacheKey, () =>
            {
                var allHits = middleware.GetOrCreate(scanCacheKey, () => scan(scope.Paths), request.NoCache);
                var page = allHits.Skip(paging.Offset).Take(paging.PageSize).ToArray();
                var nextToken = paging.NextToken(page.Length, allHits.Length);
                var results = page.Select(projection == "summary" ? summary : full).ToArray();

                var serializedResults = RawJson.Serialize(results);
                var result = new
                {
                    filters = request.Filters,
                    scope = scope.Paths,
                    projection,
                    total = allHits.Length,
                    count = page.Length,
                    nextToken,
                    pagination = PaginationMetadata.Create(allHits.Length, page.Length, nextToken, serializedResults.CharCount),
                    results = serializedResults
                };

                var envelope = JsonHelpers.Envelope(request.Kind, result);
                var links = ResourceUris.TypeLinks(page.Select(link).Where(l => l.TypeName is not null).Select(l => (l.AssemblyPath, l.TypeName!)));
                if (ResponseSizeHelper.ValidateEnvelopeSize(envelope, links, request.ToolName) is { } sizeError)
                    return sizeError;

                return new ToolResponse(envelope, links);
            }, request.NoCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, operation));
        }
    }
}
