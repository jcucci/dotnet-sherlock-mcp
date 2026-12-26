using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Completions;
using Sherlock.MCP.Server.Prompts;
using Sherlock.MCP.Server.Resources;
using Sherlock.MCP.Server.Shared;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Tests;

public class ServerPrimitiveCatalogTests
{
    private static readonly Assembly ServerAssembly = typeof(ConfigTools).Assembly;

    [Fact]
    public void ToolCatalog_MatchesAssemblyReflectionExactly()
    {
        var reflected = ServerAssembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(m => (WireName: ToolCatalog.ByMethodName[m.Name].ProtocolTool.Name, DeclaringType: m.DeclaringType!, MethodName: m.Name))
            .OrderBy(x => x.WireName, StringComparer.Ordinal)
            .ToArray();

        var cataloged = ServerPrimitiveCatalog.Tools
            .Select(d => (d.WireName, d.DeclaringType, d.MethodName))
            .OrderBy(x => x.WireName, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(cataloged.Length, cataloged.Select(x => x.WireName).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(reflected, cataloged);
    }

    [Fact]
    public void ResourceCatalog_MatchesAssemblyReflectionExactly()
    {
        var reflected = ServerAssembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerResourceTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<McpServerResourceAttribute>() is not null)
            .Select(m => (UriTemplate: McpServerResource.Create(m).ProtocolResourceTemplate.UriTemplate, DeclaringType: m.DeclaringType!, MethodName: m.Name))
            .OrderBy(x => x.UriTemplate, StringComparer.Ordinal)
            .ToArray();

        var cataloged = ServerPrimitiveCatalog.Resources
            .Select(d => (d.UriTemplate, d.DeclaringType, d.MethodName))
            .OrderBy(x => x.UriTemplate, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(reflected, cataloged);
    }

    [Fact]
    public void PromptCatalog_MatchesAssemblyReflectionExactly()
    {
        var reflected = ServerAssembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerPromptTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<McpServerPromptAttribute>() is not null)
            .Select(m => (Name: McpServerPrompt.Create(m).ProtocolPrompt.Name, DeclaringType: m.DeclaringType!, MethodName: m.Name))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .ToArray();

        var cataloged = ServerPrimitiveCatalog.Prompts
            .Select(d => (d.Name, d.DeclaringType, d.MethodName))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(reflected, cataloged);
    }

    [Fact]
    public void CreateToolCollection_Core_DefersNonCoreGroupsWithoutMaterializingTools()
    {
        using var loggerFactory = new StderrLoggerFactory(LogLevel.None);
        var registry = new ToolGroupRegistry(ToolProfile.Core);
        using var services = new SherlockServiceProvider(loggerFactory, registry);

        var tools = ServerPrimitiveCatalog.CreateToolCollection(registry, services);

        Assert.Equal(ToolProfile.CoreToolNames.Order(StringComparer.Ordinal), tools.PrimitiveNames.Order(StringComparer.Ordinal));
        Assert.All(tools, tool =>
        {
            var lazy = Assert.IsType<LazyMcpServerTool>(tool);
            Assert.False(lazy.IsMaterialized);
        });
        Assert.All(ToolGroups.All, group => Assert.False(registry.IsLoaded(group)));
    }

    [Fact]
    public void CreateToolCollection_Full_ExcludesLoadersWithoutMaterializingTools()
    {
        using var loggerFactory = new StderrLoggerFactory(LogLevel.None);
        var registry = new ToolGroupRegistry(ToolProfile.Full);
        using var services = new SherlockServiceProvider(loggerFactory, registry);

        var tools = ServerPrimitiveCatalog.CreateToolCollection(registry, services);

        Assert.Equal(ServerPrimitiveCatalog.Tools.Length - ToolProfile.LoaderToolNames.Length, tools.Count);
        Assert.DoesNotContain(ToolProfile.LoaderToolNames, tools.PrimitiveNames.Contains);
        Assert.All(tools, tool =>
        {
            var lazy = Assert.IsType<LazyMcpServerTool>(tool);
            Assert.False(lazy.IsMaterialized);
        });
        Assert.All(ToolGroups.All, group => Assert.True(registry.IsLoaded(group)));
    }

    [Fact]
    public void CreateResourceAndPromptCollections_DoNotMaterializeAtStartup()
    {
        using var loggerFactory = new StderrLoggerFactory(LogLevel.None);
        var registry = new ToolGroupRegistry(ToolProfile.Core);
        using var services = new SherlockServiceProvider(loggerFactory, registry);

        var resources = ServerPrimitiveCatalog.CreateResourceCollection(services);
        var prompts = ServerPrimitiveCatalog.CreatePromptCollection(services);

        Assert.Equal(3, resources.Count);
        Assert.All(resources, r => Assert.False(Assert.IsType<LazyMcpServerResource>(r).IsMaterialized));
        Assert.Equal(3, prompts.Count);
        Assert.All(prompts, p => Assert.False(Assert.IsType<LazyMcpServerPrompt>(p).IsMaterialized));

        Assert.True(resources.First().IsTemplated);
        Assert.Contains(prompts.Select(p => p.ProtocolPrompt.Name), name => name == PromptNames.ExplainType);
    }

    [Fact]
    public void DeferredGroupLoad_CreatesOnlyRequestedGroupToolsAndFiresOneChangeEvent()
    {
        using var loggerFactory = new StderrLoggerFactory(LogLevel.None);
        var registry = new ToolGroupRegistry(ToolProfile.Core);
        using var services = new SherlockServiceProvider(loggerFactory, registry);
        var tools = ServerPrimitiveCatalog.CreateToolCollection(registry, services);
        var changes = 0;
        tools.Changed += (_, _) => changes++;
        var frameworks = ToolGroups.TryGet("frameworks")!;

        var first = registry.Load([frameworks], tools);
        var second = registry.Load([frameworks], tools);

        Assert.Equal(1, changes);
        Assert.Equal(frameworks.Tools.Order(StringComparer.Ordinal), first.Loaded.Select(t => ((IMcpServerPrimitive)t).Id).Order(StringComparer.Ordinal));
        Assert.Empty(second.Loaded);
        Assert.Equal(["frameworks"], second.AlreadyLoaded);
        Assert.True(registry.IsLoaded(frameworks));

        // Core tools remained unmaterialized; only loading doesn't force schema generation until ProtocolTool is accessed.
        var openAssembly = Assert.IsType<LazyMcpServerTool>(tools["open_assembly"]);
        Assert.False(openAssembly.IsMaterialized);

        // Accessing ProtocolTool on a newly loaded tool materializes it with DI parameters excluded from inputSchema.
        var endpoints = Assert.IsType<LazyMcpServerTool>(tools["find_endpoints"]);
        Assert.Equal("find_endpoints", endpoints.ProtocolTool.Name);
        Assert.True(endpoints.IsMaterialized);
        Assert.False(endpoints.ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("patterns", out _));
    }

    [Fact]
    public void LazyTool_MaterializedSchemasMatchToolCatalog()
    {
        using var loggerFactory = new StderrLoggerFactory(LogLevel.None);
        var registry = new ToolGroupRegistry(ToolProfile.Core);
        using var services = new SherlockServiceProvider(loggerFactory, registry);
        var tools = ServerPrimitiveCatalog.CreateToolCollection(registry, services);

        ServerPrimitiveCatalog.MaterializeTools(tools);

        Assert.All(tools, tool => Assert.True(Assert.IsType<LazyMcpServerTool>(tool).IsMaterialized));

        var lazyMembers = tools["get_type_members"].ProtocolTool;
        var reference = ToolCatalog.ByMethodName[nameof(MemberAnalysisTools.GetTypeMembers)].ProtocolTool;

        Assert.Equal(reference.Name, lazyMembers.Name);
        Assert.Equal(reference.Description, lazyMembers.Description);
        Assert.NotNull(lazyMembers.OutputSchema);
        Assert.True(JsonElement.DeepEquals(reference.OutputSchema!.Value, lazyMembers.OutputSchema!.Value));
    }

    [Fact]
    public void SherlockServiceProvider_ResolvesEveryInjectedToolResourceAndRuntimeService()
    {
        using var loggerFactory = new StderrLoggerFactory(LogLevel.None);
        var registry = new ToolGroupRegistry(ToolProfile.Full);
        using var services = new SherlockServiceProvider(loggerFactory, registry);

        var isService = services.GetRequiredService<IServiceProviderIsService>();
        Assert.Same(services, isService);

        var serviceParameterTypes = ServerPrimitiveCatalog.Tools
            .Select(d => d.DeclaringType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == d.MethodName && m.GetCustomAttribute<McpServerToolAttribute>() is not null))
            .Concat(ServerPrimitiveCatalog.Resources
                .Select(d => d.DeclaringType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Single(m => m.Name == d.MethodName && m.GetCustomAttribute<McpServerResourceAttribute>() is not null)))
            .SelectMany(m => m.GetParameters())
            .Select(p => p.ParameterType)
            .Where(t => t.Namespace?.StartsWith("Sherlock.MCP", StringComparison.Ordinal) == true)
            .Distinct()
            .Append(typeof(ICompletionService))
            .Append(typeof(RuntimeOptions))
            .Append(typeof(ILoggerFactory))
            .Append(typeof(ILogger<ProjectAnalysisService>));

        foreach (var serviceType in serviceParameterTypes)
        {
            Assert.True(isService.IsService(serviceType), $"SherlockServiceProvider.IsService returned false for '{serviceType.FullName}'.");
            Assert.NotNull(services.GetService(serviceType));
        }

        Assert.False(isService.IsService(typeof(string)));
        Assert.Null(services.GetService(typeof(string)));
    }

    [Fact]
    public void SherlockServiceProvider_AfterDispose_ThrowsObjectDisposedException()
    {
        using var loggerFactory = new StderrLoggerFactory(LogLevel.None);
        var registry = new ToolGroupRegistry(ToolProfile.Core);
        var services = new SherlockServiceProvider(loggerFactory, registry);

        Assert.NotNull(services.GetService(typeof(RuntimeOptions)));
        services.Dispose();
        services.Dispose();

        Assert.Throws<ObjectDisposedException>(() => services.GetService(typeof(RuntimeOptions)));
    }

    [Fact]
    public void DeferredGroupLoad_PreservesRegistrationWhenFactoryThrows()
    {
        var registry = new ToolGroupRegistry(ToolProfile.Core);
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        var attempts = 0;

        registry.RegisterDeferred("decompile_type", () =>
        {
            if (++attempts == 1)
                throw new InvalidOperationException("transient failure");

            return ServerPrimitiveCatalog.Tools
                .Single(d => d.WireName == "decompile_type")
                .CreateLazy(services: null);
        });

        var decompile = ToolGroups.TryGet("decompile")!;
        Assert.False(registry.IsLoaded(decompile));
        Assert.Throws<InvalidOperationException>(() => registry.Load([decompile], tools));
        Assert.False(registry.IsLoaded(decompile));

        var loaded = registry.Load([decompile], tools);
        Assert.Single(loaded.Loaded);
        Assert.True(registry.IsLoaded(decompile));
    }

    [Fact]
    public void MaterializeTools_CancelledToken_ThrowsWithoutMaterializing()
    {
        using var loggerFactory = new StderrLoggerFactory(LogLevel.None);
        var registry = new ToolGroupRegistry(ToolProfile.Core);
        using var services = new SherlockServiceProvider(loggerFactory, registry);
        var tools = ServerPrimitiveCatalog.CreateToolCollection(registry, services);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => ServerPrimitiveCatalog.MaterializeTools(tools, cts.Token));
        Assert.All(tools, tool => Assert.False(Assert.IsType<LazyMcpServerTool>(tool).IsMaterialized));
    }

    [Fact]
    public void StderrLoggerFactory_UndefinedNumericLogLevel_FallsBackToWarning()
    {
        using var _ = new EnvVar("SHERLOCK_LOG_LEVEL", "999");
        using var factory = new StderrLoggerFactory();
        var logger = factory.CreateLogger("test");

        Assert.False(logger.IsEnabled(LogLevel.Information));
        Assert.True(logger.IsEnabled(LogLevel.Warning));
        Assert.True(logger.IsEnabled(LogLevel.Error));
    }
}
