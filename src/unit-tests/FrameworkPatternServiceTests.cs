using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.FrameworkPatterns;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Tests.FrameworkPatternFixtures;

namespace Sherlock.MCP.Tests;

public class FrameworkPatternServiceTests
{
    private const string FixtureNamespace = "Sherlock.MCP.Tests.FrameworkPatternFixtures";

    private readonly IFrameworkPatternService _svc = new FrameworkPatternService();
    private readonly string[] _paths = [Assembly.GetExecutingAssembly().Location];
    private readonly ReverseLookupOptions _options = new();

    [Fact]
    public void FindEndpoints_ReadsControllerAttributeRoutes()
    {
        var hits = Endpoints().Where(h => h.Kind == "controller").ToArray();

        Assert.Contains(hits, h => h.HandlerMethod == "List" && h.RouteTemplate == "api/Orders" && h.HttpMethods.SequenceEqual(["GET"]));
        Assert.Contains(hits, h => h.HandlerMethod == "Get" && h.RouteTemplate == "api/Orders/{id}");
        Assert.Contains(hits, h => h.HandlerMethod == "CreateAsync" && h.RouteTemplate == "api/Orders" && h.HttpMethods.SequenceEqual(["POST"]));
        Assert.Contains(hits, h => h.HandlerMethod == "Health" && h.RouteTemplate == "/health");
        Assert.DoesNotContain(hits, h => h.HandlerMethod == "Helper");
        Assert.DoesNotContain(hits, h => h.HandlerTypeFullName == typeof(PlainService).FullName);
    }

    [Fact]
    public void FindEndpoints_ControllerEdgeCases_PocoInheritedAttributesAreaActionNameAndDispose()
    {
        var hits = Endpoints().Where(h => h.Kind == "controller").ToArray();

        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(PocoHealthController).FullName &&
                                   h.HandlerMethod == "Ping" && h.RouteTemplate == "/poco-health" && h.HttpMethods.SequenceEqual(["GET"]));

        Assert.DoesNotContain(hits, h => h.HandlerTypeFullName == typeof(InheritedNonController).FullName);

        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(AdminUsersController).FullName &&
                                   h.HandlerMethod == "FetchAllAsync" && h.RouteTemplate == "/Admin/AdminUsers/list" && h.HttpMethods.SequenceEqual(["GET"]));

        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(AdminUsersController).FullName &&
                                   h.HandlerMethod == "Details" && h.RouteTemplate == "/Admin/AdminUsers/Details/details" && h.HttpMethods.SequenceEqual(["GET"]));
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(AdminUsersController).FullName &&
                                   h.HandlerMethod == "Details" && h.RouteTemplate == "/Admin/AdminUsers/Details/legacy-details" && h.HttpMethods.Length == 0);

        Assert.DoesNotContain(hits, h => h.HandlerTypeFullName == typeof(AdminUsersController).FullName && h.HandlerMethod == "HiddenHelper");
        Assert.DoesNotContain(hits, h => h.HandlerTypeFullName == typeof(AdminUsersController).FullName && h.HandlerMethod == "Dispose");

        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(PocoMixedcontroller).FullName &&
                                   h.HandlerMethod == "Status" && h.RouteTemplate == "api/PocoMixed");
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(DerivedExtensionController).FullName &&
                                   h.HandlerMethod == "PingExtension" && h.RouteTemplate == "ext/DerivedExtension/ping");
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(DerivedNewSlotController).FullName &&
                                   h.HandlerMethod == "HiddenHelper" && h.RouteTemplate == "newslot/DerivedNewSlot");
    }

    [Fact]
    public void FindEndpoints_ReadsMinimalApiRoutesAndHandlers()
    {
        var hits = Endpoints().Where(h => h.Kind.StartsWith("minimalApi", StringComparison.Ordinal)).ToArray();
        var registeredIn = $"{typeof(EndpointMappings).FullName}.Map";

        Assert.Contains(hits, h => h.RouteTemplate == "/widgets" && h.HttpMethods.SequenceEqual(["GET"]) &&
                                   h.HandlerTypeFullName == typeof(EndpointMappings).FullName && h.HandlerMethod == "Map (lambda)" &&
                                   h.RegisteredIn == registeredIn);
        Assert.Contains(hits, h => h.RouteTemplate == "/widgets" && h.HttpMethods.SequenceEqual(["POST"]) &&
                                   h.HandlerTypeFullName == typeof(WidgetHandlers).FullName && h.HandlerMethod == "Create");
        Assert.Contains(hits, h => h.RouteTemplate == "/widgets/{id}" && h.HttpMethods.SequenceEqual(["PUT", "PATCH"]) &&
                                   h.HandlerMethod == "Update");
        Assert.Contains(hits, h => h.Kind == "minimalApiGroup" && h.RouteTemplate == "/admin" &&
                                   h.HandlerTypeFullName == null && h.HandlerMethod == null);
        Assert.DoesNotContain(hits, h => h.RouteTemplate == "ListWidgets");
    }

    [Fact]
    public void FindEndpoints_MinimalApiEdgeCases_RouteIsolationMapGroupLocalFunctionAsyncAndExternalHandler()
    {
        var hits = Endpoints().Where(h => h.Kind.StartsWith("minimalApi", StringComparison.Ordinal)).ToArray();

        Assert.Contains(hits, h => h.RouteTemplate == "/after-string" && h.HttpMethods.SequenceEqual(["GET"]) && h.HandlerMethod == "Create");
        Assert.Contains(hits, h => h.RouteTemplate == "/methods-after-string" && h.HttpMethods.SequenceEqual(["PUT", "PATCH"]) && h.HandlerMethod == "Update");
        Assert.Contains(hits, h => h.RouteTemplate == "/methods-var-verbs" && h.HttpMethods.Length == 0 && h.HandlerMethod == "Update");
        Assert.Contains(hits, h => h.RouteTemplate == null && h.HttpMethods.Length == 0 &&
                                   h.RegisteredIn == $"{typeof(EndpointMappings).FullName}.MapEdgeCases" && h.HandlerMethod == "Create");
        Assert.DoesNotContain(hits, h => h.RouteTemplate is "not-a-route" or "also-not-a-route" or "noise" or "fallback-noise");

        var cleanGroup = Assert.Single(hits, h => h.RouteTemplate == "/clean-group");
        Assert.Equal("minimalApiGroup", cleanGroup.Kind);
        Assert.Null(cleanGroup.HandlerTypeFullName);
        Assert.Null(cleanGroup.HandlerMethod);

        Assert.Contains(hits, h => h.RouteTemplate == "/local-fn" &&
                                   h.HandlerTypeFullName == typeof(EndpointMappings).FullName &&
                                   h.HandlerMethod == "MapEdgeCases.GetUsers");

        Assert.Contains(hits, h => h.RouteTemplate == "/from-async-method" &&
                                   h.RegisteredIn == $"{typeof(EndpointMappings).FullName}.MapAsync");
        Assert.Contains(hits, h => h.RouteTemplate == "/from-async-lambda" &&
                                   h.RegisteredIn == $"{typeof(EndpointMappings).FullName}.MapAsync (lambda)");

        Assert.Contains(hits, h => h.RouteTemplate == "/in-catch" &&
                                   h.HandlerTypeFullName == typeof(EndpointMappings).FullName &&
                                   h.HandlerMethod == "MapInCatch (lambda)");

        var external = Assert.Single(hits, h => h.RouteTemplate == "/external-handler");
        Assert.Equal("System.Environment", external.HandlerTypeFullName);
        Assert.Equal("Exit", external.HandlerMethod);
        Assert.Equal(typeof(EndpointMappings).FullName, external.TypeMetadataName);
    }

    [Fact]
    public void FindEndpoints_FiltersByRouteAndVerb_ExcludesMinimalApiGroups()
    {
        var hits = _svc.FindEndpoints(_paths, new EndpointFilter(RouteContains: "widgets", HttpMethod: "post"), _options);

        var hit = Assert.Single(hits);
        Assert.Equal("Create", hit.HandlerMethod);

        var groupWithVerbFilter = _svc.FindEndpoints(_paths, new EndpointFilter(RouteContains: "/admin", HttpMethod: "GET"), _options);
        Assert.DoesNotContain(groupWithVerbFilter, h => h.Kind == "minimalApiGroup");
    }

    [Fact]
    public void FindServiceRegistrations_ReadsGenericTypeofFactoryAndKeyedRegistrations()
    {
        var hits = _svc.FindServiceRegistrations(_paths, new ServiceRegistrationFilter(), _options)
            .Where(h => h.RegisteringTypeFullName == typeof(WidgetServiceRegistrations).FullName && h.RegisteringMethod == "AddWidgets")
            .ToArray();

        Assert.Contains(hits, h => h.RegistrationMethod == "AddScoped" && h.Lifetime == "scoped" && !h.IsKeyed &&
                                   h.ServiceTypeFullName == typeof(IWidgetRepository).FullName &&
                                   h.ImplementationTypeFullName == typeof(WidgetRepository).FullName &&
                                   h.RegistrationKind == "type");
        Assert.Contains(hits, h => h.RegistrationMethod == "TryAddSingleton" && h.IsTryAdd &&
                                   h.ServiceTypeFullName == typeof(IClock).FullName &&
                                   h.ImplementationTypeFullName == typeof(SystemClock).FullName);
        Assert.Contains(hits, h => h.RegistrationMethod == "AddTransient" && h.Lifetime == "transient" &&
                                   h.ServiceTypeFullName == typeof(IAuditSink).FullName &&
                                   h.ImplementationTypeFullName == typeof(AuditSink).FullName);
        Assert.Contains(hits, h => h.RegistrationMethod == "AddSingleton" && h.RegistrationKind == "factory" &&
                                   h.ServiceTypeFullName == typeof(WidgetOptions).FullName && h.ImplementationTypeFullName == null);
        Assert.Contains(hits, h => h.RegistrationMethod == "AddKeyedScoped" && h.IsKeyed && h.RegistrationKind == "type" &&
                                   h.ImplementationTypeFullName == typeof(WidgetRepository).FullName);
    }

    [Fact]
    public void FindServiceRegistrations_EdgeCases_HostedFactoryGenericNamesKeyedTypeofDescriptorsAndCustomExtensions()
    {
        var all = _svc.FindServiceRegistrations(_paths, new ServiceRegistrationFilter(), _options)
            .Where(h => h.RegisteringTypeFullName == typeof(WidgetServiceRegistrations).FullName)
            .ToArray();

        var edge = all.Where(h => h.RegisteringMethod == "AddEdgeCaseServices").ToArray();

        // AddHostedService<T>() and AddHostedService<T>(factory) both preserve THostedService
        Assert.Contains(edge, h => h.RegistrationMethod == "AddHostedService" && h.RegistrationKind == "type" &&
                                   h.ServiceTypeFullName == "Microsoft.Extensions.Hosting.IHostedService" &&
                                   h.ImplementationTypeFullName == typeof(SampleHostedWorker).FullName);
        Assert.Contains(edge, h => h.RegistrationMethod == "AddHostedService" && h.RegistrationKind == "factory" &&
                                   h.ServiceTypeFullName == "Microsoft.Extensions.Hosting.IHostedService" &&
                                   h.ImplementationTypeFullName == typeof(SampleHostedWorker).FullName);

        // Keyed typeof(Service), typeof(Key), typeof(Impl) and instance with ctor typeof(Arg)
        Assert.Contains(edge, h => h.RegistrationMethod == "AddKeyedSingleton" && h.IsKeyed && h.RegistrationKind == "type" &&
                                   h.ServiceTypeFullName == typeof(IWidgetRepository).FullName &&
                                   h.ImplementationTypeFullName == typeof(WidgetRepository).FullName);
        Assert.Contains(edge, h => h.RegistrationMethod == "AddKeyedSingleton" && h.IsKeyed && h.RegistrationKind == "instance" &&
                                   h.ServiceTypeFullName == typeof(IClock).FullName &&
                                   h.ImplementationTypeFullName == null);
        Assert.Contains(edge, h => h.RegistrationMethod == "AddSingleton" && !h.IsKeyed && h.RegistrationKind == "instance" &&
                                   h.ServiceTypeFullName == typeof(IAuditSink).FullName &&
                                   h.ImplementationTypeFullName == null);
        Assert.DoesNotContain(edge, h => h.ServiceTypeFullName == typeof(WidgetKey).FullName || h.ImplementationTypeFullName == typeof(WidgetKey).FullName);

        // new ServiceDescriptor(...)
        Assert.Contains(edge, h => h.RegistrationMethod == "ServiceDescriptor" && h.Lifetime == "scoped" && !h.IsKeyed && !h.IsTryAdd &&
                                   h.ServiceTypeFullName == typeof(IClock).FullName && h.ImplementationTypeFullName == typeof(SystemClock).FullName);
        Assert.Contains(edge, h => h.RegistrationMethod == "ServiceDescriptor" && h.Lifetime == "transient" && h.IsKeyed && !h.IsTryAdd &&
                                   h.ServiceTypeFullName == typeof(IWidgetRepository).FullName && h.ImplementationTypeFullName == typeof(WidgetRepository).FullName);
        Assert.Contains(edge, h => h.RegistrationMethod == "ServiceDescriptor" && h.Lifetime == "singleton" && !h.IsKeyed && h.RegistrationKind == "instance" &&
                                   h.ServiceTypeFullName == typeof(WidgetOptions).FullName && h.ImplementationTypeFullName == null);
        Assert.Contains(edge, h => h.RegistrationMethod == "ServiceDescriptor" && h.Lifetime == "singleton" && h.IsKeyed && h.RegistrationKind == "instance" &&
                                   h.ServiceTypeFullName == typeof(WidgetOptions).FullName && h.ImplementationTypeFullName == null);

        // TryAddEnumerable(new ServiceDescriptor / ServiceDescriptor.* / collection expression)
        Assert.Contains(edge, h => h.RegistrationMethod == "TryAddEnumerable" && h.IsTryAdd && h.Lifetime == "singleton" &&
                                   h.ServiceTypeFullName == typeof(IAuditSink).FullName && h.ImplementationTypeFullName == typeof(AuditSink).FullName);
        Assert.Contains(edge, h => h.RegistrationMethod == "TryAddEnumerable" && h.IsTryAdd && h.Lifetime == "scoped" &&
                                   h.ServiceTypeFullName == typeof(IWidgetRepository).FullName && h.ImplementationTypeFullName == typeof(WidgetRepository).FullName);
        Assert.Contains(edge, h => h.RegistrationMethod == "TryAddEnumerable" && h.IsTryAdd && h.Lifetime == "transient" &&
                                   h.ServiceTypeFullName == typeof(IClock).FullName && h.ImplementationTypeFullName == typeof(SystemClock).FullName);

        // ServiceDescriptor.Describe / DescribeKeyed
        Assert.Contains(edge, h => h.RegistrationMethod == "ServiceDescriptor.Describe" && h.Lifetime == "scoped" && !h.IsKeyed &&
                                   h.ServiceTypeFullName == typeof(IAuditSink).FullName && h.ImplementationTypeFullName == typeof(AuditSink).FullName);
        Assert.Contains(edge, h => h.RegistrationMethod == "ServiceDescriptor.DescribeKeyed" && h.Lifetime == "transient" && h.IsKeyed &&
                                   h.ServiceTypeFullName == typeof(IAuditSink).FullName && h.ImplementationTypeFullName == typeof(AuditSink).FullName);

        // Custom user extension method in Microsoft.Extensions.DependencyInjection is ignored
        Assert.DoesNotContain(edge, h => h.RegistrationMethod == "AddSingleton" && h.ServiceTypeFullName == typeof(WidgetOptions).FullName);

        // Generic helper methods preserve generic parameter names instead of !!0 / !0
        var pair = Assert.Single(all, h => h.RegisteringMethod == "AddGenericPair");
        Assert.Equal("TService", pair.ServiceTypeFullName);
        Assert.Equal("TImpl", pair.ImplementationTypeFullName);

        var repo = Assert.Single(all, h => h.RegisteringMethod == "AddGenericRepo");
        Assert.Equal($"{FixtureNamespace}.IGenericRepo<TEntity>", repo.ServiceTypeFullName);
        Assert.Equal($"{FixtureNamespace}.GenericRepo<TEntity>", repo.ImplementationTypeFullName);
    }

    [Fact]
    public void FindServiceRegistrations_FiltersByServiceTypeAndLifetime()
    {
        var hits = _svc.FindServiceRegistrations(_paths, new ServiceRegistrationFilter(ServiceType: "IWidgetRepository", Lifetime: "Scoped"), _options);

        Assert.Equal(2, hits.Count(h => h.RegisteringTypeFullName == typeof(WidgetServiceRegistrations).FullName && h.RegisteringMethod == "AddWidgets"));
        Assert.All(hits, h => Assert.Equal("scoped", h.Lifetime));
    }

    [Fact]
    public void FindEfEntities_ListsDbSetsIncludingInherited_RespectsIncludeNonPublic_AndAvoidsShadowDuplicates()
    {
        var publicHits = _svc.FindEfEntities(_paths, new EfEntityFilter(), _options);

        Assert.Contains(publicHits, h => h.ContextTypeFullName == typeof(ShopContext).FullName && h.PropertyName == "Widgets" &&
                                         h.EntityTypeFullName == typeof(Widget).FullName);
        Assert.Contains(publicHits, h => h.ContextTypeFullName == typeof(ArchiveContext).FullName && h.PropertyName == "Gadgets");
        Assert.DoesNotContain(publicHits, h => h.PropertyName == "Name");
        Assert.DoesNotContain(publicHits, h => h.PropertyName == "Audits");

        // Shadowed DbSet<SpecialWidget> Widgets on ShadowingContext must appear once (not duplicated with ShopContext.Widgets)
        var shadowed = Assert.Single(publicHits, h => h.ContextTypeFullName == typeof(ShadowingContext).FullName && h.PropertyName == "Widgets");
        Assert.Equal(typeof(SpecialWidget).FullName, shadowed.EntityTypeFullName);

        var nonPublicHits = _svc.FindEfEntities(_paths, new EfEntityFilter(), new ReverseLookupOptions(IncludeNonPublic: true));
        Assert.Contains(nonPublicHits, h => h.ContextTypeFullName == typeof(ShopContext).FullName && h.PropertyName == "Audits" &&
                                            h.EntityTypeFullName == typeof(AuditRecord).FullName);
        Assert.Contains(nonPublicHits, h => h.ContextTypeFullName == typeof(ArchiveContext).FullName && h.PropertyName == "Audits");
    }

    [Fact]
    public void FindEfEntities_FiltersByContextAndEntity()
    {
        var hits = _svc.FindEfEntities(_paths, new EfEntityFilter(ContextType: "ShopContext", EntityType: "Gadget"), _options);

        var hit = Assert.Single(hits);
        Assert.Equal(typeof(ShopContext).FullName, hit.ContextTypeFullName);
    }

    [Fact]
    public void FindHandlers_ReportsMediatRAndMediatorInterfacesIncludingStructHandlers()
    {
        var hits = _svc.FindHandlers(_paths, new HandlerFilter(), _options);

        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(GetWidgetHandler).FullName && h.Kind == "request" &&
                                   h.MessageTypeFullName == typeof(GetWidget).FullName && h.ResponseTypeFullName == typeof(Widget).FullName);
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(WidgetCreatedHandler).FullName && h.Kind == "notification" &&
                                   h.ResponseTypeFullName == null);
        Assert.DoesNotContain(hits, h => h.HandlerTypeFullName == typeof(AbstractWidgetHandler).FullName);

        // Mediator interfaces + struct handler
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(CreateWidgetStructHandler).FullName && h.Kind == "command" &&
                                   h.MessageTypeFullName == typeof(CreateWidget).FullName && h.ResponseTypeFullName == null);
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(CreateWidgetWithIdHandler).FullName && h.Kind == "command" &&
                                   h.MessageTypeFullName == typeof(CreateWidgetWithId).FullName && h.ResponseTypeFullName == "System.Int32");
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(FindWidgetHandler).FullName && h.Kind == "query" &&
                                   h.MessageTypeFullName == typeof(FindWidget).FullName && h.ResponseTypeFullName == typeof(Widget).FullName);
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(StreamWidgetsHandler).FullName && h.Kind == "stream" &&
                                   h.MessageTypeFullName == typeof(StreamWidgets).FullName && h.ResponseTypeFullName == typeof(Widget).FullName);
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(StreamWidgetQueryHandler).FullName && h.Kind == "stream" &&
                                   h.MessageTypeFullName == typeof(StreamWidgetQuery).FullName && h.ResponseTypeFullName == typeof(Widget).FullName);
        Assert.Contains(hits, h => h.HandlerTypeFullName == typeof(StreamWidgetPipeline).FullName && h.Kind == "behavior" &&
                                   h.MessageTypeFullName == typeof(StreamWidgetQuery).FullName && h.ResponseTypeFullName == typeof(Widget).FullName);
    }

    [Fact]
    public void FindHandlers_FiltersByMessageAndKind()
    {
        Assert.Single(_svc.FindHandlers(_paths, new HandlerFilter(MessageType: "WidgetCreated"), _options));
        Assert.Empty(_svc.FindHandlers(_paths, new HandlerFilter(MessageType: "WidgetCreated", Kind: "request"), _options));
        Assert.Single(_svc.FindHandlers(_paths, new HandlerFilter(MessageType: "CreateWidget", Kind: "command"), _options));
    }

    [Fact]
    public void FindEfEntitiesAndHandlers_SkipUnresolvableMemberWithoutAbortingScan()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sherlock-fp-unresolvable-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var depPath = EmitAssembly(tempDir, "MissingDep", """
                namespace MissingDep
                {
                    public class GhostEntity { }
                    public class GhostRequest { }
                }
                """, []);

            var mainPath = EmitAssembly(tempDir, "MainWithMissingDep", """
                namespace Microsoft.EntityFrameworkCore
                {
                    public class DbContext { }
                    public class DbSet<TEntity> where TEntity : class { }
                }
                namespace MediatR
                {
                    public interface IRequestHandler<in TRequest> { }
                }
                namespace App
                {
                    using MediatR;
                    using Microsoft.EntityFrameworkCore;
                    using MissingDep;

                    public class RealEntity { }
                    public class RealRequest { }

                    public class MixedContext : DbContext
                    {
                        public DbSet<GhostEntity> Ghosts { get; set; } = new();
                        public DbSet<RealEntity> Reals { get; set; } = new();
                    }

                    public class GhostHandler : IRequestHandler<GhostRequest>
                    {
                    }

                    public class GoodHandler : IRequestHandler<RealRequest>
                    {
                    }
                }
                """, [MetadataReference.CreateFromFile(depPath)]);

            File.Delete(depPath);

            var entities = _svc.FindEfEntities([mainPath], new EfEntityFilter(), _options);
            var entity = Assert.Single(entities);
            Assert.Equal("Reals", entity.PropertyName);
            Assert.Equal("App.RealEntity", entity.EntityTypeFullName);

            var handlers = _svc.FindHandlers([mainPath], new HandlerFilter(), _options);
            var handler = Assert.Single(handlers);
            Assert.Equal("App.GoodHandler", handler.HandlerTypeFullName);
            Assert.Equal("App.RealRequest", handler.MessageTypeFullName);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PreFilters_SkipAssembliesWithoutFrameworkTypeReferences()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sherlock-fp-prefilter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var plainPath = EmitAssembly(tempDir, "PlainLibrary", """
                namespace PlainLib
                {
                    public class HelperController
                    {
                        public string Run() => "not-mvc";
                    }
                }
                """, []);

            using var provider = new SharedInspectionContextProvider(new RuntimeOptions());
            using var metadata = provider.AcquireMetadata(plainPath);

            Assert.False(MinimalApiDetector.MayContainEndpoints(metadata.Reader));
            Assert.False(ServiceRegistrationDetector.MayContainRegistrations(metadata.Reader));
            Assert.False(ControllerEndpointReader.ReferencesMvc(metadata.Reader));

            Assert.Empty(_svc.FindEndpoints([plainPath], new EndpointFilter(), _options));
            Assert.Empty(_svc.FindServiceRegistrations([plainPath], new ServiceRegistrationFilter(), _options));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MatchesMetadataName_HandlesNestedGenericsAndShortClosedGenerics()
    {
        Assert.False(FrameworkPatternService.MatchesMetadataName("MyNs.Outer<System.String>+Inner", "Outer", caseSensitive: false));
        Assert.True(FrameworkPatternService.MatchesMetadataName("MyNs.Outer<System.String>+Inner", "Inner", caseSensitive: false));
        Assert.True(FrameworkPatternService.MatchesMetadataName("MyNs.Outer<System.String>+Inner", "Outer+Inner", caseSensitive: false));
        Assert.True(FrameworkPatternService.MatchesMetadataName("MyNs.Outer<System.String>+Inner", "Outer<string>+Inner", caseSensitive: false));
        Assert.True(FrameworkPatternService.MatchesMetadataName("MyNs.IRepository<MyNs.Order>", "IRepository<Order>", caseSensitive: false));
        Assert.False(FrameworkPatternService.MatchesMetadataName("MyNs.IRepository<MyNs.Order>", "IRepository<Order, int>", caseSensitive: false));
    }

    [Fact]
    public void Scans_WithCancelledToken_Throw()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => _svc.FindEndpoints(_paths, new EndpointFilter(), _options, cancellationToken: cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => _svc.FindServiceRegistrations(_paths, new ServiceRegistrationFilter(), _options, cancellationToken: cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => _svc.FindEfEntities(_paths, new EfEntityFilter(), _options, cancellationToken: cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => _svc.FindHandlers(_paths, new HandlerFilter(), _options, cancellationToken: cts.Token));
    }

    [Fact]
    public void Scans_ReportProgressPerAssembly()
    {
        var reports = new List<ScanProgress>();
        _svc.FindHandlers(_paths, new HandlerFilter(), _options, new SynchronousProgress(reports.Add));

        var last = Assert.Single(reports);
        Assert.Equal(1, last.Completed);
        Assert.Equal(1, last.Total);
    }

    [Theory]
    [InlineData("<Map>b__0_0", "Map (lambda)")]
    [InlineData("<<Main>$>b__0_0", "<Main>$ (lambda)")]
    [InlineData("<Run>g__Local|0_1", "Run.Local")]
    [InlineData("<MapEndpoints>g__GetUsers|0_0", "MapEndpoints.GetUsers")]
    [InlineData("<<Main>$>g__GetUsers|0_0", "<Main>$.GetUsers")]
    [InlineData("<<MapEndpoints>g__GetUsers|0_0>b__0", "MapEndpoints.GetUsers (lambda)")]
    [InlineData("<Main>$", null)]
    [InlineData("Plain", null)]
    public void CompilerGeneratedMethodName_RecognisesLambdasAndLocalFunctions(string methodName, string? expected) =>
        Assert.Equal(expected, IlCallSiteWalker.CompilerGeneratedMethodName(methodName));

    [Theory]
    [InlineData("App.Program+<<Main>$>d__0", "MoveNext", "App.Program", "<Main>$")]
    [InlineData("App.Startup+<ConfigureAsync>d__3", "MoveNext", "App.Startup", "ConfigureAsync")]
    [InlineData("App.Startup+<>c", "<Configure>b__0_0", "App.Startup", "Configure (lambda)")]
    [InlineData("App.Program+<>c+<<Main>$>b__0_0>d", "MoveNext", "App.Program", "<Main>$ (lambda)")]
    [InlineData("App.Program+<>c+<<<Main>$>b__0_0>d", "MoveNext", "App.Program", "<Main>$ (lambda)")]
    [InlineData("App.Startup", "<MapEndpoints>g__GetUsers|0_0", "App.Startup", "MapEndpoints.GetUsers")]
    [InlineData("App.Startup", "Configure", "App.Startup", "Configure")]
    public void UserFacingCaller_MapsCompilerGeneratedCallers(string type, string method, string expectedType, string expectedMethod) =>
        Assert.Equal((expectedType, expectedMethod), IlCallSiteWalker.UserFacingCaller(type, method));

    private EndpointHit[] Endpoints() =>
        _svc.FindEndpoints(_paths, new EndpointFilter(), _options)
            .Where(h => (h.HandlerTypeFullName ?? h.RegisteredIn ?? "").StartsWith(FixtureNamespace, StringComparison.Ordinal) ||
                        (h.RegisteredIn ?? "").StartsWith(FixtureNamespace, StringComparison.Ordinal))
            .ToArray();

    private static string EmitAssembly(string directory, string name, string source, MetadataReference[] extraRefs)
    {
        var path = Path.Combine(directory, $"{name}.dll");
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            [.. PdbFixtures.PlatformReferences(), .. extraRefs],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var stream = File.Create(path);
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return path;
    }

    private sealed class SynchronousProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }
}
