using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.MemberAnalysis;
using Sherlock.MCP.Runtime.ExtensionMembers;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Schemas;
using Sherlock.MCP.Server.Shared;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;

namespace Sherlock.MCP.Server.Tools;

[McpServerToolType]
public static class MemberAnalysisTools
{
    private static readonly Dictionary<string, MemberKind> KindsByName =
        new Dictionary<string, MemberKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["constructor"] = MemberKind.Constructor,
            ["property"] = MemberKind.Property,
            ["field"] = MemberKind.Field,
            ["event"] = MemberKind.Event,
            ["method"] = MemberKind.Method
        };

    private static readonly char[] KindSeparators = { ',', '|' };

    private const int ReceiverPosition = 3;

    private const BindingFlags AllMemberFlags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    [McpServerTool(Title = "Get Type Members", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolEnvelope<TypeMembersData>))]
    [Description("Lists the members of a type - methods, properties, fields, events and constructors - with filtering and pagination. Narrow with kinds (csv: method|property|field|event|constructor), nameContains and hasAttributeContains. Returns a lean summary ({ kind, name, signature }) by default; the C# signature already carries types, parameters and modifiers. Pass projection='full' for structured parameters[], attributes and modifier flags per kind. On a static class with C# 14 extension blocks, extension methods, properties and indexers are listed as declared (not as their static implementation methods), after the kind's other members and grouped by receiver; they carry receiver (e.g. 'string s') and a signature starting with extension(...). includeStatic/includeInstance apply to extension members as declared: an extension(string s) member is an instance member even though it compiles to a static method. Members are grouped by kind (constructors, properties, fields, events, methods) and sorted within each kind. Use get_type_info for type-level metadata and analyze_method for one method's overloads.")]
    public static CallToolResult GetTypeMembers(
        IMemberAnalysisService memberAnalysisService,
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        RuntimeOptions runtimeOptions,
        IAssemblyHandleRegistry handles,
        [Description("Type name to analyze. Prefer full name (e.g., 'System.String'); simple names are also accepted")] string typeName,
        [Description("Path to the .NET assembly file (.dll or .exe). Omit when passing assemblyHandle.")] string? assemblyPath = null,
        [Description("Handle returned by open_assembly; pass instead of assemblyPath")] string? assemblyHandle = null,
        [Description("Member kinds to include, csv from: method|property|field|event|constructor. Default: all kinds.")] string? kinds = null,
        [Description("Include public members (default: true)")] bool includePublic = true,
        [Description("Include non-public members (default: false)")] bool includeNonPublic = false,
        [Description("Include static members (default: true)")] bool includeStatic = true,
        [Description("Include instance members (default: true)")] bool includeInstance = true,
        [Description("Case sensitive type/member matching (default: false)")] bool caseSensitive = false,
        [Description("Filter by name contains (optional; constructors match on signature)")] string? nameContains = null,
        [Description("Filter by attribute type contains (optional)")] string? hasAttributeContains = null,
        [Description("Items to skip (paging)")] int? skip = null,
        [Description("Items to take (paging)")] int? take = null,
        [Description("Sort within each kind by: name|access (default: name)")] string sortBy = "name",
        [Description("Sort order: asc|desc (default: asc)")] string sortOrder = "asc",
        [Description("Maximum items to return (overrides take)")] int? maxItems = null,
        [Description("Continuation token for paging")] string? continuationToken = null,
        [Description("Bypass cache for this request")] bool noCache = false,
        [Description("Response shape. 'summary' (default, token-lean): { kind, name, signature } only. 'full': adds the structured fields for each kind (parameters[], attributes, types, modifier booleans) - use only for members you have already narrowed to.")] string projection = "summary",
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

            var normalizedProjection = (projection ?? "summary").Trim().ToLowerInvariant();
            if (normalizedProjection != "summary" && normalizedProjection != "full")
                return ToolResponse.Result(JsonHelpers.Error("InvalidProjection", "projection must be 'summary' or 'full'"));

            if (!TryParseKinds(kinds, out var selectedKinds, out var invalidKinds))
                return ToolResponse.Result(JsonHelpers.Error(
                    "InvalidArgument",
                    $"Unknown kinds: {string.Join(", ", invalidKinds)}. Valid: method, property, field, event, constructor."));

            var kindNames = selectedKinds.Order().Select(KindName).ToArray();
            var normalizedKinds = string.Join(",", kindNames);

            // Salt seed: identifies the result set (filters + ordering). MUST exclude pagination
            // params (continuationToken, skip, take, maxItems) and rendering params (projection)
            // so a token minted on page 1 still validates on page 2.
            var saltSeed = CacheKeyHelper.Build(
                "member.members.salt",
                scope.Stamp, typeName, normalizedKinds, includePublic, includeNonPublic, includeStatic, includeInstance,
                caseSensitive, nameContains, hasAttributeContains, sortBy, sortOrder);
            if (!PageRequest.TryCreate(
                runtimeOptions, "get_type_members", saltSeed, maxItems, continuationToken,
                out var paging, out var pagingError, skip: skip, take: take))
                return ToolResponse.Result(pagingError!);

            var cacheKey = CacheKeyHelper.Build(
                "member.members",
                scope.Stamp, typeName, normalizedKinds, includePublic, includeNonPublic, includeStatic, includeInstance,
                caseSensitive, nameContains, hasAttributeContains, sortBy, sortOrder, paging.PageSize, paging.Offset,
                normalizedProjection);

            return middleware.Execute(cacheKey, () =>
            {
                var options = new MemberFilterOptions
                {
                    IncludePublic = includePublic,
                    IncludeNonPublic = includeNonPublic,
                    IncludeStatic = includeStatic,
                    IncludeInstance = includeInstance,
                    CaseSensitive = caseSensitive,
                    NameContains = nameContains,
                    HasAttributeContains = hasAttributeContains,
                    SortBy = sortBy,
                    SortOrder = sortOrder
                };

                TypeMembersPage page;
                try
                {
                    page = memberAnalysisService.GetMembersPage(assemblyPath, typeName, selectedKinds, options, paging.Offset, paging.PageSize, scope.SearchDirectories);
                }
                catch (ArgumentException)
                {
                    return (ToolResponse)ToolErrors.TypeNotFound(contexts, assemblyPath, typeName, scope.SearchDirectories);
                }

                var nextToken = paging.NextToken(page.Items.Length, page.Total);

                object members = normalizedProjection == "summary"
                    ? page.Items.Select(m => WithReceiver(new { kind = KindName(m.Kind), name = m.Name, signature = m.Signature }, m.Receiver)).ToArray()
                    : page.Items.Select(m => WithReceiver(FullMember(m), m.Receiver)).ToArray();

                var serializedMembers = RawJson.Serialize(members);
                var result = new
                {
                    typeName,
                    assemblyPath,
                    projection = normalizedProjection,
                    kinds = kindNames,
                    total = page.Total,
                    count = page.Items.Length,
                    countsByKind = page.CountsByKind.ToDictionary(pair => KindName(pair.Key), pair => pair.Value),
                    nextToken,
                    pagination = PaginationMetadata.Create(page.Total, page.Items.Length, nextToken, serializedMembers.CharCount),
                    members = serializedMembers
                };

                var envelope = JsonHelpers.Envelope("member.members", result);
                return (ToolResponse)(ResponseSizeHelper.ValidateSerializedSize(envelope, "get_type_members") ?? envelope);
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return ToolResponse.Result(Elicitation.AmbiguousType(elicitation, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResponse.Result(ToolErrors.FromException(ex, "list type members"));
        }
    }

    [McpServerTool(Title = "Get Member Attributes", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Gets custom attributes for a specific member (method, property, field, event, constructor). Returns attribute types and values. Use after identifying the member via get_type_members or search_members.")]
    public static string GetMemberAttributes(
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description("Type name. Prefer full name")]
        string typeName,
        [Description("Member kind: method|property|field|event|constructor")] string memberKind,
        [Description("Member name (for methods, the simple name; first match used)")] string memberName,
        [Description("Path to the .NET assembly file (.dll or .exe). Omit when passing assemblyHandle.")] string? assemblyPath = null,
        [Description("Handle returned by open_assembly; pass instead of assemblyPath")] string? assemblyHandle = null,
        [Description("Case sensitive matching (default: false)")] bool caseSensitive = false,
        [Description("Bypass cache for this request")] bool noCache = false,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return target.Error;
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return scope.Error;

            var normalizedKind = memberKind?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(normalizedKind) || !KindsByName.ContainsKey(normalizedKind))
                return JsonHelpers.Error(
                    "InvalidArgument",
                    $"Unknown memberKind '{memberKind}'. Valid: method, property, field, event, constructor.");

            var cacheKey = CacheKeyHelper.Build("member.attributes", scope.Stamp, typeName, normalizedKind, memberName, caseSensitive);
            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath, scope.SearchDirectories);
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var type = TypeNameResolver.Resolve(lease.Assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
                if (type == null)
                    return ToolErrors.TypeNotFound(lease.Context, typeName);

                MemberInfo? member = normalizedKind switch
                {
                    "method" => type.GetMethods(AllMemberFlags).FirstOrDefault(m => string.Equals(m.Name, memberName, comparison)),
                    "property" => type.GetProperties(AllMemberFlags).FirstOrDefault(p => string.Equals(p.Name, memberName, comparison))
                        ?? ExtensionMemberReader.Read(type).Named(memberName, comparison).Select(e => e.Skeleton).OfType<PropertyInfo>().FirstOrDefault(),
                    "field" => type.GetFields(AllMemberFlags).FirstOrDefault(f => string.Equals(f.Name, memberName, comparison)),
                    "event" => type.GetEvents(AllMemberFlags).FirstOrDefault(e => string.Equals(e.Name, memberName, comparison)),
                    "constructor" => FindConstructor(type, memberName, comparison),
                    _ => null
                };
                if (member == null)
                    return ToolErrors.MemberNotFound(type, memberName, normalizedKind, message: $"Member '{memberName}' of kind '{normalizedKind}' not found");
                if (member is MethodInfo implementation && ExtensionMemberReader.Read(type).ForImplementation(implementation) is { Skeleton: MethodInfo skeleton })
                    member = skeleton;
                var attrs = AttributeUtils.FromMember(member)
                    .Where(a => a.AttributeType != ExtensionMemberReader.MarkerAttribute)
                    .ToArray();
                return JsonHelpers.Envelope(
                    "member.attributes",
                    new { assemblyPath, typeName, memberKind = normalizedKind, memberName, attributeCount = attrs.Length, attributes = attrs }
                );
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return Elicitation.AmbiguousType(elicitation, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "get member attributes");
        }
    }

    [McpServerTool(Title = "Get Parameter Attributes", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Gets custom attributes for a specific parameter of a method or constructor. Use when you need to inspect parameter-level attributes like [FromBody], [Required], etc.")]
    public static string GetParameterAttributes(
        IInspectionContextProvider contexts,
        ToolMiddleware middleware,
        IAssemblyHandleRegistry handles,
        [Description("Type name. Prefer full name")] string typeName,
        [Description("Method or constructor name")] string methodName,
        [Description("Parameter index (0-based)")] int parameterIndex,
        [Description("Path to the .NET assembly file (.dll or .exe). Omit when passing assemblyHandle.")] string? assemblyPath = null,
        [Description("Handle returned by open_assembly; pass instead of assemblyPath")] string? assemblyHandle = null,
        [Description("Case sensitive matching (default: false)")] bool caseSensitive = false,
        [Description("Bypass cache for this request")] bool noCache = false,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var elicitation = ElicitationContext.From(context);
        typeName = Elicitation.ApplyTypeChoice(elicitation, typeName);
        try
        {
            var target = AssemblyScope.ResolveTarget(handles, assemblyPath, assemblyHandle);
            if (target.Error != null)
                return target.Error;
            assemblyPath = target.Path;
            var scope = DependencyScope.Build(assemblyPath, target.AdditionalAssemblies);
            if (scope.Error != null)
                return scope.Error;

            var cacheKey = CacheKeyHelper.Build("parameter.attributes", scope.Stamp, typeName, methodName, parameterIndex, caseSensitive);
            return middleware.Execute(cacheKey, () =>
            {
                using var lease = contexts.Acquire(assemblyPath, scope.SearchDirectories);
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var type = TypeNameResolver.Resolve(lease.Assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
                if (type == null)
                    return ToolErrors.TypeNotFound(lease.Context, typeName);

                MethodBase? method = type.GetMethods(AllMemberFlags)
                    .FirstOrDefault(m => string.Equals(m.Name, methodName, comparison))
                    ?? (MethodBase?)FindConstructor(type, methodName, comparison);
                if (method == null)
                    return ToolErrors.MemberNotFound(type, methodName, "method", message: $"Method/Constructor '{methodName}' not found");
                var parameters = method.GetParameters();
                if (parameterIndex < 0 || parameterIndex >= parameters.Length)
                    return JsonHelpers.Error("InvalidArgument", "Parameter index out of range");
                var param = parameters[parameterIndex];
                var attrs = AttributeUtils.FromParameter(param);
                return JsonHelpers.Envelope(
                    "parameter.attributes",
                    new { assemblyPath, typeName, methodName, parameterIndex, attributeCount = attrs.Length, attributes = attrs }
                );
            }, noCache);
        }
        catch (AmbiguousTypeNameException ex)
        {
            return Elicitation.AmbiguousType(elicitation, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolErrors.FromException(ex, "get parameter attributes");
        }
    }

    private static bool TryParseKinds(string? kinds, out IReadOnlySet<MemberKind> selected, out string[] invalid)
    {
        var requested = (kinds ?? string.Empty)
            .Split(KindSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        invalid = requested.Where(k => !KindsByName.ContainsKey(k)).ToArray();
        selected = requested.Length == 0
            ? Enum.GetValues<MemberKind>().ToHashSet()
            : requested.Where(KindsByName.ContainsKey).Select(k => KindsByName[k]).ToHashSet();
        return invalid.Length == 0;
    }

    private static string KindName(MemberKind kind) => kind.ToString().ToLowerInvariant();

    private static object WithReceiver(object member, string? receiver)
    {
        if (receiver == null) return member;
        var node = JsonSerializer.SerializeToNode(member, JsonHelpers.DefaultOptions)!.AsObject();
        node.Insert(ReceiverPosition, "receiver", receiver);
        return node;
    }

    private static object FullMember(TypeMemberDetails member) => member switch
    {
        { Method: { } m } => new
        {
            kind = "method",
            name = m.Name,
            signature = m.Signature,
            returnType = m.ReturnTypeName,
            accessModifier = m.AccessModifier,
            isStatic = m.IsStatic,
            isVirtual = m.IsVirtual,
            isAbstract = m.IsAbstract,
            isSealed = m.IsSealed,
            isOverride = m.IsOverride,
            isOperator = m.IsOperator,
            isExtensionMethod = m.IsExtensionMethod,
            bodyKind = m.BodyKind,
            genericTypeParameters = m.GenericTypeParameters,
            attributes = m.CustomAttributes,
            parameters = m.Parameters.Select(FullParameter).ToArray()
        },
        { Property: { } p } => new
        {
            kind = "property",
            name = p.Name,
            signature = p.Signature,
            typeName = p.TypeName,
            accessModifier = p.AccessModifier,
            isStatic = p.IsStatic,
            isVirtual = p.IsVirtual,
            isAbstract = p.IsAbstract,
            isSealed = p.IsSealed,
            isOverride = p.IsOverride,
            canRead = p.CanRead,
            canWrite = p.CanWrite,
            isIndexer = p.IsIndexer,
            getterAccessModifier = p.GetterAccessModifier,
            setterAccessModifier = p.SetterAccessModifier,
            attributes = p.CustomAttributes,
            indexerParameters = p.IndexerParameters.Select(FullParameter).ToArray()
        },
        { Field: { } f } => new
        {
            kind = "field",
            name = f.Name,
            signature = f.Signature,
            typeName = f.TypeName,
            accessModifier = f.AccessModifier,
            isStatic = f.IsStatic,
            isReadOnly = f.IsReadOnly,
            isConst = f.IsConst,
            isVolatile = f.IsVolatile,
            isInitOnly = f.IsInitOnly,
            constantValue = f.ConstantValue,
            attributes = f.CustomAttributes
        },
        { Event: { } e } => new
        {
            kind = "event",
            name = e.Name,
            signature = e.Signature,
            eventHandlerTypeName = e.EventHandlerTypeName,
            accessModifier = e.AccessModifier,
            isStatic = e.IsStatic,
            isVirtual = e.IsVirtual,
            isAbstract = e.IsAbstract,
            isSealed = e.IsSealed,
            isOverride = e.IsOverride,
            addMethodAccessModifier = e.AddMethodAccessModifier,
            removeMethodAccessModifier = e.RemoveMethodAccessModifier,
            attributes = e.CustomAttributes
        },
        { Constructor: { } c } => new
        {
            kind = "constructor",
            name = member.Name,
            signature = c.Signature,
            accessModifier = c.AccessModifier,
            isStatic = c.IsStatic,
            attributes = c.CustomAttributes,
            parameters = c.Parameters.Select(FullParameter).ToArray()
        },
        _ => new { kind = KindName(member.Kind), name = member.Name, signature = member.Signature }
    };

    private static object FullParameter(ParameterDetails p) => new
    {
        name = p.Name,
        typeName = p.TypeName,
        defaultValue = p.DefaultValue,
        isOptional = p.IsOptional,
        isOut = p.IsOut,
        isRef = p.IsRef,
        isIn = p.IsIn,
        isParams = p.IsParams,
        attributes = p.CustomAttributes
    };

    private static ConstructorInfo? FindConstructor(Type type, string? name, StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        if (string.Equals(name, ".cctor", comparison) || string.Equals(name, "cctor", comparison))
            return type.GetConstructors(AllMemberFlags).FirstOrDefault(c => c.IsStatic);

        var simpleTypeName = StripGenericArity(type.Name);
        if (string.Equals(name, ".ctor", comparison)
            || string.Equals(name, "ctor", comparison)
            || string.Equals(name, type.Name, comparison)
            || string.Equals(name, simpleTypeName, comparison))
        {
            return type.GetConstructors(AllMemberFlags).FirstOrDefault(c => !c.IsStatic);
        }

        return null;
    }

    private static string StripGenericArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick > 0 ? name[..tick] : name;
    }
}
