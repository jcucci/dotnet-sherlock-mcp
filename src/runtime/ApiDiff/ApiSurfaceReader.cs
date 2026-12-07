using System.Globalization;
using System.Reflection;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Runtime.ApiDiff;

internal static class ApiSurfaceReader
{
    private const BindingFlags DeclaredMembers =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private const string ExtensionAttributeName = "System.Runtime.CompilerServices.ExtensionAttribute";
    private const string IsByRefLikeAttributeName = "System.Runtime.CompilerServices.IsByRefLikeAttribute";
    private const string IsReadOnlyAttributeName = "System.Runtime.CompilerServices.IsReadOnlyAttribute";
    private const string IsUnmanagedAttributeName = "System.Runtime.CompilerServices.IsUnmanagedAttribute";
    private const string RequiredMemberAttributeName = "System.Runtime.CompilerServices.RequiredMemberAttribute";
    private const string SetsRequiredMembersAttributeName = "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute";
    private const string RequiresLocationAttributeName = "System.Runtime.CompilerServices.RequiresLocationAttribute";
    private const string ParamArrayAttributeName = "System.ParamArrayAttribute";
    private const string ParamCollectionAttributeName = "System.Runtime.CompilerServices.ParamCollectionAttribute";
    private const string DecimalConstantAttributeName = "System.Runtime.CompilerServices.DecimalConstantAttribute";
    private const string IsExternalInitTypeName = "System.Runtime.CompilerServices.IsExternalInit";

    public static IReadOnlyDictionary<string, ApiTypeSurface> Read(
        IEnumerable<Type> types, string? namespacePrefix, ICollection<string> warnings, CancellationToken cancellationToken)
    {
        var surfaces = new Dictionary<string, ApiTypeSurface>(StringComparer.Ordinal);
        var declaredIdentities = new Dictionary<Type, Dictionary<string, ApiInheritedMember>>();
        var requiredCache = new Dictionary<Type, bool>();
        foreach (var type in types)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!MatchesNamespace(type, namespacePrefix)) continue;
            var visibility = TypeVisibility(type);
            if (visibility == ApiVisibility.None) continue;

            var surface = ReadType(type, visibility, declaredIdentities, requiredCache, warnings);
            if (surface.Members == null)
                warnings.Add($"Members of {surface.DisplayName} could not be read (unresolved dependency); member changes were not compared.");
            surfaces[surface.Key] = surface;
        }
        return surfaces;
    }

    internal static int TypeVisibility(Type type, HashSet<Type>? visiting = null)
    {
        if (IsCompilerGenerated(type.Name)) return ApiVisibility.None;
        if (!type.IsNested) return type.IsPublic ? ApiVisibility.Public : ApiVisibility.None;

        var outer = TypeVisibility(type.DeclaringType!, visiting);
        if (outer == ApiVisibility.None) return ApiVisibility.None;

        var own = type.IsNestedPublic ? ApiVisibility.Public
            : (type.IsNestedFamily || type.IsNestedFamORAssem) && IsExternallyExtensible(type.DeclaringType!, visiting) ? ApiVisibility.Protected
            : ApiVisibility.None;
        return Math.Min(outer, own);
    }

    internal static string IdentityName(Type type)
    {
        if (type.IsByRef) return IdentityName(type.GetElementType()!) + "&";
        if (type.IsPointer) return IdentityName(type.GetElementType()!) + "*";
        if (type.IsArray)
        {
            var rank = type.GetArrayRank();
            return IdentityName(type.GetElementType()!) + (rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]");
        }
        if (type.IsGenericParameter)
            return (type.DeclaringMethod != null ? "!!" : "!") + type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var definition = type.GetGenericTypeDefinition();
            return $"{definition.FullName ?? definition.Name}<{string.Join(",", type.GetGenericArguments().Select(IdentityName))}>";
        }
        return type.FullName ?? type.Name;
    }

    internal static bool IsInitAccessorSafe(MethodInfo setter)
    {
        try
        {
            return IsInitAccessor(setter);
        }
        catch (Exception ex) when (IsMetadataResolutionException(ex))
        {
            return false;
        }
    }

    internal static ApiParameter ReadParameter(ParameterInfo parameter, bool isLast)
    {
        var paramType = parameter.ParameterType;
        var isByRef = paramType.IsByRef;
        IReadOnlyList<CustomAttributeData>? attrs = null;
        if (isByRef || isLast)
            attrs = AttributeUtils.GetCustomAttributesDataSafe(parameter);

        var modifier = ParameterModifier(parameter, isByRef, attrs);
        var isParams = isLast && attrs != null && AttributeUtils.HasAnyAttribute(attrs, ParamArrayAttributeName, ParamCollectionAttributeName);
        var isOptional = parameter.IsOptional;
        var defaultValue = isOptional && parameter.HasDefaultValue
            ? MemberAnalysisService.FormatDefaultLiteral(SafeRawDefaultValue(parameter), paramType)
            : null;
        return new ApiParameter(parameter.Name ?? "param", modifier, isParams, isOptional, defaultValue);
    }

    private static bool MatchesNamespace(Type type, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return true;
        var ns = type.Namespace ?? string.Empty;
        return ns.Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCompilerGenerated(string name) => name.Contains('<') || name.Contains('>');

    private static bool IsMetadataResolutionException(Exception ex) =>
        ex is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException;

    private static ApiTypeSurface ReadType(
        Type type,
        int visibility,
        Dictionary<Type, Dictionary<string, ApiInheritedMember>> declaredIdentities,
        Dictionary<Type, bool> requiredCache,
        ICollection<string> warnings)
    {
        var displayName = Safe(() => TypeNameFormatter.FriendlyFullName(type), type.FullName ?? type.Name, warnings, type.FullName ?? type.Name, "type name");
        var typeAttributes = AttributeUtils.GetCustomAttributesDataSafe(type);

        var rawUnionCases = CompilerTypeShapes.UnionCases(type, typeAttributes);
        if (rawUnionCases == null && CompilerTypeShapes.HasUnionAttribute(typeAttributes))
            warnings.Add($"Could not read union cases for {displayName} (unresolved dependency).");
        var unionCases = Safe(() => References(rawUnionCases), null, warnings, displayName, "union cases");

        var rawClosedDerived = CompilerTypeShapes.ClosedDerivedTypes(typeAttributes);
        if (rawClosedDerived == null && CompilerTypeShapes.HasClosedAttribute(typeAttributes))
            warnings.Add($"Could not read closed derived types for {displayName} (unresolved dependency).");
        var closedDerived = Safe(() => References(rawClosedDerived), null, warnings, displayName, "closed derived types");

        var kind = unionCases != null ? "union" : Safe(() => KindOf(type), "class", warnings, displayName, "type kind");
        var isClass = kind == "class";
        var isStruct = kind == "struct";
        var isEnum = kind == "enum";
        var isClosed = isClass && closedDerived != null;
        var isStatic = isClass && type.IsAbstract && type.IsSealed;
        var isSealed = isClass && type.IsSealed && !isStatic;
        var isAbstract = isClass && type.IsAbstract && !isStatic;
        var isRefStruct = isStruct && AttributeUtils.FindAttribute(typeAttributes, IsByRefLikeAttributeName) != null;
        var isReadOnlyStruct = isStruct && AttributeUtils.FindAttribute(typeAttributes, IsReadOnlyAttributeName) != null;
        var hasDeclaredRequired = AttributeUtils.FindAttribute(typeAttributes, RequiredMemberAttributeName) != null;
        var hasRequiredMembers = hasDeclaredRequired || (isClass && HasInheritedRequiredMembers(type, requiredCache, warnings, displayName));
        requiredCache[type] = hasRequiredMembers;

        var exposesProtected = isClass && !isStatic && IsExternallyExtensible(type, warnings: warnings, preloadedAttributes: typeAttributes);
        var isExtensible = exposesProtected && !isClosed;
        var hasPublicConstructor = isClass && !isStatic && !isAbstract && !isClosed
            && Safe(() => HasPublicConstructor(type), false, warnings, displayName, "constructors");

        string? enumUnderlyingType = null;
        string? enumUnderlyingTypeDisplay = null;
        if (isEnum)
        {
            var underlying = Safe(() => type.GetEnumUnderlyingType(), null, warnings, displayName, "enum underlying type");
            if (underlying != null)
            {
                enumUnderlyingType = IdentityName(underlying);
                enumUnderlyingTypeDisplay = TypeNameFormatter.FriendlyName(underlying);
            }
        }

        var (constraints, allowByRefLike, genericVariances) = Safe(
            () => TypeGenericInfo(type),
            (new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<int, ApiGenericVariance>()),
            warnings, displayName, "generic parameters");

        var members = Safe<IReadOnlyDictionary<string, ApiMemberSurface>?>(
            () => ReadMembers(type, displayName, isStatic, hasDeclaredRequired, hasRequiredMembers, hidesProtected: !exposesProtected, hidesConstructors: isClosed, warnings),
            null);

        var lazyInherited = new Lazy<IReadOnlyDictionary<string, ApiInheritedMember>?>(() =>
            Safe<IReadOnlyDictionary<string, ApiInheritedMember>?>(() => InheritedMembers(type, declaredIdentities, warnings), null, warnings, displayName, "inherited members"));

        return new ApiTypeSurface(
            Key: type.FullName ?? type.Name,
            DisplayName: displayName,
            Kind: kind,
            Visibility: visibility,
            IsSealed: isSealed,
            IsAbstract: isAbstract,
            IsStatic: isStatic,
            IsExtensible: isExtensible,
            ExposesProtected: exposesProtected,
            HasPublicConstructor: hasPublicConstructor,
            HasRequiredMembers: hasRequiredMembers,
            IsRefStruct: isRefStruct,
            IsReadOnlyStruct: isReadOnlyStruct,
            EnumUnderlyingType: enumUnderlyingType,
            EnumUnderlyingTypeDisplay: enumUnderlyingTypeDisplay,
            UnionCases: unionCases,
            ClosedDerivedTypes: isClosed ? closedDerived : null,
            BaseTypes: Safe<IReadOnlyList<string>?>(() => BaseChain(type), null, warnings, displayName, "base types"),
            Interfaces: Safe<IReadOnlyList<string>?>(() => Interfaces(type, displayName, warnings), null, warnings, displayName, "interfaces"),
            Constraints: constraints,
            AllowByRefLike: allowByRefLike,
            GenericVariances: genericVariances,
            Signature: $"{ApiVisibility.Name(visibility)} {TypeModifiers(isStatic, isSealed, isAbstract, isClosed, isReadOnlyStruct, isRefStruct)}{kind} {displayName}{CaseList(unionCases)}",
            Members: members,
            LazyInheritedMembers: lazyInherited);
    }

    private static bool HasInheritedRequiredMembers(
        Type type, Dictionary<Type, bool> requiredCache, ICollection<string> warnings, string displayName)
    {
        try
        {
            for (var current = type.BaseType; current != null && current.FullName != "System.Object"; current = current.BaseType)
            {
                if (requiredCache.TryGetValue(current, out var cached))
                {
                    if (cached) return true;
                    continue;
                }
                var declared = AttributeUtils.HasAttribute(current, RequiredMemberAttributeName);
                requiredCache[current] = declared;
                if (declared) return true;
            }
            return false;
        }
        catch (Exception ex) when (IsMetadataResolutionException(ex))
        {
            warnings.Add($"Could not read inherited required members for {displayName} (unresolved dependency).");
            return false;
        }
    }

    private static string KindOf(Type type)
    {
        if (type.IsEnum) return "enum";
        if (type.IsInterface) return "interface";
        if (type.IsValueType) return "struct";
        if (type.BaseType?.FullName == "System.MulticastDelegate") return "delegate";
        return "class";
    }

    private static string TypeModifiers(bool isStatic, bool isSealed, bool isAbstract, bool isClosed, bool isReadOnlyStruct, bool isRefStruct)
    {
        if (isReadOnlyStruct || isRefStruct)
            return $"{(isReadOnlyStruct ? "readonly " : string.Empty)}{(isRefStruct ? "ref " : string.Empty)}";
        return isStatic ? "static " : isSealed ? "sealed " : isClosed ? "closed " : isAbstract ? "abstract " : string.Empty;
    }

    private static string CaseList(IReadOnlyList<ApiTypeReference>? unionCases) =>
        unionCases == null ? string.Empty : $"({string.Join(", ", unionCases.Select(c => c.Display))})";

    private static List<ApiTypeReference>? References(Type[]? types) =>
        types?.Select(t => new ApiTypeReference(IdentityName(t), TypeNameFormatter.FriendlyFullName(t))).ToList();

    private static bool IsExternallyExtensible(
        Type type,
        HashSet<Type>? visiting = null,
        ICollection<string>? warnings = null,
        IReadOnlyList<CustomAttributeData>? preloadedAttributes = null)
    {
        if (!type.IsClass || type.IsSealed) return false;
        visiting ??= [];
        if (!visiting.Add(type)) return false;
        try
        {
            if (TypeVisibility(type, visiting) == ApiVisibility.None) return false;
            var attributes = preloadedAttributes ?? AttributeUtils.GetCustomAttributesDataSafe(type);
            var derived = CompilerTypeShapes.ClosedDerivedTypes(attributes);
            if (derived != null)
                return derived.Any(d => IsExternallyExtensible(d, visiting, warnings));
            if (CompilerTypeShapes.HasClosedAttribute(attributes))
                return false;
            return Safe(() => HasAccessibleConstructor(type), false, warnings, type.FullName ?? type.Name, "constructors");
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    private static bool HasAccessibleConstructor(Type type) =>
        type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Any(c => c.IsPublic || c.IsFamily || c.IsFamilyOrAssembly);

    private static bool HasPublicConstructor(Type type) =>
        type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Length > 0;

    private static bool IsTypeVisible(Type type)
    {
        while (type.IsArray || type.IsByRef || type.IsPointer)
            type = type.GetElementType()!;
        if (type.IsGenericParameter) return true;
        if (TypeVisibility(type) == ApiVisibility.None) return false;
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
            return type.GetGenericArguments().All(IsTypeVisible);
        return true;
    }

    private static List<string> BaseChain(Type type) => BaseTypes(type).Select(IdentityName).ToList();

    private static IEnumerable<Type> BaseTypes(Type type)
    {
        for (var current = type.BaseType; current != null && current.FullName != "System.Object"; current = current.BaseType)
            yield return current;
    }

    private static IEnumerable<Type> InheritedSources(Type type)
    {
        if (type.IsInterface)
        {
            foreach (var iface in type.GetInterfaces())
                yield return iface;
            yield break;
        }
        for (var current = type.BaseType; current != null; current = current.BaseType)
            yield return current;
    }

    private static Dictionary<string, ApiInheritedMember> InheritedMembers(
        Type type,
        Dictionary<Type, Dictionary<string, ApiInheritedMember>> declaredIdentities,
        ICollection<string> warnings)
    {
        var inherited = new Dictionary<string, ApiInheritedMember>(StringComparer.Ordinal);
        foreach (var source in InheritedSources(type))
        {
            foreach (var (identity, member) in DeclaredIdentities(source, declaredIdentities, warnings))
            {
                if (inherited.TryGetValue(identity, out var existing))
                {
                    if (existing.IsOverride && member.Kind == "property")
                    {
                        inherited[identity] = existing with
                        {
                            GetterVisibility = Math.Max(existing.GetterVisibility, member.GetterVisibility),
                            SetterVisibility = Math.Max(existing.SetterVisibility, member.SetterVisibility),
                            IsInitOnly = existing.SetterVisibility > ApiVisibility.None ? existing.IsInitOnly : member.IsInitOnly
                        };
                    }
                }
                else
                {
                    inherited[identity] = member;
                }
            }
        }
        return inherited;
    }

    private static Dictionary<string, ApiInheritedMember> DeclaredIdentities(
        Type type,
        Dictionary<Type, Dictionary<string, ApiInheritedMember>> declaredIdentities,
        ICollection<string> warnings)
    {
        if (declaredIdentities.TryGetValue(type, out var known)) return known;
        var identities = new Dictionary<string, ApiInheritedMember>(StringComparer.Ordinal);
        var hasRequired = AttributeUtils.HasAttribute(type, RequiredMemberAttributeName);
        MemberInfo[] members;
        try
        {
            members = type.GetMembers(DeclaredMembers);
        }
        catch (Exception ex) when (IsMetadataResolutionException(ex))
        {
            warnings.Add($"Inherited members of {type.FullName ?? type.Name} could not be read (unresolved dependency).");
            declaredIdentities[type] = identities;
            return identities;
        }

        foreach (var member in members)
        {
            try
            {
                if (IdentityOf(member, hasRequired) is { } entry)
                    identities.TryAdd(entry.Identity, entry.Member);
            }
            catch (Exception ex) when (IsMetadataResolutionException(ex))
            {
                warnings.Add($"Inherited member {type.FullName ?? type.Name}.{member.Name} could not be read (unresolved dependency); it was skipped.");
            }
        }
        declaredIdentities[type] = identities;
        return identities;
    }

    private static (string Identity, ApiInheritedMember Member)? IdentityOf(MemberInfo member, bool typeHasRequired)
    {
        switch (member)
        {
            case MethodInfo method when !MemberAnalysisService.IsAccessorMethod(method) && !IsCompilerGenerated(method.Name):
            {
                var visibility = MemberVisibility(method, hidesProtected: false);
                if (visibility == ApiVisibility.None) return null;
                var parameters = method.GetParameters();
                var (constraints, allowByRefLike) = MethodConstraints(method);
                return (
                    MethodIdentity(method, parameters),
                    new ApiInheritedMember(
                        Kind: "method",
                        Visibility: visibility,
                        ValueType: IdentityName(method.ReturnType),
                        IsStatic: method.IsStatic,
                        IsVirtual: method.IsVirtual && !method.IsFinal,
                        IsAbstract: method.IsAbstract,
                        IsOverride: IsOverride(method),
                        IsReadOnly: false,
                        IsConst: false,
                        IsRequired: false,
                        GetterVisibility: ApiVisibility.None,
                        SetterVisibility: ApiVisibility.None,
                        IsInitOnly: false,
                        Parameters: ReadParameters(parameters),
                        Constraints: constraints,
                        AllowByRefLike: allowByRefLike));
            }
            case PropertyInfo property:
            {
                var getter = property.GetGetMethod(true);
                var setter = property.GetSetMethod(true);
                var getterVisibility = MemberVisibility(getter, hidesProtected: false);
                var setterVisibility = MemberVisibility(setter, hidesProtected: false);
                var visibility = Math.Max(getterVisibility, setterVisibility);
                if (visibility == ApiVisibility.None) return null;
                var primary = ApiSignatureFormatter.SelectMostAccessible(getter, setter)!;
                var indexParameters = property.GetIndexParameters();
                var isRequired = typeHasRequired && AttributeUtils.HasAttribute(property, RequiredMemberAttributeName);
                return (
                    PropertyIdentity(property, indexParameters),
                    new ApiInheritedMember(
                        Kind: "property",
                        Visibility: visibility,
                        ValueType: IdentityName(property.PropertyType),
                        IsStatic: primary.IsStatic,
                        IsVirtual: primary.IsVirtual && !primary.IsFinal,
                        IsAbstract: primary.IsAbstract,
                        IsOverride: IsOverride(primary),
                        IsReadOnly: false,
                        IsConst: false,
                        IsRequired: isRequired,
                        GetterVisibility: getterVisibility,
                        SetterVisibility: setterVisibility,
                        IsInitOnly: setter != null && IsInitAccessorSafe(setter),
                        Parameters: ReadParameters(indexParameters),
                        Constraints: null,
                        AllowByRefLike: null));
            }
            case FieldInfo field when !field.IsSpecialName && !IsCompilerGenerated(field.Name):
            {
                var visibility = FieldVisibility(field, hidesProtected: false);
                if (visibility == ApiVisibility.None) return null;
                var (isConst, isReadOnly, _) = ReadFieldConstState(field);
                var isRequired = typeHasRequired && AttributeUtils.HasAttribute(field, RequiredMemberAttributeName);
                return (
                    FieldIdentity(field),
                    new ApiInheritedMember(
                        Kind: "field",
                        Visibility: visibility,
                        ValueType: IdentityName(field.FieldType),
                        IsStatic: field.IsStatic,
                        IsVirtual: false,
                        IsAbstract: false,
                        IsOverride: false,
                        IsReadOnly: isReadOnly,
                        IsConst: isConst,
                        IsRequired: isRequired,
                        GetterVisibility: ApiVisibility.None,
                        SetterVisibility: ApiVisibility.None,
                        IsInitOnly: false,
                        Parameters: [],
                        Constraints: null,
                        AllowByRefLike: null));
            }
            case EventInfo eventInfo:
            {
                var adder = eventInfo.GetAddMethod(true);
                var visibility = MemberVisibility(adder, hidesProtected: false);
                if (visibility == ApiVisibility.None) return null;
                var handler = eventInfo.EventHandlerType is { } handlerType ? IdentityName(handlerType) : null;
                return (
                    EventIdentity(eventInfo),
                    new ApiInheritedMember(
                        Kind: "event",
                        Visibility: visibility,
                        ValueType: handler,
                        IsStatic: adder!.IsStatic,
                        IsVirtual: adder.IsVirtual && !adder.IsFinal,
                        IsAbstract: adder.IsAbstract,
                        IsOverride: IsOverride(adder),
                        IsReadOnly: false,
                        IsConst: false,
                        IsRequired: false,
                        GetterVisibility: ApiVisibility.None,
                        SetterVisibility: ApiVisibility.None,
                        IsInitOnly: false,
                        Parameters: [],
                        Constraints: null,
                        AllowByRefLike: null));
            }
            default:
                return null;
        }
    }

    private static string MethodIdentity(MethodInfo method, ParameterInfo[] parameters)
    {
        var arity = method.IsGenericMethodDefinition ? method.GetGenericArguments().Length : 0;
        var conversionSuffix = method.Name is "op_Implicit" or "op_Explicit" or "op_CheckedExplicit"
            ? $"->{IdentityName(method.ReturnType)}"
            : string.Empty;
        return $"method:{method.Name}`{arity}({ParameterIdentity(parameters)}){conversionSuffix}";
    }

    private static string PropertyIdentity(PropertyInfo property, ParameterInfo[] indexParameters) =>
        $"property:{property.Name}[{ParameterIdentity(indexParameters)}]";

    private static string FieldIdentity(FieldInfo field) => $"field:{field.Name}";

    private static string EventIdentity(EventInfo eventInfo) => $"event:{eventInfo.Name}";

    private static string[] Interfaces(Type type, string displayName, ICollection<string> warnings)
    {
        var visible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var iface in type.GetInterfaces())
        {
            try
            {
                if (IsTypeVisible(iface))
                    visible.Add(IdentityName(iface));
            }
            catch (Exception ex) when (IsMetadataResolutionException(ex))
            {
                warnings.Add($"Could not read interface {iface.FullName ?? iface.Name} for {displayName} (unresolved dependency); it was skipped.");
            }
        }
        return visible.Order(StringComparer.Ordinal).ToArray();
    }

    private static (Dictionary<string, string> Constraints, Dictionary<string, string> AllowByRefLike, Dictionary<int, ApiGenericVariance> Variances)
        TypeGenericInfo(Type type)
    {
        var constraints = new Dictionary<string, string>(StringComparer.Ordinal);
        var allowByRefLike = new Dictionary<string, string>(StringComparer.Ordinal);
        var variances = new Dictionary<int, ApiGenericVariance>();
        if (!type.IsGenericTypeDefinition) return (constraints, allowByRefLike, variances);

        foreach (var parameter in type.GetGenericArguments().Where(parameter => parameter.DeclaringType == type))
        {
            var pos = parameter.GenericParameterPosition;
            var attributes = parameter.GenericParameterAttributes;
            var variance = (attributes & GenericParameterAttributes.Covariant) != 0 ? "out"
                : (attributes & GenericParameterAttributes.Contravariant) != 0 ? "in"
                : string.Empty;
            variances[pos] = new ApiGenericVariance(parameter.Name, variance);

            if ((attributes & GenericParameterAttributes.AllowByRefLike) != 0)
                allowByRefLike[$"!{pos}"] = $"{parameter.Name} : allows ref struct";

            foreach (var (key, display) in ConstraintTokens(parameter))
                constraints[$"!{pos}:{key}"] = $"{parameter.Name} : {display}";
        }
        return (constraints, allowByRefLike, variances);
    }

    private static IEnumerable<(string Key, string Display)> ConstraintTokens(Type parameter)
    {
        var attributes = parameter.GenericParameterAttributes;
        if ((attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0)
            yield return ("class", "class");
        if ((attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0)
        {
            if (AttributeUtils.HasAttribute(parameter, IsUnmanagedAttributeName))
                yield return ("unmanaged", "unmanaged");
            else
                yield return ("struct", "struct");
        }
        else if ((attributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0)
        {
            yield return ("new()", "new()");
        }
        foreach (var constraint in parameter.GetGenericParameterConstraints())
            if (constraint.FullName != "System.ValueType")
                yield return (IdentityName(constraint), TypeNameFormatter.FriendlyFullName(constraint));
    }

    private static Dictionary<string, ApiMemberSurface> ReadMembers(
        Type type,
        string typeDisplayName,
        bool isStaticType,
        bool hasDeclaredRequired,
        bool hasAnyRequired,
        bool hidesProtected,
        bool hidesConstructors,
        ICollection<string> warnings)
    {
        var members = new Dictionary<string, ApiMemberSurface>(StringComparer.Ordinal);
        var extensions = ExtensionMemberReader.Read(type);
        foreach (var member in type.GetMembers(DeclaredMembers))
        {
            try
            {
                var surface = member switch
                {
                    ConstructorInfo when hidesConstructors => null,
                    ConstructorInfo constructor => ReadConstructor(constructor, hasAnyRequired, hidesProtected),
                    MethodInfo method when extensions.ForImplementation(method) is { } extension =>
                        ReadExtensionMethod(method, extension, hidesProtected, warnings, typeDisplayName),
                    MethodInfo method => ReadMethod(method, isStaticType, hidesProtected, warnings, typeDisplayName),
                    PropertyInfo property => ReadProperty(property, hasDeclaredRequired, hidesProtected, warnings, typeDisplayName),
                    FieldInfo field => ReadField(field, hasDeclaredRequired, hidesProtected),
                    EventInfo eventInfo => ReadEvent(eventInfo, hidesProtected),
                    _ => null
                };
                if (surface != null) members[surface.Identity] = surface;
            }
            catch (Exception ex) when (IsMetadataResolutionException(ex))
            {
                warnings.Add($"Member {typeDisplayName}.{member.Name} could not be read (unresolved dependency); it was skipped.");
            }
        }
        foreach (var extension in extensions.Members)
        {
            if (extension.Skeleton is not PropertyInfo property) continue;
            try
            {
                if (ReadExtensionProperty(property, extension, hidesProtected, warnings, typeDisplayName) is { } surface)
                    members[surface.Identity] = surface;
            }
            catch (Exception ex) when (IsMetadataResolutionException(ex))
            {
                warnings.Add($"Member {typeDisplayName}.{property.Name} could not be read (unresolved dependency); it was skipped.");
            }
        }
        return members;
    }

    private static ApiMemberSurface? ReadExtensionMethod(
        MethodInfo implementation,
        ExtensionMember extension,
        bool hidesProtected,
        ICollection<string> warnings,
        string typeDisplayName)
    {
        if (extension.Skeleton is not MethodInfo) return null;
        var surface = ReadMethod(implementation, isStaticType: true, hidesProtected, warnings, typeDisplayName, extension);
        if (surface == null) return null;

        var kind = extension.IsStatic ? ApiExtensionKind.Static : ApiExtensionKind.Instance;
        var receiver = extension.IsStatic
            ? IdentityName(extension.Receiver.Type)
            : surface.ExtensionReceiver;
        return surface with
        {
            Extension = extension,
            ExtensionKind = kind,
            ExtensionReceiver = receiver
        };
    }

    private static ApiMemberSurface? ReadExtensionProperty(
        PropertyInfo skeleton,
        ExtensionMember extension,
        bool hidesProtected,
        ICollection<string> warnings,
        string typeDisplayName)
    {
        var surface = ReadProperty(skeleton, typeHasRequired: false, hidesProtected, warnings, typeDisplayName);
        if (surface == null) return null;
        var (constraints, allowByRefLike) = ParameterConstraints(extension.Receiver.TypeParameters, "!");
        var staticPrefix = extension.IsStatic ? "static:" : string.Empty;
        var receiverIdentity = IdentityName(extension.Receiver.Type);
        return surface with
        {
            Identity = $"extension({staticPrefix}{receiverIdentity}):{surface.Identity}",
            Extension = extension,
            ExtensionKind = extension.IsStatic ? ApiExtensionKind.Static : ApiExtensionKind.Instance,
            ExtensionReceiver = receiverIdentity,
            ReceiverModifier = extension.Receiver.Modifier,
            Constraints = constraints,
            AllowByRefLike = allowByRefLike
        };
    }

    private static (Dictionary<string, string> Constraints, Dictionary<string, string> AllowByRefLike) MethodConstraints(MethodInfo method) =>
        method.IsGenericMethodDefinition ? ParameterConstraints(method.GetGenericArguments(), "!!") : ([], []);

    private static (Dictionary<string, string> Constraints, Dictionary<string, string> AllowByRefLike) ParameterConstraints(
        IEnumerable<Type> parameters, string prefix)
    {
        var constraints = new Dictionary<string, string>(StringComparer.Ordinal);
        var allowByRefLike = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            var pos = parameter.GenericParameterPosition;
            if ((parameter.GenericParameterAttributes & GenericParameterAttributes.AllowByRefLike) != 0)
                allowByRefLike[$"{prefix}{pos}"] = $"{parameter.Name} : allows ref struct";
            foreach (var (key, display) in ConstraintTokens(parameter))
                constraints[$"{prefix}{pos}:{key}"] = $"{parameter.Name} : {display}";
        }
        return (constraints, allowByRefLike);
    }

    private static int MemberVisibility(MethodBase? method, bool hidesProtected) => method switch
    {
        null => ApiVisibility.None,
        { IsPublic: true } => ApiVisibility.Public,
        { IsFamily: true } or { IsFamilyOrAssembly: true } => hidesProtected ? ApiVisibility.None : ApiVisibility.Protected,
        _ => ApiVisibility.None
    };

    private static int FieldVisibility(FieldInfo field, bool hidesProtected) => field switch
    {
        { IsPublic: true } => ApiVisibility.Public,
        { IsFamily: true } or { IsFamilyOrAssembly: true } => hidesProtected ? ApiVisibility.None : ApiVisibility.Protected,
        _ => ApiVisibility.None
    };

    private static bool IsOverride(MethodInfo? method) =>
        method is { IsVirtual: true } && (method.Attributes & MethodAttributes.NewSlot) == 0 && method.DeclaringType?.IsInterface != true;

    private static ApiMemberSurface? ReadConstructor(ConstructorInfo constructor, bool typeHasRequired, bool hidesProtected)
    {
        if (constructor.IsStatic) return null;
        var visibility = MemberVisibility(constructor, hidesProtected);
        if (visibility == ApiVisibility.None) return null;

        var parameters = constructor.GetParameters();
        var setsRequired = typeHasRequired && AttributeUtils.HasAttribute(constructor, SetsRequiredMembersAttributeName);
        return new ApiMemberSurface(
            Identity: $"ctor:({ParameterIdentity(parameters)})",
            Kind: "constructor",
            Name: ".ctor",
            Source: constructor,
            Extension: null,
            Visibility: visibility,
            ValueType: null,
            IsStatic: false,
            IsVirtual: false,
            IsAbstract: false,
            IsOverride: false,
            IsSealed: false,
            IsReadOnly: false,
            IsConst: false,
            IsRequired: false,
            SetsRequiredMembers: setsRequired,
            ConstantValue: null,
            GetterVisibility: ApiVisibility.None,
            SetterVisibility: ApiVisibility.None,
            IsInitOnly: false,
            ExtensionKind: ApiExtensionKind.None,
            ExtensionReceiver: null,
            ReceiverModifier: null,
            Parameters: ReadParameters(parameters));
    }

    private static ApiMemberSurface? ReadMethod(
        MethodInfo method,
        bool isStaticType,
        bool hidesProtected,
        ICollection<string> warnings,
        string typeDisplayName,
        ExtensionMember? extension = null)
    {
        if (MemberAnalysisService.IsAccessorMethod(method) || IsCompilerGenerated(method.Name)) return null;
        var visibility = MemberVisibility(method, hidesProtected);
        if (visibility == ApiVisibility.None) return null;

        var parameters = method.GetParameters();
        var isOverride = IsOverride(method);
        var isSealed = isOverride && method.IsFinal;
        var extensionKind = ApiExtensionKind.None;
        string? extensionReceiver = null;
        if (extension == null && isStaticType && method.IsStatic && parameters.Length > 0 && AttributeUtils.HasAttribute(method, ExtensionAttributeName))
        {
            extensionKind = ApiExtensionKind.Instance;
            extensionReceiver = IdentityName(parameters[0].ParameterType);
        }
        else if (extension != null && !extension.IsStatic && parameters.Length > 0)
        {
            extensionKind = ApiExtensionKind.Instance;
            extensionReceiver = IdentityName(parameters[0].ParameterType);
        }

        var (constraints, allowByRefLike) = Safe(
            () => MethodConstraints(method),
            (new Dictionary<string, string>(), new Dictionary<string, string>()),
            warnings, $"{typeDisplayName}.{method.Name}", "generic constraints");

        return new ApiMemberSurface(
            Identity: MethodIdentity(method, parameters),
            Kind: "method",
            Name: method.Name,
            Source: method,
            Extension: extension,
            Visibility: visibility,
            ValueType: IdentityName(method.ReturnType),
            IsStatic: method.IsStatic,
            IsVirtual: method.IsVirtual && !method.IsFinal,
            IsAbstract: method.IsAbstract,
            IsOverride: isOverride,
            IsSealed: isSealed,
            IsReadOnly: false,
            IsConst: false,
            IsRequired: false,
            SetsRequiredMembers: false,
            ConstantValue: null,
            GetterVisibility: ApiVisibility.None,
            SetterVisibility: ApiVisibility.None,
            IsInitOnly: false,
            ExtensionKind: extensionKind,
            ExtensionReceiver: extensionReceiver,
            ReceiverModifier: null,
            Parameters: ReadParameters(parameters),
            Constraints: constraints,
            AllowByRefLike: allowByRefLike);
    }

    private static ApiMemberSurface? ReadProperty(
        PropertyInfo property,
        bool typeHasRequired,
        bool hidesProtected,
        ICollection<string> warnings,
        string typeDisplayName)
    {
        var getter = property.GetGetMethod(true);
        var setter = property.GetSetMethod(true);
        var getterVisibility = MemberVisibility(getter, hidesProtected);
        var setterVisibility = MemberVisibility(setter, hidesProtected);
        var visibility = Math.Max(getterVisibility, setterVisibility);
        if (visibility == ApiVisibility.None) return null;

        var primary = ApiSignatureFormatter.SelectMostAccessible(getter, setter)!;
        var indexParameters = property.GetIndexParameters();
        var isOverride = IsOverride(primary);
        var isSealed = isOverride && primary.IsFinal;
        var isRequired = typeHasRequired && AttributeUtils.HasAttribute(property, RequiredMemberAttributeName);
        var isInitOnly = setter != null && Safe(() => IsInitAccessor(setter), false, warnings, $"{typeDisplayName}.{property.Name}", "init-only modifier");

        return new ApiMemberSurface(
            Identity: PropertyIdentity(property, indexParameters),
            Kind: "property",
            Name: property.Name,
            Source: property,
            Extension: null,
            Visibility: visibility,
            ValueType: IdentityName(property.PropertyType),
            IsStatic: primary.IsStatic,
            IsVirtual: primary.IsVirtual && !primary.IsFinal,
            IsAbstract: primary.IsAbstract,
            IsOverride: isOverride,
            IsSealed: isSealed,
            IsReadOnly: false,
            IsConst: false,
            IsRequired: isRequired,
            SetsRequiredMembers: false,
            ConstantValue: null,
            GetterVisibility: getterVisibility,
            SetterVisibility: setterVisibility,
            IsInitOnly: isInitOnly,
            ExtensionKind: ApiExtensionKind.None,
            ExtensionReceiver: null,
            ReceiverModifier: null,
            Parameters: ReadParameters(indexParameters));
    }

    private static ApiMemberSurface? ReadField(FieldInfo field, bool typeHasRequired, bool hidesProtected)
    {
        if (field.IsSpecialName || IsCompilerGenerated(field.Name)) return null;
        var visibility = FieldVisibility(field, hidesProtected);
        if (visibility == ApiVisibility.None) return null;

        var (isConst, isReadOnly, constantValue) = ReadFieldConstState(field);
        var isRequired = typeHasRequired && AttributeUtils.HasAttribute(field, RequiredMemberAttributeName);
        return new ApiMemberSurface(
            Identity: FieldIdentity(field),
            Kind: "field",
            Name: field.Name,
            Source: field,
            Extension: null,
            Visibility: visibility,
            ValueType: IdentityName(field.FieldType),
            IsStatic: field.IsStatic,
            IsVirtual: false,
            IsAbstract: false,
            IsOverride: false,
            IsSealed: false,
            IsReadOnly: isReadOnly,
            IsConst: isConst,
            IsRequired: isRequired,
            SetsRequiredMembers: false,
            ConstantValue: constantValue,
            GetterVisibility: ApiVisibility.None,
            SetterVisibility: ApiVisibility.None,
            IsInitOnly: false,
            ExtensionKind: ApiExtensionKind.None,
            ExtensionReceiver: null,
            ReceiverModifier: null,
            Parameters: []);
    }

    private static (bool IsConst, bool IsReadOnly, string? ConstantValue) ReadFieldConstState(FieldInfo field)
    {
        if (field.IsLiteral && !field.IsInitOnly)
        {
            object? raw = null;
            try { raw = field.GetRawConstantValue(); }
            catch { }
            return (true, false, raw is null ? null : Convert.ToString(raw, CultureInfo.InvariantCulture));
        }

        if (field.IsStatic && field.IsInitOnly && field.FieldType.FullName == "System.Decimal"
            && TryReadDecimalConstant(field, out var decimalValue))
        {
            return (true, false, decimalValue);
        }

        return (false, field.IsInitOnly, null);
    }

    private static bool TryReadDecimalConstant(FieldInfo field, out string? value)
    {
        value = null;
        var attr = AttributeUtils.FindAttribute(AttributeUtils.GetCustomAttributesDataSafe(field), DecimalConstantAttributeName);
        if (attr == null || attr.ConstructorArguments.Count != 5) return false;
        try
        {
            var scale = Convert.ToByte(attr.ConstructorArguments[0].Value, CultureInfo.InvariantCulture);
            var sign = Convert.ToByte(attr.ConstructorArguments[1].Value, CultureInfo.InvariantCulture);
            var hi = ToInt32Bits(attr.ConstructorArguments[2].Value);
            var mid = ToInt32Bits(attr.ConstructorArguments[3].Value);
            var low = ToInt32Bits(attr.ConstructorArguments[4].Value);
            value = new decimal(low, mid, hi, isNegative: sign != 0, scale: scale).ToString(CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ToInt32Bits(object? raw) => raw switch
    {
        uint u => unchecked((int)u),
        int i => i,
        _ => unchecked((int)Convert.ToUInt32(raw, CultureInfo.InvariantCulture))
    };

    private static ApiMemberSurface? ReadEvent(EventInfo eventInfo, bool hidesProtected)
    {
        var adder = eventInfo.GetAddMethod(true);
        var visibility = MemberVisibility(adder, hidesProtected);
        if (visibility == ApiVisibility.None) return null;

        var primary = ApiSignatureFormatter.SelectMostAccessible(adder, eventInfo.GetRemoveMethod(true))!;
        var isOverride = IsOverride(primary);
        var isSealed = isOverride && primary.IsFinal;
        return new ApiMemberSurface(
            Identity: EventIdentity(eventInfo),
            Kind: "event",
            Name: eventInfo.Name,
            Source: eventInfo,
            Extension: null,
            Visibility: visibility,
            ValueType: eventInfo.EventHandlerType is { } handler ? IdentityName(handler) : null,
            IsStatic: primary.IsStatic,
            IsVirtual: primary.IsVirtual && !primary.IsFinal,
            IsAbstract: primary.IsAbstract,
            IsOverride: isOverride,
            IsSealed: isSealed,
            IsReadOnly: false,
            IsConst: false,
            IsRequired: false,
            SetsRequiredMembers: false,
            ConstantValue: null,
            GetterVisibility: ApiVisibility.None,
            SetterVisibility: ApiVisibility.None,
            IsInitOnly: false,
            ExtensionKind: ApiExtensionKind.None,
            ExtensionReceiver: null,
            ReceiverModifier: null,
            Parameters: []);
    }

    private static bool IsInitAccessor(MethodInfo setter) =>
        setter.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.FullName == IsExternalInitTypeName);

    private static string ParameterIdentity(ParameterInfo[] parameters) =>
        string.Join(",", parameters.Select(p => IdentityName(p.ParameterType)));

    private static ApiParameter[] ReadParameters(ParameterInfo[] parameters)
    {
        if (parameters.Length == 0) return [];
        var result = new ApiParameter[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
            result[i] = ReadParameter(parameters[i], isLast: i == parameters.Length - 1);
        return result;
    }

    private static string ParameterModifier(ParameterInfo parameter, bool isByRef, IReadOnlyList<CustomAttributeData>? attrs)
    {
        if (!isByRef) return string.Empty;
        if (parameter.IsOut && !parameter.IsIn) return "out";
        if (attrs != null && AttributeUtils.HasAnyAttribute(attrs, RequiresLocationAttributeName)) return "ref readonly";
        if (parameter.IsIn && !parameter.IsOut) return "in";
        return "ref";
    }

    private static object? SafeRawDefaultValue(ParameterInfo parameter)
    {
        try { return parameter.RawDefaultValue; }
        catch { return null; }
    }

    private static T Safe<T>(Func<T> read, T fallback, ICollection<string>? warnings = null, string? subject = null, string? aspect = null)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (IsMetadataResolutionException(ex))
        {
            if (warnings != null && subject != null && aspect != null)
                warnings.Add($"Could not read {aspect} for {subject} (unresolved dependency).");
            return fallback;
        }
    }
}
