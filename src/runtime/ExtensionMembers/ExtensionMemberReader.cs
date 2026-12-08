using System.Reflection;
using System.Text;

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

public sealed record ExtensionMember(MemberInfo Skeleton, ExtensionReceiver Receiver, bool IsStatic, IReadOnlyList<MethodInfo> Implementations)
{
    public string Kind => Skeleton is PropertyInfo ? "property" : "method";

    public string Normalize(string text)
    {
        if (Receiver.TypeParameters.Count == 0 || !text.Contains("$T", StringComparison.Ordinal))
            return text;

        StringBuilder? sb = null;
        var copied = 0;
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch is '"' or '\'')
            {
                i = SkipQuotedLiteral(text, i, ch);
                continue;
            }

            if (ch == '$' && i + 2 < text.Length && text[i + 1] == 'T' && char.IsAsciiDigit(text[i + 2])
                && (i == 0 || !IsPrecedingIdentifierChar(text[i - 1])))
            {
                var digitsStart = i + 2;
                var digitsEnd = digitsStart;
                while (digitsEnd < text.Length && char.IsAsciiDigit(text[digitsEnd]))
                    digitsEnd++;

                if ((digitsEnd == text.Length || !IsFollowingIdentifierChar(text[digitsEnd]))
                    && int.TryParse(text.AsSpan(digitsStart, digitsEnd - digitsStart), out var index)
                    && index < Receiver.TypeParameters.Count)
                {
                    sb ??= new StringBuilder(text.Length);
                    sb.Append(text, copied, i - copied);
                    sb.Append(Receiver.TypeParameters[index].Name);
                    copied = digitsEnd;
                    i = digitsEnd;
                    continue;
                }
            }

            i++;
        }

        if (sb == null) return text;
        sb.Append(text, copied, text.Length - copied);
        return sb.ToString();
    }

    public string Qualify(string signature) => $"{Receiver.Declaration} {Normalize(signature)}";

    private static int SkipQuotedLiteral(string text, int start, char quote)
    {
        var i = start + 1;
        while (i < text.Length)
        {
            if (text[i] == '\\')
            {
                i += 2;
                continue;
            }
            if (text[i] == quote)
                return i + 1;
            i++;
        }
        return text.Length;
    }

    private static bool IsPrecedingIdentifierChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch is '_' or '$' or '@' or '.' or '+';

    private static bool IsFollowingIdentifierChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch is '_' or '$';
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

            var implementations = container.GetMethods(Declared)
                .Where(m => m.IsStatic)
                .GroupBy(m => (m.Name, GenericArity(m)))
                .ToDictionary(g => g.Key, g => g.ToArray());
            var members = groupings.SelectMany(grouping => ReadGrouping(grouping, implementations)).ToArray();
            return ExtensionMemberSet.Create(container.Module, members, groupings);
        }
        catch (Exception ex) when (IsResolutionException(ex))
        {
            return ExtensionMemberSet.Empty;
        }
    }

    private static IEnumerable<ExtensionMember> ReadGrouping(
        Type grouping, Dictionary<(string Name, int Arity), MethodInfo[]> implementations)
    {
        Dictionary<string, ExtensionReceiver> receivers;
        int blockArity;
        MemberInfo[] declaredMembers;
        try
        {
            receivers = grouping.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
                .Where(t => t.Name.StartsWith(MarkerPrefix, StringComparison.Ordinal))
                .Select(marker => (marker.Name, Receiver: ReadReceiver(marker)))
                .Where(pair => pair.Receiver != null)
                .ToDictionary(pair => pair.Name, pair => pair.Receiver!, StringComparer.Ordinal);
            blockArity = grouping.IsGenericTypeDefinition ? grouping.GetGenericArguments().Length : 0;
            declaredMembers = grouping.GetMembers(Declared);
        }
        catch (Exception ex) when (IsResolutionException(ex))
        {
            yield break;
        }

        var candidateSignatures = new Dictionary<MethodInfo, (string Return, string[] Parameters)?>();

        foreach (var member in declaredMembers)
        {
            MethodInfo[] accessors;
            string? markerName;
            try
            {
                accessors = member switch
                {
                    PropertyInfo property => property.GetAccessors(nonPublic: true),
                    MethodInfo method when !MemberAnalysisService.IsAccessorMethod(method) => [method],
                    _ => []
                };
                if (accessors.Length == 0) continue;
                markerName = MarkerName(member);
            }
            catch (Exception ex) when (IsResolutionException(ex))
            {
                continue;
            }

            if (markerName == null || !receivers.TryGetValue(markerName, out var receiver)) continue;

            var matched = accessors
                .Select(accessor => FindImplementation(implementations, candidateSignatures, accessor, receiver, blockArity))
                .OfType<MethodInfo>()
                .ToArray();
            yield return new ExtensionMember(member, receiver, accessors[0].IsStatic, matched);
        }
    }

    private static ExtensionReceiver? ReadReceiver(Type marker)
    {
        try
        {
            var parameter = marker.GetMethod(MarkerMethod, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetParameters().FirstOrDefault();
            if (parameter == null) return null;
            Type[] typeParameters = marker.IsGenericTypeDefinition ? marker.GetGenericArguments() : [];
            return new ExtensionReceiver(
                parameter.ParameterType, string.IsNullOrEmpty(parameter.Name) ? null : parameter.Name, typeParameters, ReceiverModifier(parameter));
        }
        catch (Exception ex) when (IsResolutionException(ex))
        {
            return null;
        }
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

    private static MethodInfo? FindImplementation(
        Dictionary<(string Name, int Arity), MethodInfo[]> implementations,
        Dictionary<MethodInfo, (string Return, string[] Parameters)?> candidateSignatures,
        MethodInfo skeleton,
        ExtensionReceiver receiver,
        int blockArity)
    {
        var methodArity = GenericArity(skeleton);
        if (!implementations.TryGetValue((skeleton.Name, blockArity + methodArity), out var candidates))
            return null;

        string[] expectedParameters;
        string expectedReturn;
        try
        {
            var expected = skeleton.GetParameters().Select(p => PositionalName(p.ParameterType, implementationArity: null));
            if (!skeleton.IsStatic)
                expected = expected.Prepend(PositionalName(receiver.Type, implementationArity: null));
            expectedParameters = expected.ToArray();
            expectedReturn = PositionalName(skeleton.ReturnType, implementationArity: null);
        }
        catch (Exception ex) when (IsResolutionException(ex))
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            if (TryGetCandidateSignature(candidate, blockArity, candidateSignatures) is not { } signature)
                continue;
            if (string.Equals(signature.Return, expectedReturn, StringComparison.Ordinal)
                && signature.Parameters.SequenceEqual(expectedParameters, StringComparer.Ordinal))
                return candidate;
        }

        return null;
    }

    private static (string Return, string[] Parameters)? TryGetCandidateSignature(
        MethodInfo candidate,
        int blockArity,
        Dictionary<MethodInfo, (string Return, string[] Parameters)?> cache)
    {
        if (cache.TryGetValue(candidate, out var cached))
            return cached;

        try
        {
            var signature = (
                PositionalName(candidate.ReturnType, blockArity),
                candidate.GetParameters().Select(p => PositionalName(p.ParameterType, blockArity)).ToArray());
            cache[candidate] = signature;
            return signature;
        }
        catch (Exception ex) when (IsResolutionException(ex))
        {
            cache[candidate] = null;
            return null;
        }
    }

    private static bool IsResolutionException(Exception ex) =>
        ex is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException;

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
