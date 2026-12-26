using ModelContextProtocol.Server;
using Sherlock.MCP.Server.Prompts;
using Sherlock.MCP.Server.Resources;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Server.Shared;

// Explicit compile-time catalog of every MCP tool, resource template, and prompt in this server.
// Avoids scanning Assembly.GetTypes() at startup; ServerPrimitiveCatalogTests verifies 1:1 parity
// with reflection discovery over [McpServerTool]/[McpServerResource]/[McpServerPrompt].
public static class ServerPrimitiveCatalog
{
    public sealed record ToolDescriptor(string WireName, Type DeclaringType, string MethodName)
    {
        public LazyMcpServerTool CreateLazy(IServiceProvider? services) =>
            new(WireName, DeclaringType, MethodName, services);
    }

    public sealed record ResourceDescriptor(string UriTemplate, Type DeclaringType, string MethodName)
    {
        public LazyMcpServerResource CreateLazy(IServiceProvider? services) =>
            new(UriTemplate, DeclaringType, MethodName, services);
    }

    public sealed record PromptDescriptor(string Name, Type DeclaringType, string MethodName)
    {
        public LazyMcpServerPrompt CreateLazy(IServiceProvider? services) =>
            new(Name, DeclaringType, MethodName, services);
    }

    public static readonly ToolDescriptor[] Tools =
    [
        new("compare_api_surface", typeof(ApiDiffTools), nameof(ApiDiffTools.CompareApiSurface)),
        new("get_runtime_options", typeof(ConfigTools), nameof(ConfigTools.GetRuntimeOptions)),
        new("update_runtime_options", typeof(ConfigTools), nameof(ConfigTools.UpdateRuntimeOptions)),
        new("decompile_member", typeof(DecompilationTools), nameof(DecompilationTools.DecompileMember)),
        new("decompile_type", typeof(DecompilationTools), nameof(DecompilationTools.DecompileType)),
        new("find_endpoints", typeof(FrameworkPatternTools), nameof(FrameworkPatternTools.FindEndpoints)),
        new("find_service_registrations", typeof(FrameworkPatternTools), nameof(FrameworkPatternTools.FindServiceRegistrations)),
        new("find_ef_entities", typeof(FrameworkPatternTools), nameof(FrameworkPatternTools.FindEfEntities)),
        new("find_handlers", typeof(FrameworkPatternTools), nameof(FrameworkPatternTools.FindHandlers)),
        new("open_assembly", typeof(HandleTools), nameof(HandleTools.OpenAssembly)),
        new("get_method_calls", typeof(IlAnalysisTools), nameof(IlAnalysisTools.GetMethodCalls)),
        new("get_type_members", typeof(MemberAnalysisTools), nameof(MemberAnalysisTools.GetTypeMembers)),
        new("get_member_attributes", typeof(MemberAnalysisTools), nameof(MemberAnalysisTools.GetMemberAttributes)),
        new("get_parameter_attributes", typeof(MemberAnalysisTools), nameof(MemberAnalysisTools.GetParameterAttributes)),
        new("get_package_graph", typeof(PackageGraphTools), nameof(PackageGraphTools.GetPackageGraph)),
        new("analyze_solution", typeof(ProjectAnalysisTools), nameof(ProjectAnalysisTools.AnalyzeSolution)),
        new("analyze_project", typeof(ProjectAnalysisTools), nameof(ProjectAnalysisTools.AnalyzeProject)),
        new("get_project_output_paths", typeof(ProjectAnalysisTools), nameof(ProjectAnalysisTools.GetProjectOutputPaths)),
        new("resolve_package_references", typeof(ProjectAnalysisTools), nameof(ProjectAnalysisTools.ResolvePackageReferences)),
        new("find_deps_json_dependencies", typeof(ProjectAnalysisTools), nameof(ProjectAnalysisTools.FindDepsJsonDependencies)),
        new("analyze_assembly", typeof(ReflectionTools), nameof(ReflectionTools.AnalyzeAssembly)),
        new("get_assembly_info", typeof(ReflectionTools), nameof(ReflectionTools.GetAssemblyInfo)),
        new("find_assembly_by_class_name", typeof(ReflectionTools), nameof(ReflectionTools.FindAssemblyByClassName)),
        new("find_assembly_by_file_name", typeof(ReflectionTools), nameof(ReflectionTools.FindAssemblyByFileName)),
        new("find_assembly_by_nuget_package", typeof(ReflectionTools), nameof(ReflectionTools.FindAssemblyByNugetPackage)),
        new("analyze_method", typeof(ReflectionTools), nameof(ReflectionTools.AnalyzeMethod)),
        new("find_implementations_of", typeof(ReverseLookupTools), nameof(ReverseLookupTools.FindImplementationsOf)),
        new("find_methods_returning", typeof(ReverseLookupTools), nameof(ReverseLookupTools.FindMethodsReturning)),
        new("find_extension_methods_for", typeof(ReverseLookupTools), nameof(ReverseLookupTools.FindExtensionMethodsFor)),
        new("find_references_to", typeof(ReverseLookupTools), nameof(ReverseLookupTools.FindReferencesTo)),
        new("search_members", typeof(SearchTools), nameof(SearchTools.SearchMembers)),
        new("get_member_source", typeof(SourceTools), nameof(SourceTools.GetMemberSource)),
        new("load_tools", typeof(ToolGroupTools), nameof(ToolGroupTools.LoadTools)),
        new("invoke_tool", typeof(ToolGroupTools), nameof(ToolGroupTools.InvokeTool)),
        new("get_types_from_assembly", typeof(TypeAnalysisTools), nameof(TypeAnalysisTools.GetTypesFromAssembly)),
        new("get_type_info", typeof(TypeAnalysisTools), nameof(TypeAnalysisTools.GetTypeInfo)),
        new("get_type_hierarchy", typeof(TypeAnalysisTools), nameof(TypeAnalysisTools.GetTypeHierarchy)),
        new("get_generic_type_info", typeof(TypeAnalysisTools), nameof(TypeAnalysisTools.GetGenericTypeInfo)),
        new("get_type_attributes", typeof(TypeAnalysisTools), nameof(TypeAnalysisTools.GetTypeAttributes)),
        new("get_nested_types", typeof(TypeAnalysisTools), nameof(TypeAnalysisTools.GetNestedTypes)),
        new("get_xml_docs_for_type", typeof(XmlDocTools), nameof(XmlDocTools.GetXmlDocsForType)),
        new("get_xml_docs_for_member", typeof(XmlDocTools), nameof(XmlDocTools.GetXmlDocsForMember))
    ];

    public static readonly ResourceDescriptor[] Resources =
    [
        new(ResourceUris.TypeTemplate, typeof(AssemblyResources), nameof(AssemblyResources.ReadType)),
        new(ResourceUris.DocsTemplate, typeof(AssemblyResources), nameof(AssemblyResources.ReadDocs)),
        new(ResourceUris.NuGetTemplate, typeof(NuGetResources), nameof(NuGetResources.ReadPackage))
    ];

    public static readonly PromptDescriptor[] Prompts =
    [
        new(PromptNames.ExplorePackage, typeof(WorkflowPrompts), nameof(WorkflowPrompts.ExplorePackage)),
        new(PromptNames.ExplainType, typeof(WorkflowPrompts), nameof(WorkflowPrompts.ExplainType)),
        new(PromptNames.WhoCalls, typeof(WorkflowPrompts), nameof(WorkflowPrompts.WhoCalls))
    ];

    public static McpServerPrimitiveCollection<McpServerTool> CreateToolCollection(
        ToolGroupRegistry registry,
        IServiceProvider? services)
    {
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var descriptor in Tools)
        {
            if (registry.Profile.Includes(descriptor.WireName))
                collection.TryAdd(descriptor.CreateLazy(services));
            else if (ToolGroups.GroupOf(descriptor.WireName) is not null)
                registry.RegisterDeferred(descriptor.WireName, () => descriptor.CreateLazy(services));
        }

        return collection;
    }

    public static McpServerResourceCollection CreateResourceCollection(IServiceProvider? services)
    {
        var collection = new McpServerResourceCollection();
        foreach (var descriptor in Resources)
            collection.TryAdd(descriptor.CreateLazy(services));

        return collection;
    }

    public static McpServerPrimitiveCollection<McpServerPrompt> CreatePromptCollection(IServiceProvider? services)
    {
        var collection = new McpServerPrimitiveCollection<McpServerPrompt>();
        foreach (var descriptor in Prompts)
            collection.TryAdd(descriptor.CreateLazy(services));

        return collection;
    }

    public static void MaterializeTools(
        McpServerPrimitiveCollection<McpServerTool>? tools,
        CancellationToken cancellationToken = default)
    {
        if (tools is null)
            return;

        cancellationToken.ThrowIfCancellationRequested();

        List<LazyMcpServerTool>? pending = null;
        foreach (var tool in tools)
        {
            if (tool is LazyMcpServerTool { IsMaterialized: false } lazy)
                (pending ??= []).Add(lazy);
        }

        if (pending is null)
            return;

        if (pending.Count == 1)
        {
            pending[0].Materialize();
            return;
        }

        // Warm the first tool so AIJsonUtilities / JsonSchemaExporter static init completes once
        // without lock contention, then fan out the remaining schema generations across cores.
        pending[0].Materialize();
        cancellationToken.ThrowIfCancellationRequested();

        Parallel.For(
            1,
            pending.Count,
            new ParallelOptions { CancellationToken = cancellationToken },
            i => pending[i].Materialize());
    }
}
