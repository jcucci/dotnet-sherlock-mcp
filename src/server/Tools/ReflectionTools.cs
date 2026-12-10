using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.ProjectAnalysis;
using Sherlock.MCP.Runtime.Contracts.TypeAnalysis;
using Sherlock.MCP.Runtime.ExtensionMembers;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class ReflectionTools
{
    private const int MaxCandidates = 10;

    [McpServerTool(Title = "Analyze Assembly", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Lists all public types in an assembly with metadata summary. Returns totalTypeCount for pagination planning. Use maxItems=25 for large assemblies (100+ types). Follow with get_type_info for specific types.")]
    public static string AnalyzeAssembly(
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description("Path to the .NET assembly file (.dll or .exe). Omit when passing assemblyHandle.")] string? assemblyPath = null,
        [Description("Handle returned by open_assembly; pass instead of assemblyPath")] string? assemblyHandle = null,
        [Description("Maximum number of types to return (default: 50)")] int? maxItems = null,
        [Description("Items to skip (paging)")] int? skip = null,
        [Description("Continuation token for paging")] string? continuationToken = null,
        [Description("Bypass cache for this request")] bool noCache = false)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return target.Error;
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return scope.Error;

            var saltSeed = CacheKeyHelper.Build("reflection.assembly.salt", scope.Stamp);
            if (!PageRequest.TryCreate(
                runtimeOptions, "analyze_assembly", saltSeed, maxItems, continuationToken,
                out var paging, out var pagingError, skip: skip))
                return pagingError!;

            var cacheKey = CacheKeyHelper.Build(
                "reflection.assembly",
                scope.Stamp, paging.PageSize, paging.Offset);

            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath, scope.SearchDirectories);
                var assembly = lease.Assembly;
                Type[] allTypes;
                try
                {
                    allTypes = assembly.GetExportedTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    allTypes = ex.Types.Where(t => t != null).Cast<Type>().ToArray();
                }
                allTypes = [.. allTypes.Where(t => !ExtensionMemberReader.IsSkeletonType(t))];

                var types = allTypes.Skip(paging.Offset).Take(paging.PageSize).ToArray();
                var nextToken = paging.NextToken(types.Length, allTypes.Length);

                var result = new
                {
                    assemblyName = assembly.FullName,
                    location = AssemblyLocations.Of(assembly),
                    totalTypeCount = allTypes.Length,
                    returnedTypeCount = types.Length,
                    nextToken,
                    types = types.Select(type => new
                    {
                        name = type.Name,
                        fullName = type.FullName,
                        namespace_ = type.Namespace,
                        isClass = type.IsClass,
                        isInterface = type.IsInterface,
                        isEnum = type.IsEnum,
                        isAbstract = type.IsAbstract,
                        isSealed = type.IsSealed,
                        isGeneric = type.IsGenericType,
                        baseType = type.BaseType?.FullName,
                        interfaces = type.GetInterfaces().Select(i => i.FullName).ToArray(),
                        memberCount = type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Length
                    }).ToArray()
                };

                var envelope = JsonHelpers.Envelope("reflection.assembly", result);
                return ResponseSizeHelper.ValidateSerializedSize(envelope, "analyze_assembly") ?? envelope;
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "analyze assembly");
        }
    }

    [McpServerTool(Title = "Get Assembly Info", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<AssemblyInfoData>))]
    [Description("Gets assembly-level metadata: identity/version, target framework, and referenced assemblies. Lightweight orientation tool — call before deep type analysis. Use projection='full' for all assembly-level attributes structurally.")]
    public static CallToolResult GetAssemblyInfo(
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description("Path to the .NET assembly file (.dll or .exe). Omit when passing assemblyHandle.")] string? assemblyPath = null,
        [Description("Handle returned by open_assembly; pass instead of assemblyPath")] string? assemblyHandle = null,
        [Description("Detail level: 'summary' (default, lean) or 'full' (adds all assembly attributes)")] string projection = "summary",
        [Description("Bypass cache for this request")] bool noCache = false)
    {
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return ToolResponse.Result(scope.Error);

            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            var cacheKey = CacheKeyHelper.Build("reflection.assemblyInfo", scope.Stamp, normalizedProjection);
            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath, scope.SearchDirectories);
                var assembly = lease.Assembly;
                var name = assembly.GetName();

                var referencedAssemblies = assembly.GetReferencedAssemblies()
                    .Select(r => $"{r.Name}@{r.Version}")
                    .OrderBy(r => r, StringComparer.Ordinal)
                    .ToArray();

                var isFull = normalizedProjection == "full";

                object result = isFull
                    ? new
                    {
                        projection = "full",
                        name = name.Name,
                        version = name.Version?.ToString(),
                        fullName = assembly.FullName,
                        location = AssemblyLocations.Of(assembly),
                        targetFramework = ReadTargetFramework(assembly),
                        frameworkResolution = DescribeFrameworkResolution(lease.Framework),
                        referencedAssemblies,
                        attributes = AttributeUtils.FromAssembly(assembly)
                    }
                    : new
                    {
                        projection = "summary",
                        name = name.Name,
                        version = name.Version?.ToString(),
                        fullName = assembly.FullName,
                        location = AssemblyLocations.Of(assembly),
                        targetFramework = ReadTargetFramework(assembly),
                        frameworkResolution = DescribeFrameworkResolution(lease.Framework),
                        referencedAssemblies
                    };

                var envelope = JsonHelpers.Envelope("reflection.assemblyInfo", result);
                return (ToolResponse)(ResponseSizeHelper.ValidateSerializedSize(envelope, "get_assembly_info") ?? envelope);
            }, noCache);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "get assembly info"));
        }
    }

    internal static object DescribeFrameworkResolution(FrameworkResolution framework) => new
    {
        kind = JsonNamingPolicy.CamelCase.ConvertName(framework.Kind.ToString()),
        targetFramework = framework.TargetFramework,
        coreAssembly = framework.CoreAssemblyName,
        packs = framework.Packs.Select(pack => new { name = pack.Name, version = pack.Version, path = pack.Directory }).ToArray(),
        missingFrameworks = framework.MissingFrameworks
    };

    internal static string? ReadTargetFramework(Assembly assembly)
    {
        try
        {
            var attr = assembly.GetCustomAttributesData()
                .FirstOrDefault(a => a.AttributeType.FullName == "System.Runtime.Versioning.TargetFrameworkAttribute");
            return attr?.ConstructorArguments.Count > 0 ? attr.ConstructorArguments[0].Value as string : null;
        }
        catch
        {
            return null;
        }
    }

    [McpServerTool(Title = "Find Assembly by Class Name", ReadOnly = true, Destructive = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<FindAssemblyData>))]
    [Description("Recursively searches workingDirectory for .dll/.exe files that declare a public type matching className, skipping obj/, ref/, refint/, node_modules/, packages/, TestResults/ and dot-directories. Matches are ranked bin/ first, then newest, then shortest path; returns the best match as foundAssembly plus other candidates. Use when you know the class but not the assembly path.")]
    public static CallToolResult FindAssemblyByClassName(
        [Description("The class name to search for: simple (e.g., 'MyClass'), full ('My.Namespace.MyClass') or nested ('Outer+Inner').")] string className,
        [Description("The root directory to start the search from.")] string workingDirectory,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        ToolResponse.Result(FindAssembly(
            kind: "reflection.findByClassName",
            searchTerm: className,
            workingDirectory: workingDirectory,
            notFoundMessage: $"No assembly declaring a public type '{className}' was found under '{workingDirectory}'.",
            locate: () => AssemblyLocator.FindByClassName(workingDirectory, className, ProgressAdapter.ForPhase(progress), cancellationToken)));

    [McpServerTool(Title = "Find Assembly by File Name", ReadOnly = true, Destructive = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<FindAssemblyData>))]
    [Description("Recursively searches workingDirectory for an assembly file name, skipping obj/, ref/, refint/, node_modules/, packages/, TestResults/ and dot-directories. Matches are ranked bin/ first, then newest, then shortest path; returns the best match as foundAssembly plus other candidates. Use when you know the assembly name but not its full path.")]
    public static CallToolResult FindAssemblyByFileName(
        [Description("The file name of the assembly to search for (e.g., 'MyProject.dll'). Wildcards (*, ?) are allowed.")] string assemblyFileName,
        [Description("The root directory to start the search from.")] string workingDirectory,
        CancellationToken cancellationToken = default) =>
        ToolResponse.Result(FindAssembly(
            kind: "reflection.findByFileName",
            searchTerm: assemblyFileName,
            workingDirectory: workingDirectory,
            notFoundMessage: $"No assembly named '{assemblyFileName}' was found under '{workingDirectory}'.",
            locate: () => AssemblyLocator.FindByFileName(workingDirectory, assemblyFileName, cancellationToken)));

    private static string FindAssembly(string kind, string searchTerm, string workingDirectory, string notFoundMessage, Func<IReadOnlyList<string>> locate)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
            return JsonHelpers.ErrorWithGuidance("InvalidArgument", "A search term must be provided.");

        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
            return JsonHelpers.ErrorWithGuidance(
                "InvalidArgument",
                $"workingDirectory '{workingDirectory}' does not exist.",
                suggestion: "Pass an existing directory, typically the solution or project root.");

        try
        {
            var candidates = locate();

            if (candidates.Count == 0)
                return JsonHelpers.ErrorWithGuidance(
                    "AssemblyNotFound",
                    $"{notFoundMessage} Skipped directories: {string.Join(", ", AssemblyLocator.ExcludedDirectoryNames)} and dot-directories.",
                    suggestion: "Build the project first, or resolve its output path or NuGet package directly.",
                    alternativeTools: ["get_project_output_paths", "find_assembly_by_nuget_package"]);

            var result = new
            {
                searchTerm,
                workingDirectory,
                foundAssembly = candidates[0],
                candidateCount = candidates.Count,
                candidates = candidates.Count > 1 ? candidates.Take(MaxCandidates).ToArray() : null
            };

            return JsonHelpers.Envelope(kind, result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "search for assembly");
        }
    }

    [McpServerTool(Title = "Find Assembly by NuGet Package", ReadOnly = true, Destructive = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<FindAssemblyByNugetData>))]
    [Description("Finds an assembly in the local NuGet cache by package id. Probes ~/.nuget/packages (or NUGET_PACKAGES env var). Use when you know the package id/version but not the DLL path. Picks the highest version when omitted. When tfm is omitted and the package ships several, clients that support elicitation are asked which one to use; otherwise the best TFM is picked. The response lists availableVersions and availableTfms.")]
    public static async Task<CallToolResult> FindAssemblyByNugetPackage(
        IProjectAnalysisService projectAnalysis,
        [Description("The NuGet package id (case-insensitive, e.g., 'Newtonsoft.Json').")] string packageId,
        [Description("Optional package version (e.g., '13.0.3'). If omitted, the highest available version is picked.")] string? version = null,
        [Description("Optional target framework moniker (e.g., 'net9.0'). If omitted, the client is asked to choose when several are available, or the best available TFM is picked.")] string? tfm = null,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var elicitation = ElicitationContext.From(context);
        var chosenTfm = tfm ?? elicitation.Answer(Elicitation.TfmKey);
        try
        {
            if (string.IsNullOrWhiteSpace(packageId))
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", "packageId must be provided."));

            NugetAssemblyLookup lookup;
            try
            {
                lookup = await projectAnalysis.FindAssemblyInNugetCacheAsync(packageId, version, chosenTfm);
            }
            catch (ArgumentException ex)
            {
                return ToolResponse.Result(JsonHelpers.Error("InvalidArgument", ex.Message));
            }

            if (lookup.Failure is NugetLookupFailure failure)
                return ToolResponse.Result(JsonHelpers.Error(
                    NuGetLookupResponse.FailureCode(failure),
                    NuGetLookupResponse.FailureMessage(lookup, failure),
                    NuGetLookupResponse.FailureDetails(lookup)));

            if (ShouldAskForTfm(elicitation, chosenTfm, lookup))
                throw Elicitation.ChooseOne(
                    key: Elicitation.TfmKey,
                    message: $"'{lookup.PackageId}' {lookup.ResolvedVersion} ships {lookup.AvailableTfms.Length} target frameworks. Which one should be inspected?",
                    options: lookup.AvailableTfms,
                    defaultOption: lookup.ResolvedTfm);

            return ToolResponse.Result(JsonHelpers.Envelope(NuGetLookupResponse.Kind, NuGetLookupResponse.Success(lookup)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InputRequiredException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "resolve NuGet package"));
        }
    }

    private static bool ShouldAskForTfm(ElicitationContext elicitation, string? chosenTfm, NugetAssemblyLookup lookup) =>
        chosenTfm is null
        && lookup.AvailableTfms.Length > 1
        && elicitation.CanElicit
        && !elicitation.HasResponse(Elicitation.TfmKey);

    [McpServerTool(Title = "Analyze Method", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<AnalyzeMethodData>))]
    [Description("Gets detailed info about a specific method including all overloads, friendly C# signatures, parameters, attributes, return types, bodyKind, and C# 14 extension-block methods. Use after finding the method via get_type_members or search_members. Lightweight response.")]
    public static CallToolResult AnalyzeMethod(
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description("Type name containing the method. Prefer full name (e.g., 'System.String'); simple names are also accepted")] string typeName,
        [Description("Name of the method to analyze")] string methodName,
        [Description("Path to the .NET assembly file (.dll or .exe). Omit when passing assemblyHandle.")] string? assemblyPath = null,
        [Description("Handle returned by open_assembly; pass instead of assemblyPath")] string? assemblyHandle = null,
        [Description("Include non-public methods (default: false)")] bool includeNonPublic = false,
        [Description("Case sensitive type/method matching (default: false)")] bool caseSensitive = false,
        [Description("Bypass cache for this request")] bool noCache = false,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return ToolResponse.Result(target.Error);
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return ToolResponse.Result(scope.Error);

            var cacheKey = CacheKeyHelper.Build("reflection.method", scope.Stamp, typeName, methodName, includeNonPublic, caseSensitive);

            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath, scope.SearchDirectories);
                var assembly = lease.Assembly;
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

                var type = TypeNameResolver.Resolve(assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
                if (type == null)
                    return (ToolResponse)ToolErrors.TypeNotFound(lease.Context, typeName);

                var searchedMethods = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static
                    | (includeNonPublic ? BindingFlags.NonPublic : 0);
                var extensions = ExtensionMemberReader.Read(type);
                var declared = type.GetMethods(searchedMethods)
                    .Where(m => !extensions.IsImplementation(m) && string.Equals(m.Name, methodName, comparison));
                var extensionMethods = extensions.Groupings
                    .SelectMany(g => g.GetMethods(searchedMethods))
                    .Where(m => !MemberAnalysisService.IsPropertyOrEventAccessor(m)
                        && extensions.ForSkeleton(m) != null
                        && string.Equals(m.Name, methodName, comparison))
                    .OrderBy(m => extensions.ForSkeleton(m)!.Receiver.Declaration, StringComparer.Ordinal);
                var methods = declared.Concat(extensionMethods).ToArray();

                if (methods.Length == 0)
                    return (ToolResponse)ToolErrors.MemberNotFound(
                        type,
                        methodName,
                        "method",
                        message: $"Method '{methodName}' not found in type '{typeName}'",
                        bindingFlags: searchedMethods);

                var result = new
                {
                    typeName = TypeNameFormatter.FriendlyFullName(type),
                    methodName = methods[0].Name,
                    overloads = methods.Select(method => BuildOverload(method, extensions)).ToArray()
                };

                return (ToolResponse)JsonHelpers.Envelope("reflection.method", result);
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return ToolResponse.Result(Elicitation.AmbiguousType(elicitation, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "analyze method"));
        }
    }

    private static AnalyzedMethodOverload BuildOverload(MethodInfo method, ExtensionMemberSet extensions)
    {
        var details = MemberAnalysisService.DescribeMethod(method, extensions);
        var receiver = extensions.ForSkeleton(method)?.Receiver.Label;
        return new AnalyzedMethodOverload(
            Signature: details.Signature,
            Receiver: receiver,
            AccessModifier: details.AccessModifier,
            IsStatic: details.IsStatic,
            IsAbstract: details.IsAbstract,
            IsVirtual: details.IsVirtual,
            IsSealed: details.IsSealed,
            IsOverride: details.IsOverride,
            IsGeneric: method.IsGenericMethod,
            IsExtensionMethod: details.IsExtensionMethod,
            GenericTypeParameters: details.GenericTypeParameters,
            BodyKind: details.BodyKind,
            ReturnType: details.ReturnTypeName,
            Parameters: details.Parameters.Select((p, index) => new AnalyzedMethodParameter(
                Name: p.Name,
                Type: p.TypeName,
                Position: index,
                HasDefaultValue: p.DefaultValue != null,
                DefaultValue: p.DefaultValue,
                IsOptional: p.IsOptional,
                IsIn: p.IsIn,
                IsOut: p.IsOut,
                IsRef: p.IsRef,
                IsParams: p.IsParams,
                Attributes: p.CustomAttributes)).ToArray(),
            Attributes: details.CustomAttributes);
    }

    private sealed record AnalyzedMethodOverload(
        string Signature,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Receiver,
        string AccessModifier,
        bool IsStatic,
        bool IsAbstract,
        bool IsVirtual,
        bool IsSealed,
        bool IsOverride,
        bool IsGeneric,
        bool IsExtensionMethod,
        string[] GenericTypeParameters,
        string? BodyKind,
        string ReturnType,
        AnalyzedMethodParameter[] Parameters,
        AttributeInfo[] Attributes);

    private sealed record AnalyzedMethodParameter(
        string Name,
        string Type,
        int Position,
        bool HasDefaultValue,
        string? DefaultValue,
        bool IsOptional,
        bool IsIn,
        bool IsOut,
        bool IsRef,
        bool IsParams,
        AttributeInfo[] Attributes);
}
