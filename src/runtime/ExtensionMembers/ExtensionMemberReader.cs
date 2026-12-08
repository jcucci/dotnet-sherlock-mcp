using System.Reflection;
using System.Text.RegularExpressions;

namespace Sherlock.MCP.Runtime.ExtensionMembers;

public sealed record ExtensionReceiver(Type Type, string? Name, IReadOnlyList<Type> TypeParameters, string? Modifier = null)
{
    public Type DisplayType => Type.IsByRef ? Type.GetElementType()! : Type;

    public string Label => string.Join(" ", new[] { Modifier, TypeNameFormatter.FriendlyName(DisplayType), Name }.Where(part => !string.IsNullOrEmpty(part)));

    public string Declaration => TypeParameters.Count == 0
        ? $"extension({Label})"
        : $"extension<{string.Join(", ", TypeParameters.Select(t => t.Name))}>({Label}){WhereClauses}";

    private string WhereClauses => string.Concat(TypeParameters
        .Select(t => (t.Name, Constraints: ConstraintNames(t)))
        .Where(t => t.Constraints.Count > 0)
        .Select(t => $" where {t.Name} : {string.Join(", ", t.Constraints)}"));

    private static List<string> ConstraintNames(Type parameter)
    {
        var attributes = parameter.GenericParameterAttributes;
        var isStruct = (attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0;
        var isUnmanaged = isStruct && AttributeUtils.HasAttribute(parameter, "System.Runtime.CompilerServices.IsUnmanagedAttribute");
        var names = new List<string>();
        if ((attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0) names.Add("class");
        if (isUnmanaged) names.Add("unmanaged");
        else if (isStruct) names.Add("struct");
        names.AddRange(parameter.GetGenericParameterConstraints()
            .Where(c => c.FullName != "System.ValueType")
            .Select(TypeNameFormatter.FriendlyName));
        if ((attributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0 && !isStruct) names.Add("new()");
        if ((attributes & GenericParameterAttributes.AllowByRefLike) != 0) names.Add("allows ref struct");
        return names;
    }
}

public sealed partial record ExtensionMember(MemberInfo Skeleton, ExtensionReceiver Receiver, bool IsStatic, IReadOnlyList<MethodInfo> Implementations)
{
    public string Kind => Skeleton is PropertyInfo ? "property" : "method";

    public string Normalize(string text) =>
        GroupingTypeParameter().Replace(text, match =>
            int.TryParse(match.Groups[1].ValueSpan, out var index) && index < Receiver.TypeParameters.Count
                ? Receiver.TypeParameters[index].Name
                : match.Value);

    public string Qualify(string signature) => $"{Receiver.Declaration} {Normalize(signature)}";

    [GeneratedRegex(@"\$T(\d+)")]
    private static partial Regex GroupingTypeParameter();
}

public sealed class ExtensionMemberSet
{
    public static readonly ExtensionMemberSet Empty = new(null, [], []);

    private readonly Dictionary<int, ExtensionMember> _bySkeleton;
    private readonly Dictionary<int, ExtensionMember> _byImplementation;
    private readonly Module? _module;

    private ExtensionMemberSet(Module? module, IReadOnlyList<ExtensionMember> members, IReadOnlyList<Type> groupings)
    {
        _module = module;
        Members = members;
        Groupings = groupings;
        _bySkeleton = members.ToDictionary(m => m.Skeleton.MetadataToken);
        _byImplementation = members
            .SelectMany(m => m.Implementations.Select(i => (i.MetadataToken, Member: m)))
            .DistinctBy(pair => pair.MetadataToken)
            .ToDictionary(pair => pair.MetadataToken, pair => pair.Member);
    }

    public IReadOnlyList<ExtensionMember> Members { get; }

    public IReadOnlyList<Type> Groupings { get; }

    public bool IsImplementation(MethodInfo method) => ForImplementation(method) != null;

    public ExtensionMember? ForImplementation(MethodInfo method) => Lookup(_byImplementation, method);

    public ExtensionMember? ForSkeleton(MemberInfo member) => Lookup(_bySkeleton, member);

    public IEnumerable<ExtensionMember> Named(string name, StringComparison comparison) =>
        Members.Where(m => string.Equals(m.Skeleton.Name, name, comparison));

    private ExtensionMember? Lookup(Dictionary<int, ExtensionMember> members, MemberInfo member) =>
        _module != null && member.Module.Equals(_module) ? members.GetValueOrDefault(member.MetadataToken) : null;

    internal static ExtensionMemberSet Create(Module module, IReadOnlyList<ExtensionMember> members, IReadOnlyList<Type> groupings) =>
        members.Count == 0 ? Empty : new(module, members, groupings);
}

public static class ExtensionMemberReader
{
    public const string MarkerAttribute = "System.Runtime.CompilerServices.ExtensionMarkerAttribute";

    private const string GroupingPrefix = "<G>$";
    private const string MarkerPrefix = "<M>$";
    private const string MarkerMethod = "<Extension>$";
    private const string RequiresLocationAttribute = "System.Runtime.CompilerServices.RequiresLocationAttribute";

    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    public static bool IsSkeletonType(Type type) =>
        type.IsNested && (type.Name.StartsWith(GroupingPrefix, StringComparison.Ordinal) || type.Name.StartsWith(MarkerPrefix, StringComparison.Ordinal));

    public static bool CouldHaveExtensions(Type container) =>
        container.IsAbstract && container.IsSealed && !container.IsNested && !container.IsGenericType;

    public static ExtensionMemberSet Read(Type container)
    {
        try
        {
            if (!CouldHaveExtensions(container)) return ExtensionMemberSet.Empty;
            var groupings = container.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
                .Where(t => t.Name.StartsWith(GroupingPrefix, StringComparison.Ordinal))
                .ToArray();
            if (groupings.Length == 0) return ExtensionMemberSet.Empty;

            var implementations = container.GetMethods(Declared).Where(m => m.IsStatic).ToArray();
            var members = groupings.SelectMany(grouping => ReadGrouping(grouping, implementations)).ToArray();
            return ExtensionMemberSet.Create(container.Module, members, groupings);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException)
        {
            return ExtensionMemberSet.Empty;
        }
    }

    private static IEnumerable<ExtensionMember> ReadGrouping(Type grouping, MethodInfo[] implementations)
    {
        var receivers = grouping.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Where(t => t.Name.StartsWith(MarkerPrefix, StringComparison.Ordinal))
            .Select(marker => (marker.Name, Receiver: ReadReceiver(marker)))
            .Where(pair => pair.Receiver != null)
            .ToDictionary(pair => pair.Name, pair => pair.Receiver!, StringComparer.Ordinal);
        var blockArity = grouping.IsGenericTypeDefinition ? grouping.GetGenericArguments().Length : 0;

        foreach (var member in grouping.GetMembers(Declared))
        {
            var accessors = member switch
            {
                PropertyInfo property => property.GetAccessors(nonPublic: true),
                MethodInfo { IsSpecialName: false } method => [method],
                _ => []
            };
            if (accessors.Length == 0) continue;
            if (MarkerName(member) is not { } markerName || !receivers.TryGetValue(markerName, out var receiver)) continue;

            var matched = accessors
                .Select(accessor => FindImplementation(implementations, accessor, receiver, blockArity))
                .OfType<MethodInfo>()
                .ToArray();
            yield return new ExtensionMember(member, receiver, accessors[0].IsStatic, matched);
        }
    }

    private static ExtensionReceiver? ReadReceiver(Type marker)
    {
        var parameter = marker.GetMethod(MarkerMethod, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetParameters().FirstOrDefault();
        if (parameter == null) return null;
        Type[] typeParameters = marker.IsGenericTypeDefinition ? marker.GetGenericArguments() : [];
        return new ExtensionReceiver(
            parameter.ParameterType, string.IsNullOrEmpty(parameter.Name) ? null : parameter.Name, typeParameters, ReceiverModifier(parameter));
    }

    private static string? ReceiverModifier(ParameterInfo parameter)
    {
        if (!parameter.ParameterType.IsByRef) return null;
        if (parameter.GetCustomAttributesData().Any(a => a.AttributeType.FullName == RequiresLocationAttribute)) return "ref readonly";
        return parameter.IsIn ? "in" : "ref";
    }

    private static string? MarkerName(MemberInfo member) =>
        member.GetCustomAttributesData()
            .FirstOrDefault(a => a.AttributeType.FullName == MarkerAttribute)?
            .ConstructorArguments.FirstOrDefault().Value as string;

    private static MethodInfo? FindImplementation(MethodInfo[] implementations, MethodInfo skeleton, ExtensionReceiver receiver, int blockArity)
    {
        var methodArity = skeleton.IsGenericMethodDefinition ? skeleton.GetGenericArguments().Length : 0;
        var expected = skeleton.GetParameters().Select(p => PositionalName(p.ParameterType, implementationArity: null));
        if (!skeleton.IsStatic)
            expected = expected.Prepend(PositionalName(receiver.Type, implementationArity: null));
        var expectedParameters = expected.ToArray();
        var expectedReturn = PositionalName(skeleton.ReturnType, implementationArity: null);

        return implementations.FirstOrDefault(candidate =>
            candidate.Name == skeleton.Name
            && GenericArity(candidate) == blockArity + methodArity
            && PositionalName(candidate.ReturnType, blockArity) == expectedReturn
            && candidate.GetParameters().Select(p => PositionalName(p.ParameterType, blockArity)).SequenceEqual(expectedParameters, StringComparer.Ordinal));
    }

    private static int GenericArity(MethodInfo method) => method.IsGenericMethodDefinition ? method.GetGenericArguments().Length : 0;

    private static string PositionalName(Type type, int? implementationArity)
    {
        if (type.IsByRef) return PositionalName(type.GetElementType()!, implementationArity) + "&";
        if (type.IsPointer) return PositionalName(type.GetElementType()!, implementationArity) + "*";
        if (type.IsArray) return PositionalName(type.GetElementType()!, implementationArity) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        if (type.IsGenericParameter)
        {
            var position = type.GenericParameterPosition;
            if (type.DeclaringMethod == null) return $"!{position}";
            if (implementationArity is { } arity) return position < arity ? $"!{position}" : $"!!{position - arity}";
            return $"!!{position}";
        }
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
            return $"{type.GetGenericTypeDefinition().FullName}<{string.Join(",", type.GetGenericArguments().Select(a => PositionalName(a, implementationArity)))}>";
        return type.FullName ?? type.Name;
    }
}
