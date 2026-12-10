using System.Globalization;
using System.Reflection;
using System.Text;
using Sherlock.MCP.Runtime.Contracts.Common;
using Sherlock.MCP.Runtime.Contracts.MemberAnalysis;
using Sherlock.MCP.Runtime.Il;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Runtime;

public class MemberAnalysisService : IMemberAnalysisService
{
    private readonly IInspectionContextProvider _contexts;

    public MemberAnalysisService() : this(new SharedInspectionContextProvider(new RuntimeOptions()))
    {
    }

    public MemberAnalysisService(IInspectionContextProvider contexts) => _contexts = contexts;

    public MemberInfo[] GetAllMembers(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories);
        var type = LoadTypeFromAssembly(lease.Assembly, typeName, options);
        var bindingFlags = GetBindingFlags(options);

        return type.GetMembers(bindingFlags);
    }

    public MethodDetails[] GetMethods(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null)
        => GetMethodsPage(assemblyPath, typeName, options, options?.Skip ?? 0, options?.Take ?? int.MaxValue, additionalSearchDirectories).Items;

    public PropertyDetails[] GetProperties(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null)
        => GetPropertiesPage(assemblyPath, typeName, options, options?.Skip ?? 0, options?.Take ?? int.MaxValue, additionalSearchDirectories).Items;

    public FieldDetails[] GetFields(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null)
        => GetFieldsPage(assemblyPath, typeName, options, options?.Skip ?? 0, options?.Take ?? int.MaxValue, additionalSearchDirectories).Items;

    public EventDetails[] GetEvents(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null)
        => GetEventsPage(assemblyPath, typeName, options, options?.Skip ?? 0, options?.Take ?? int.MaxValue, additionalSearchDirectories).Items;

    public ConstructorDetails[] GetConstructors(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null)
        => GetConstructorsPage(assemblyPath, typeName, options, options?.Skip ?? 0, options?.Take ?? int.MaxValue, additionalSearchDirectories).Items;

    public PagedResult<MethodDetails> GetMethodsPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories);
        var type = LoadTypeFromAssembly(lease.Assembly, typeName, options);
        var extensions = ExtensionMemberReader.Read(type);
        return BuildPage(FilteredMethods(type, options, extensions), offset, pageSize, m => DescribeMethod(m, extensions));
    }

    public PagedResult<PropertyDetails> GetPropertiesPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories);
        var type = LoadTypeFromAssembly(lease.Assembly, typeName, options);
        var extensions = ExtensionMemberReader.Read(type);
        return BuildPage(FilteredProperties(type, options, extensions), offset, pageSize, p => DescribeProperty(p, extensions));
    }

    public PagedResult<FieldDetails> GetFieldsPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories);
        var type = LoadTypeFromAssembly(lease.Assembly, typeName, options);
        return BuildPage(FilteredFields(type, options), offset, pageSize, BuildFieldDetails);
    }

    public PagedResult<EventDetails> GetEventsPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories);
        var type = LoadTypeFromAssembly(lease.Assembly, typeName, options);
        return BuildPage(FilteredEvents(type, options), offset, pageSize, BuildEventDetails);
    }

    public PagedResult<ConstructorDetails> GetConstructorsPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories);
        var type = LoadTypeFromAssembly(lease.Assembly, typeName, options);
        var filtered = FilteredConstructors(type, options);
        var items = filtered.Skip(Math.Max(0, offset)).Take(Math.Max(0, pageSize)).ToArray();
        return new PagedResult<ConstructorDetails>(filtered.Length, items);
    }

    public TypeMembersPage GetMembersPage(string assemblyPath, string typeName, IReadOnlySet<MemberKind>? kinds, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories);
        var type = LoadTypeFromAssembly(lease.Assembly, typeName, options);
        var extensions = ExtensionMemberReader.Read(type);
        var segments = Enum.GetValues<MemberKind>()
            .Where(kind => kinds is null || kinds.Count == 0 || kinds.Contains(kind))
            .Select(kind => BuildSegment(type, kind, options, extensions))
            .ToArray();

        var remainingSkip = Math.Max(0, offset);
        var remainingTake = Math.Max(0, pageSize);
        var items = new List<TypeMemberDetails>();
        foreach (var segment in segments)
        {
            if (remainingTake == 0)
                break;
            if (remainingSkip >= segment.Count)
            {
                remainingSkip -= segment.Count;
                continue;
            }

            var slice = segment.Slice(remainingSkip, remainingTake);
            items.AddRange(slice);
            remainingTake -= slice.Length;
            remainingSkip = 0;
        }

        var countsByKind = segments.ToDictionary(s => s.Kind, s => s.Count);
        return new TypeMembersPage(segments.Sum(s => s.Count), countsByKind, [.. items]);
    }

    private sealed record MemberSegment(MemberKind Kind, int Count, Func<int, int, TypeMemberDetails[]> Slice);

    private static MemberSegment BuildSegment(Type type, MemberKind kind, MemberFilterOptions? options, ExtensionMemberSet extensions) => kind switch
    {
        MemberKind.Constructor => Segment(kind, FilteredConstructors(type, options), TypeMemberDetails.FromConstructor),
        MemberKind.Property => Segment(kind, FilteredProperties(type, options, extensions),
            p => TypeMemberDetails.FromProperty(DescribeProperty(p, extensions), extensions.ForSkeleton(p)?.Receiver.Label)),
        MemberKind.Field => Segment(kind, FilteredFields(type, options), f => TypeMemberDetails.FromField(BuildFieldDetails(f))),
        MemberKind.Event => Segment(kind, FilteredEvents(type, options), e => TypeMemberDetails.FromEvent(BuildEventDetails(e))),
        _ => Segment(kind, FilteredMethods(type, options, extensions),
            m => TypeMemberDetails.FromMethod(DescribeMethod(m, extensions), extensions.ForSkeleton(m)?.Receiver.Label))
    };

    private static MemberSegment Segment<T>(MemberKind kind, IReadOnlyList<T> source, Func<T, TypeMemberDetails> build) =>
        new(kind, source.Count, (skip, take) => source.Skip(skip).Take(take).Select(build).ToArray());

    private static List<MethodInfo> FilteredMethods(Type type, MemberFilterOptions? options, ExtensionMemberSet extensions)
    {
        var flags = GetBindingFlags(options);
        var declared = type.GetMethods(flags).Where(m => !IsAccessorMethod(m) && !extensions.IsImplementation(m));
        var skeletons = extensions.Groupings.SelectMany(g => g.GetMethods(flags)).Where(m => !IsAccessorMethod(m) && extensions.ForSkeleton(m) != null);
        return [.. FilterAndSortMembers(declared, options), .. GroupByReceiver(FilterAndSortMembers(skeletons, options), extensions)];
    }

    private static List<PropertyInfo> FilteredProperties(Type type, MemberFilterOptions? options, ExtensionMemberSet extensions)
    {
        var flags = GetBindingFlags(options);
        var skeletons = extensions.Groupings.SelectMany(g => g.GetProperties(flags)).Where(p => extensions.ForSkeleton(p) != null);
        return [.. FilterAndSortMembers(type.GetProperties(flags), options), .. GroupByReceiver(FilterAndSortMembers(skeletons, options), extensions)];
    }

    private static IEnumerable<T> GroupByReceiver<T>(IEnumerable<T> skeletons, ExtensionMemberSet extensions) where T : MemberInfo =>
        skeletons.OrderBy(m => extensions.ForSkeleton(m)!.Receiver.Declaration, StringComparer.Ordinal);

    public static MethodDetails DescribeMethod(MethodInfo method, ExtensionMemberSet? extensions = null)
    {
        var details = BuildMethodDetails(method);
        if (extensions?.ForSkeleton(method) is not { } extension) return details;
        return details with
        {
            ReturnTypeName = extension.Normalize(details.ReturnTypeName),
            Parameters = Normalize(details.Parameters, extension),
            Signature = extension.Qualify(details.Signature),
            IsExtensionMethod = true,
            CustomAttributes = WithoutMarker(details.CustomAttributes),
            BodyKind = extension.Implementations is [var implementation, ..] ? MethodBodyKinds.WireName(MethodBodyKinds.Of(implementation)) : null
        };
    }

    public static bool IsPropertyOrEventAccessor(MethodInfo method) => IsAccessorMethod(method);

    private static PropertyDetails DescribeProperty(PropertyInfo property, ExtensionMemberSet extensions)
    {
        var details = BuildPropertyDetails(property);
        if (extensions.ForSkeleton(property) is not { } extension) return details;
        return details with
        {
            TypeName = extension.Normalize(details.TypeName),
            IndexerParameters = Normalize(details.IndexerParameters, extension),
            CustomAttributes = WithoutMarker(details.CustomAttributes),
            Signature = extension.Qualify(details.Signature)
        };
    }

    private static Contracts.TypeAnalysis.AttributeInfo[] WithoutMarker(Contracts.TypeAnalysis.AttributeInfo[] attributes) =>
        [.. attributes.Where(a => a.AttributeType != ExtensionMemberReader.MarkerAttribute)];

    private static ParameterDetails[] Normalize(ParameterDetails[] parameters, ExtensionMember extension) =>
        [.. parameters.Select(p => p with { TypeName = extension.Normalize(p.TypeName) })];

    private static List<FieldInfo> FilteredFields(Type type, MemberFilterOptions? options) =>
        FilterAndSortMembers(type.GetFields(GetBindingFlags(options)), options);

    private static List<EventInfo> FilteredEvents(Type type, MemberFilterOptions? options) =>
        FilterAndSortMembers(type.GetEvents(GetBindingFlags(options)), options);

    // Constructors sort and filter by full signature, so details are built before paging; counts stay tiny.
    private static ConstructorDetails[] FilteredConstructors(Type type, MemberFilterOptions? options) =>
        FilterAndSortDetails(type.GetConstructors(GetBindingFlags(options)).Select(BuildConstructorDetails),
            options, c => c.Signature, c => c.CustomAttributes).ToArray();

    private static PagedResult<TDetails> BuildPage<TMember, TDetails>(IReadOnlyList<TMember> filtered, int offset, int pageSize, Func<TMember, TDetails> build)
        where TMember : MemberInfo
    {
        var items = filtered
            .Skip(Math.Max(0, offset))
            .Take(Math.Max(0, pageSize))
            .Select(build)
            .ToArray();
        return new PagedResult<TDetails>(filtered.Count, items);
    }

    internal static bool IsAccessorMethod(MethodInfo method) =>
        method.IsSpecialName && (method.Name.StartsWith("get_", StringComparison.Ordinal) || method.Name.StartsWith("set_", StringComparison.Ordinal) ||
            method.Name.StartsWith("add_", StringComparison.Ordinal) || method.Name.StartsWith("remove_", StringComparison.Ordinal));

    internal static MethodDetails BuildMethodDetails(MethodInfo method)
    {
        var parameters = GetParameterDetails(Safe(() => method.GetParameters()) ?? []);
        var genericParams = method.IsGenericMethodDefinition
            ? Safe(() => method.GetGenericArguments().Select(t => t.Name).ToArray()) ?? []
            : [];
        var isOperator = IsOperatorMethod(method);
        var rawAttributes = AttributeUtils.GetCustomAttributesDataSafe(method);
        var isExtensionMethod = method.IsStatic
            && AttributeUtils.FindAttribute(rawAttributes, "System.Runtime.CompilerServices.ExtensionAttribute") != null;
        var signature = BuildMethodSignature(method, parameters, genericParams);
        var customAttributes = AttributeUtils.ConvertAll(rawAttributes);

        return new MethodDetails(
            Name: method.Name,
            ReturnTypeName: SafeFriendlyTypeName(() => method.ReturnType),
            Parameters: parameters,
            GenericTypeParameters: genericParams,
            Attributes: method.Attributes,
            AccessModifier: GetAccessModifier(method),
            IsStatic: method.IsStatic,
            IsVirtual: method.IsVirtual && !method.IsFinal,
            IsAbstract: method.IsAbstract,
            IsSealed: IsSealedMethod(method),
            IsOverride: IsOverrideMethod(method),
            IsOperator: isOperator,
            IsExtensionMethod: isExtensionMethod,
            CustomAttributes: customAttributes,
            Signature: signature,
            BodyKind: MethodBodyKinds.WireName(MethodBodyKinds.Of(method))
        );
    }

    internal static PropertyDetails BuildPropertyDetails(PropertyInfo property)
    {
        var indexerParams = GetParameterDetails(Safe(() => property.GetIndexParameters()) ?? []);
        var isIndexer = indexerParams.Length > 0;
        var getMethod = property.GetGetMethod(true);
        var setMethod = property.GetSetMethod(true);
        var getterAccessModifier = getMethod != null ? GetAccessModifier(getMethod) : null;
        var setterAccessModifier = setMethod != null ? GetAccessModifier(setMethod) : null;
        var primaryMethod = SelectMostAccessible(getMethod, setMethod);
        var signature = BuildPropertySignature(property, indexerParams);
        var customAttributes = AttributeUtils.FromMember(property);

        return new PropertyDetails(
            Name: property.Name,
            TypeName: SafeFriendlyTypeName(() => property.PropertyType),
            Attributes: property.Attributes,
            AccessModifier: primaryMethod != null ? GetAccessModifier(primaryMethod) : "private",
            IsStatic: primaryMethod?.IsStatic ?? false,
            IsVirtual: primaryMethod?.IsVirtual == true && !primaryMethod.IsFinal,
            IsAbstract: primaryMethod?.IsAbstract ?? false,
            IsSealed: IsSealedMethod(primaryMethod),
            IsOverride: primaryMethod != null && IsOverrideMethod(primaryMethod),
            CanRead: property.CanRead,
            CanWrite: property.CanWrite,
            IsIndexer: isIndexer,
            IndexerParameters: indexerParams,
            GetterAccessModifier: getterAccessModifier,
            SetterAccessModifier: setterAccessModifier,
            CustomAttributes: customAttributes,
            Signature: signature
        );
    }

    internal static FieldDetails BuildFieldDetails(FieldInfo field)
    {
        object? constantValue = null;
        if (field.IsLiteral && !field.IsInitOnly)
        {
            try
            {
                constantValue = field.GetRawConstantValue();
            }
            catch
            {
            }
        }

        var signature = BuildFieldSignature(field);
        var customAttributes = AttributeUtils.FromMember(field);

        return new FieldDetails(
            Name: field.Name,
            TypeName: SafeFriendlyTypeName(() => field.FieldType),
            Attributes: field.Attributes,
            AccessModifier: GetAccessModifier(field),
            IsStatic: field.IsStatic,
            IsReadOnly: field.IsInitOnly,
            IsConst: field.IsLiteral && !field.IsInitOnly,
            IsVolatile: IsVolatileField(field),
            IsInitOnly: field.IsInitOnly,
            ConstantValue: constantValue,
            CustomAttributes: customAttributes,
            Signature: signature
        );
    }

    internal static EventDetails BuildEventDetails(EventInfo eventInfo)
    {
        var addMethod = eventInfo.GetAddMethod(true);
        var removeMethod = eventInfo.GetRemoveMethod(true);
        var addMethodAccessModifier = addMethod != null ? GetAccessModifier(addMethod) : null;
        var removeMethodAccessModifier = removeMethod != null ? GetAccessModifier(removeMethod) : null;
        var primaryMethod = SelectMostAccessible(addMethod, removeMethod);
        var signature = BuildEventSignature(eventInfo);
        var customAttributes = AttributeUtils.FromMember(eventInfo);

        return new EventDetails(
            Name: eventInfo.Name,
            EventHandlerTypeName: SafeFriendlyTypeName(() => eventInfo.EventHandlerType),
            Attributes: eventInfo.Attributes,
            AccessModifier: primaryMethod != null ? GetAccessModifier(primaryMethod) : "private",
            IsStatic: primaryMethod?.IsStatic ?? false,
            IsVirtual: primaryMethod?.IsVirtual == true && !primaryMethod.IsFinal,
            IsAbstract: primaryMethod?.IsAbstract ?? false,
            IsSealed: IsSealedMethod(primaryMethod),
            IsOverride: primaryMethod != null && IsOverrideMethod(primaryMethod),
            AddMethodAccessModifier: addMethodAccessModifier,
            RemoveMethodAccessModifier: removeMethodAccessModifier,
            CustomAttributes: customAttributes,
            Signature: signature
        );
    }

    internal static ConstructorDetails BuildConstructorDetails(ConstructorInfo constructor)
    {
        var parameters = GetParameterDetails(Safe(() => constructor.GetParameters()) ?? []);
        var signature = BuildConstructorSignature(constructor, parameters);
        var customAttributes = AttributeUtils.FromMember(constructor);

        return new ConstructorDetails(
            Parameters: parameters,
            Attributes: constructor.Attributes,
            AccessModifier: GetAccessModifier(constructor),
            IsStatic: constructor.IsStatic,
            CustomAttributes: customAttributes,
            Signature: signature
        );
    }

    private static Type LoadTypeFromAssembly(Assembly assembly, string typeName, MemberFilterOptions? options)
    {
        var comparison = options?.CaseSensitive ?? true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var type = TypeNameResolver.Resolve(assembly, typeName, comparison).OrThrowIfAmbiguous(typeName);
        return type ?? throw new ArgumentException($"Type '{typeName}' not found in assembly '{assembly.FullName}'");
    }

    private static BindingFlags GetBindingFlags(MemberFilterOptions? options)
    {
        options ??= new MemberFilterOptions();
        var flags = (BindingFlags)0;

        if (options.IncludePublic) flags |= BindingFlags.Public;
        if (options.IncludeNonPublic) flags |= BindingFlags.NonPublic;
        if (options.IncludeStatic) flags |= BindingFlags.Static;
        if (options.IncludeInstance) flags |= BindingFlags.Instance;
        if (options.IncludeDeclaredOnly) flags |= BindingFlags.DeclaredOnly;

        return flags;
    }

    private static ParameterDetails[] GetParameterDetails(ParameterInfo[] parameters)
    {
        return parameters.Select(p =>
        {
            var paramType = Safe(() => p.ParameterType);
            var isByRef = paramType != null && SafeValue(() => paramType.IsByRef);
            var isOut = isByRef && p.IsOut && !p.IsIn;
            var isIn = isByRef && p.IsIn && !p.IsOut;
            var isRef = isByRef && !isOut && !isIn;
            var displayType = isByRef ? Safe(() => paramType!.GetElementType()) ?? paramType : paramType;
            var rawAttributes = AttributeUtils.GetCustomAttributesDataSafe(p);

            return new ParameterDetails(
                Name: p.Name ?? "param",
                TypeName: SafeFriendlyTypeName(() => displayType),
                DefaultValue: p.HasDefaultValue ? FormatDefaultLiteral(SafeGetRawDefaultValue(p), paramType) : null,
                IsOptional: p.IsOptional,
                IsOut: isOut,
                IsRef: isRef,
                IsIn: isIn,
                IsParams: AttributeUtils.HasAnyAttribute(
                    rawAttributes,
                    "System.ParamArrayAttribute",
                    "System.Runtime.CompilerServices.ParamCollectionAttribute"),
                Attributes: p.Attributes,
                CustomAttributes: AttributeUtils.ConvertAll(rawAttributes)
            );
        }).ToArray();
    }

    private static object? SafeGetRawDefaultValue(ParameterInfo p)
    {
        try { return p.RawDefaultValue; }
        catch { return null; }
    }

    internal static string FormatDefaultLiteral(object? value, Type? parameterType)
    {
        if (value is null) return "null";
        if (value is bool b) return b ? "true" : "false";
        if (value is string s) return $"\"{EscapeCSharpString(s)}\"";
        if (value is char c) return $"'{EscapeCSharpChar(c)}'";

        var enumType = UnwrapEnumType(parameterType) ?? (value is Enum enumValue ? enumValue.GetType() : null);
        if (enumType != null && TryFormatEnumDefault(value, enumType, out var formattedEnum))
            return formattedEnum;

        return value switch
        {
            Enum e => $"{e.GetType().Name}.{e}",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "null"
        };
    }

    private static Type? UnwrapEnumType(Type? type)
    {
        if (type == null) return null;
        if (SafeValue(() => type.IsByRef)) type = Safe(() => type.GetElementType());
        if (type == null) return null;
        if (SafeValue(() => type.IsGenericType && !type.IsGenericTypeDefinition && type.GetGenericTypeDefinition().FullName == "System.Nullable`1"))
            type = Safe(() => type.GetGenericArguments()[0]);
        return type != null && SafeValue(() => type.IsEnum) ? type : null;
    }

    private static bool TryFormatEnumDefault(object value, Type enumType, out string formatted)
    {
        formatted = string.Empty;
        if (!TryToEnumBits(value, out var targetBits)) return false;

        var fields = Safe(() => enumType.GetFields(BindingFlags.Public | BindingFlags.Static));
        if (fields == null) return false;

        var enumName = enumType.Name;
        var entries = new List<(string Name, ulong Bits)>();
        foreach (var field in fields)
        {
            if (!field.IsLiteral) continue;
            var raw = Safe(() => field.GetRawConstantValue());
            if (raw == null || !TryToEnumBits(raw, out var bits)) continue;
            if (bits == targetBits)
            {
                formatted = $"{enumName}.{field.Name}";
                return true;
            }
            if (bits != 0) entries.Add((field.Name, bits));
        }

        if (targetBits != 0 && AttributeUtils.HasAttribute(enumType, "System.FlagsAttribute"))
        {
            var matched = new List<string>();
            var remaining = targetBits;
            foreach (var (name, bits) in entries.OrderByDescending(e => System.Numerics.BitOperations.PopCount(e.Bits)))
            {
                if ((bits & remaining) == bits)
                {
                    matched.Add($"{enumName}.{name}");
                    remaining &= ~bits;
                    if (remaining == 0) break;
                }
            }

            if (remaining == 0 && matched.Count > 0)
            {
                formatted = string.Join(" | ", matched);
                return true;
            }
        }

        var numeric = value is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture)
            : value.ToString() ?? "0";
        formatted = targetBits == 0 ? "0" : $"({enumName}){numeric}";
        return true;
    }

    private static bool TryToEnumBits(object value, out ulong bits)
    {
        switch (value)
        {
            case sbyte v: bits = unchecked((byte)v); return true;
            case byte v: bits = v; return true;
            case short v: bits = unchecked((ushort)v); return true;
            case ushort v: bits = v; return true;
            case int v: bits = unchecked((uint)v); return true;
            case uint v: bits = v; return true;
            case long v: bits = unchecked((ulong)v); return true;
            case ulong v: bits = v; return true;
            case Enum e:
                return TryToEnumBits(
                    Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture),
                    out bits);
            default:
                bits = 0;
                return false;
        }
    }

    private static string EscapeCSharpString(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value) sb.Append(EscapeCSharpChar(c, isCharLiteral: false));
        return sb.ToString();
    }

    private static string EscapeCSharpChar(char c) => EscapeCSharpChar(c, isCharLiteral: true);

    private static string EscapeCSharpChar(char c, bool isCharLiteral) => c switch
    {
        '\\' => "\\\\",
        '\0' => "\\0",
        '\a' => "\\a",
        '\b' => "\\b",
        '\f' => "\\f",
        '\n' => "\\n",
        '\r' => "\\r",
        '\t' => "\\t",
        '\v' => "\\v",
        '"' when !isCharLiteral => "\\\"",
        '\'' when isCharLiteral => "\\'",
        _ => c.ToString()
    };

    private static List<T> FilterAndSortMembers<T>(IEnumerable<T> source, MemberFilterOptions? options) where T : MemberInfo
    {
        options ??= new MemberFilterOptions();
        var comparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var query = source;

        if (!string.IsNullOrEmpty(options.NameContains))
        {
            query = query.Where(m => m.Name.Contains(options.NameContains!, comparison));
        }
        if (!string.IsNullOrEmpty(options.HasAttributeContains))
        {
            query = query.Where(m => HasAttributeMatch(m, options.HasAttributeContains!, comparison));
        }

        var descending = options.SortOrder.Equals("desc", StringComparison.OrdinalIgnoreCase);
        var ordered = options.SortBy.ToLowerInvariant() switch
        {
            "access" => descending
                ? query.OrderByDescending(AccessModifierOf, StringComparer.Ordinal).ThenByDescending(m => m.Name, StringComparer.Ordinal)
                : query.OrderBy(AccessModifierOf, StringComparer.Ordinal).ThenBy(m => m.Name, StringComparer.Ordinal),
            _ => descending
                ? query.OrderByDescending(m => m.Name, StringComparer.Ordinal)
                : query.OrderBy(m => m.Name, StringComparer.Ordinal)
        };

        return ordered.ToList();
    }

    private static IEnumerable<T> FilterAndSortDetails<T>(IEnumerable<T> source, MemberFilterOptions? options, Func<T, string> nameSelector, Func<T, Sherlock.MCP.Runtime.Contracts.TypeAnalysis.AttributeInfo[]> attrSelector)
    {
        options ??= new MemberFilterOptions();
        var comparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var query = source;

        if (!string.IsNullOrEmpty(options.NameContains))
        {
            query = query.Where(x => nameSelector(x).Contains(options.NameContains!, comparison));
        }
        if (!string.IsNullOrEmpty(options.HasAttributeContains))
        {
            query = query.Where(x => attrSelector(x).Any(a => (a.AttributeType?.IndexOf(options.HasAttributeContains!, comparison) ?? -1) >= 0));
        }

        return options.SortOrder.Equals("desc", StringComparison.OrdinalIgnoreCase)
            ? query.OrderByDescending(nameSelector, StringComparer.Ordinal)
            : query.OrderBy(nameSelector, StringComparer.Ordinal);
    }

    private static bool HasAttributeMatch(MemberInfo member, string filter, StringComparison comparison) =>
        AttributeUtils.HasAttributeMatch(member, filter, comparison);

    private static string AccessModifierOf(MemberInfo member) => member switch
    {
        PropertyInfo property => SelectMostAccessible(property.GetGetMethod(true), property.GetSetMethod(true)) is { } accessor ? GetAccessModifier(accessor) : "private",
        EventInfo eventInfo => SelectMostAccessible(eventInfo.GetAddMethod(true), eventInfo.GetRemoveMethod(true)) is { } accessor ? GetAccessModifier(accessor) : "private",
        _ => GetAccessModifier(member)
    };

    private static MethodInfo? SelectMostAccessible(MethodInfo? first, MethodInfo? second)
    {
        if (first == null) return second;
        if (second == null) return first;
        return AccessibilityRank(second) > AccessibilityRank(first) ? second : first;
    }

    private static int AccessibilityRank(MethodBase method) => method switch
    {
        { IsPublic: true } => 5,
        { IsFamilyOrAssembly: true } => 4,
        { IsFamily: true } or { IsAssembly: true } => 3,
        { IsFamilyAndAssembly: true } => 2,
        { IsPrivate: true } => 1,
        _ => 0
    };

    private static string SafeFriendlyTypeName(Func<Type?> getType)
    {
        try
        {
            var type = getType();
            return type != null ? TypeNameFormatter.FriendlyName(type) : "?";
        }
        catch
        {
            return "?";
        }
    }

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }

    private static bool SafeValue(Func<bool> read)
    {
        try { return read(); }
        catch { return false; }
    }

    private static string GetAccessModifier(MemberInfo member)
    {
        return member switch
        {
            MethodBase method when method.IsPublic => "public",
            MethodBase method when method.IsPrivate => "private",
            MethodBase method when method.IsFamily => "protected",
            MethodBase method when method.IsAssembly => "internal",
            MethodBase method when method.IsFamilyOrAssembly => "protected internal",
            MethodBase method when method.IsFamilyAndAssembly => "private protected",
            FieldInfo field when field.IsPublic => "public",
            FieldInfo field when field.IsPrivate => "private",
            FieldInfo field when field.IsFamily => "protected",
            FieldInfo field when field.IsAssembly => "internal",
            FieldInfo field when field.IsFamilyOrAssembly => "protected internal",
            FieldInfo field when field.IsFamilyAndAssembly => "private protected",
            _ => "private"
        };
    }
    private static bool IsOperatorMethod(MethodInfo method)
    {
        return method.IsSpecialName &&
               (method.Name.StartsWith("op_", StringComparison.Ordinal) || (method.IsStatic && (method.Name == "True" || method.Name == "False")));
    }

    private static bool IsOverrideMethod(MethodBase method)
    {
        if (method is not MethodInfo methodInfo) return false;
        if (!methodInfo.IsVirtual) return false;
        return (methodInfo.Attributes & MethodAttributes.NewSlot) == 0;
    }

    private static bool IsSealedMethod(MethodBase? method) =>
        method != null && IsOverrideMethod(method) && method.IsFinal;

    private static bool IsVolatileField(FieldInfo field) =>
        SafeValue(() => field.GetRequiredCustomModifiers().Any(m => m.FullName == "System.Runtime.CompilerServices.IsVolatile"));

    private static bool IsInitOnlySetter(MethodInfo setter) =>
        SafeValue(() => setter.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit"));

    private static bool IsInterfaceMember(MemberInfo member) => member.DeclaringType?.IsInterface == true;

    private static void AppendInheritanceModifiers(StringBuilder sb, MethodBase method, bool suppressImplicitAbstractVirtual)
    {
        if (method.IsAbstract && !suppressImplicitAbstractVirtual)
        {
            sb.Append("abstract ");
            if (IsOverrideMethod(method)) sb.Append("override ");
        }
        else if (IsSealedMethod(method))
        {
            sb.Append("sealed override ");
        }
        else if (IsOverrideMethod(method))
        {
            sb.Append("override ");
        }
        else if (method.IsVirtual && !method.IsFinal && !suppressImplicitAbstractVirtual)
        {
            sb.Append("virtual ");
        }
    }

    private static string BuildMethodSignature(MethodInfo method, ParameterDetails[] parameters, string[] genericParams)
    {
        var sb = new StringBuilder();
        var onInterface = IsInterfaceMember(method);
        var suppressPublic = onInterface && method.IsPublic;
        var suppressImplicitAbstractVirtual = onInterface && !method.IsStatic;
        if (!suppressPublic)
        {
            sb.Append(GetAccessModifier(method));
            sb.Append(' ');
        }
        if (method.IsStatic) sb.Append("static ");
        AppendInheritanceModifiers(sb, method, suppressImplicitAbstractVirtual);
        sb.Append(SafeFriendlyTypeName(() => method.ReturnType));
        sb.Append(' ');
        sb.Append(method.Name);
        if (genericParams.Length > 0)
        {
            sb.Append('<');
            sb.Append(string.Join(", ", genericParams));
            sb.Append('>');
        }
        sb.Append('(');
        sb.Append(string.Join(", ", parameters.Select(FormatParameter)));
        sb.Append(')');
        return sb.ToString();
    }

    private static string BuildPropertySignature(PropertyInfo property, ParameterDetails[] indexerParams)
    {
        var sb = new StringBuilder();
        var onInterface = IsInterfaceMember(property);
        var getMethod = property.GetGetMethod(true);
        var setMethod = property.GetSetMethod(true);
        var primaryMethod = SelectMostAccessible(getMethod, setMethod);
        if (primaryMethod != null)
        {
            var suppressPublic = onInterface && primaryMethod.IsPublic;
            var suppressImplicitAbstractVirtual = onInterface && !primaryMethod.IsStatic;
            if (!suppressPublic)
            {
                sb.Append(GetAccessModifier(primaryMethod));
                sb.Append(' ');
            }
            if (primaryMethod.IsStatic) sb.Append("static ");
            AppendInheritanceModifiers(sb, primaryMethod, suppressImplicitAbstractVirtual);
        }
        sb.Append(SafeFriendlyTypeName(() => property.PropertyType));
        sb.Append(' ');
        if (indexerParams.Length > 0)
        {
            sb.Append("this[");
            sb.Append(string.Join(", ", indexerParams.Select(FormatParameter)));
            sb.Append(']');
        }
        else
        {
            sb.Append(property.Name);
        }
        sb.Append(" { ");
        if (property.CanRead) sb.Append("get; ");
        if (property.CanWrite) sb.Append(setMethod != null && IsInitOnlySetter(setMethod) ? "init; " : "set; ");
        sb.Append('}');
        return sb.ToString();
    }

    private static string BuildFieldSignature(FieldInfo field)
    {
        var sb = new StringBuilder();
        sb.Append(GetAccessModifier(field));
        sb.Append(' ');
        if (field.IsStatic) sb.Append("static ");
        if (field.IsLiteral && !field.IsInitOnly) sb.Append("const ");
        else if (field.IsInitOnly) sb.Append("readonly ");
        if (IsVolatileField(field)) sb.Append("volatile ");
        sb.Append(SafeFriendlyTypeName(() => field.FieldType));
        sb.Append(' ');
        sb.Append(field.Name);
        return sb.ToString();
    }

    private static string BuildEventSignature(EventInfo eventInfo)
    {
        var sb = new StringBuilder();
        var onInterface = IsInterfaceMember(eventInfo);
        var primaryMethod = SelectMostAccessible(eventInfo.GetAddMethod(true), eventInfo.GetRemoveMethod(true));
        if (primaryMethod != null)
        {
            var suppressPublic = onInterface && primaryMethod.IsPublic;
            var suppressImplicitAbstractVirtual = onInterface && !primaryMethod.IsStatic;
            if (!suppressPublic)
            {
                sb.Append(GetAccessModifier(primaryMethod));
                sb.Append(' ');
            }
            if (primaryMethod.IsStatic) sb.Append("static ");
            AppendInheritanceModifiers(sb, primaryMethod, suppressImplicitAbstractVirtual);
        }
        sb.Append("event ");
        sb.Append(SafeFriendlyTypeName(() => eventInfo.EventHandlerType));
        sb.Append(' ');
        sb.Append(eventInfo.Name);
        return sb.ToString();
    }

    private static string BuildConstructorSignature(ConstructorInfo constructor, ParameterDetails[] parameters)
    {
        var sb = new StringBuilder();
        sb.Append(GetAccessModifier(constructor));
        sb.Append(' ');
        if (constructor.IsStatic) sb.Append("static ");
        var typeName = constructor.DeclaringType?.Name ?? "Constructor";
        var tick = typeName.IndexOf('`');
        if (tick > 0) typeName = typeName[..tick];
        sb.Append(typeName);
        sb.Append('(');
        sb.Append(string.Join(", ", parameters.Select(FormatParameter)));
        sb.Append(')');
        return sb.ToString();
    }

    private static string FormatParameter(ParameterDetails param)
    {
        var sb = new StringBuilder();
        if (param.IsOut) sb.Append("out ");
        else if (param.IsIn) sb.Append("in ");
        else if (param.IsRef) sb.Append("ref ");
        if (param.IsParams) sb.Append("params ");
        sb.Append(param.TypeName);
        sb.Append(' ');
        sb.Append(param.Name);
        if (param.IsOptional && param.DefaultValue != null)
        {
            sb.Append(" = ");
            sb.Append(param.DefaultValue);
        }
        return sb.ToString();
    }
}
