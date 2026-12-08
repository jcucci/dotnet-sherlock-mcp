using System.Reflection;
using System.Text;

namespace Sherlock.MCP.Runtime;

internal static class XmlDocIdBuilder
{
    private const BindingFlags DeclaredAll =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    public static string? BuildTypeId(Type type)
    {
        if (type.IsGenericParameter || type.HasElementType || type.IsFunctionPointer)
            return null;

        var definition = UnwrapTypeDefinition(type);
        var name = FormatTypeDefinitionName(definition);
        return string.IsNullOrEmpty(name) ? null : $"T:{name}";
    }

    public static string? BuildMemberId(MemberInfo member)
    {
        var open = ResolveOpenMember(member);
        if (open is Type nestedType)
            return BuildTypeId(nestedType);

        if (open.DeclaringType is not { } declaringType)
            return null;

        var openDeclaring = UnwrapTypeDefinition(declaringType);
        var declaringName = FormatTypeDefinitionName(openDeclaring);
        if (string.IsNullOrEmpty(declaringName))
            return null;

        return open switch
        {
            MethodBase method => BuildMethodId(method, declaringName),
            PropertyInfo property => BuildPropertyId(property, declaringName),
            FieldInfo field => $"F:{declaringName}.{EncodeMemberName(field.Name)}",
            EventInfo evt => $"E:{declaringName}.{EncodeMemberName(evt.Name)}",
            _ => null
        };
    }

    public static string? BuildMethodBaseKey(MethodBase method)
    {
        var open = (MethodBase)ResolveOpenMember(method);
        if (open.DeclaringType is not { } declaringType)
            return null;

        var declaringName = FormatTypeDefinitionName(UnwrapTypeDefinition(declaringType));
        return string.IsNullOrEmpty(declaringName)
            ? null
            : $"M:{declaringName}.{EncodeMemberName(open.Name)}";
    }

    public static string? ExtractMethodBaseKey(string memberId)
    {
        if (!memberId.StartsWith("M:", StringComparison.Ordinal))
            return null;

        var sigStart = memberId.IndexOfAny(['(', '~']);
        var withoutSig = sigStart >= 0 ? memberId[..sigStart] : memberId;
        var lastDot = withoutSig.LastIndexOf('.');
        if (lastDot < 0)
            return withoutSig;

        var backtick = withoutSig.IndexOf('`', lastDot + 1);
        return backtick >= 0 ? withoutSig[..backtick] : withoutSig;
    }

    public static MemberInfo ResolveOpenMember(MemberInfo member)
    {
        if (member is MethodInfo { IsGenericMethod: true, IsGenericMethodDefinition: false } mi)
            member = mi.GetGenericMethodDefinition();

        if (member is not Type && member.DeclaringType is { IsGenericType: true, IsGenericTypeDefinition: false } closedDeclaring)
        {
            var openDeclaring = closedDeclaring.GetGenericTypeDefinition();
            try
            {
                var token = member.MetadataToken;
                var openMember = openDeclaring.GetMembers(DeclaredAll)
                    .FirstOrDefault(m => TryGetMetadataToken(m) == token);
                if (openMember != null)
                    return openMember;
            }
            catch
            {
                // Fall back to the provided member when metadata tokens are unavailable.
            }
        }

        return member;
    }

    public static string FormatTypeDefinitionName(Type type)
    {
        type = UnwrapTypeDefinition(type);
        if (type.IsNested && type.DeclaringType is { } declaring)
            return $"{FormatTypeDefinitionName(declaring)}.{type.Name}";

        return string.IsNullOrEmpty(type.Namespace) ? type.Name : $"{type.Namespace}.{type.Name}";
    }

    public static (string? InterfacePrefix, string SimpleName) SplitExplicitInterfaceName(string memberName)
    {
        if (memberName is ".ctor" or ".cctor")
            return (null, memberName);

        var lastDot = memberName.LastIndexOf('.');
        return lastDot > 0
            ? (memberName[..lastDot], memberName[(lastDot + 1)..])
            : (null, memberName);
    }

    public static bool InterfaceMatchesPrefix(Type iface, string prefix)
    {
        var defName = Safe(() => FormatTypeDefinitionName(iface));
        if (string.Equals(defName, prefix, StringComparison.Ordinal))
            return true;

        var friendly = Safe(() => TypeNameFormatter.FriendlyFullName(iface).Replace('+', '.'));
        if (string.Equals(friendly, prefix, StringComparison.Ordinal))
            return true;

        var fullNoSpace = friendly?.Replace(" ", string.Empty, StringComparison.Ordinal);
        return string.Equals(fullNoSpace, prefix.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    public static string EncodeMemberName(string name)
    {
        if (name.IndexOf('.') < 0)
            return name;

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(ch switch
            {
                '.' => '#',
                '<' => '{',
                '>' => '}',
                _ => ch
            });
        }

        return sb.ToString();
    }

    public static string FormatParameterType(Type type, Type[]? declaringTypeArgs = null)
    {
        if (type.IsByRef)
            return FormatParameterType(type.GetElementType()!, declaringTypeArgs) + "@";

        if (type.IsPointer)
            return FormatParameterType(type.GetElementType()!, declaringTypeArgs) + "*";

        if (type.IsArray)
        {
            var rank = type.GetArrayRank();
            var suffix = rank == 1 && type.IsSZArray
                ? "[]"
                : $"[{string.Join(",", Enumerable.Repeat("0:", rank))}]";
            return FormatParameterType(type.GetElementType()!, declaringTypeArgs) + suffix;
        }

        if (type.IsGenericParameter)
        {
            if (type.IsGenericMethodParameter)
                return $"``{type.GenericParameterPosition}";

            if (declaringTypeArgs != null && type.GenericParameterPosition < declaringTypeArgs.Length)
                return FormatParameterType(declaringTypeArgs[type.GenericParameterPosition], declaringTypeArgs: null);

            return $"`{type.GenericParameterPosition}";
        }

        if (type.IsFunctionPointer)
            return FormatFunctionPointer(type, declaringTypeArgs);

        return FormatNamedType(type, declaringTypeArgs);
    }

    private static string BuildMethodId(MethodBase method, string declaringName)
    {
        var name = EncodeMemberName(method.Name);
        var genericArity = method is MethodInfo { IsGenericMethod: true } mi
            ? $"``{mi.GetGenericArguments().Length}"
            : string.Empty;

        var paramTypes = method.GetParameters()
            .Select(p => FormatParameterType(p.ParameterType))
            .ToArray();
        var signature = paramTypes.Length > 0 ? $"({string.Join(",", paramTypes)})" : string.Empty;

        var returnSuffix = method is MethodInfo { Name: "op_Implicit" or "op_Explicit" } conv
            ? $"~{FormatParameterType(conv.ReturnType)}"
            : string.Empty;

        return $"M:{declaringName}.{name}{genericArity}{signature}{returnSuffix}";
    }

    private static string BuildPropertyId(PropertyInfo property, string declaringName)
    {
        var name = EncodeMemberName(property.Name);
        var indexParams = property.GetIndexParameters()
            .Select(p => FormatParameterType(p.ParameterType))
            .ToArray();
        var signature = indexParams.Length > 0 ? $"({string.Join(",", indexParams)})" : string.Empty;
        return $"P:{declaringName}.{name}{signature}";
    }

    private static string FormatNamedType(Type type, Type[]? declaringTypeArgs)
    {
        var def = UnwrapTypeDefinition(type);
        var allArgs = type.IsGenericType ? type.GetGenericArguments() : [];

        var chain = new List<Type>(4);
        for (Type? current = def; current != null; current = current.IsNested ? current.DeclaringType : null)
            chain.Add(current);
        chain.Reverse();

        var sb = new StringBuilder();
        var prevArity = 0;
        var argOffset = 0;

        for (var i = 0; i < chain.Count; i++)
        {
            if (i > 0)
                sb.Append('.');

            var segment = chain[i];
            if (i == 0 && !string.IsNullOrEmpty(segment.Namespace))
            {
                sb.Append(segment.Namespace);
                sb.Append('.');
            }

            var totalArity = segment.IsGenericType ? segment.GetGenericArguments().Length : 0;
            var ownArity = totalArity - prevArity;
            prevArity = totalArity;

            sb.Append(StripArity(segment.Name));

            if (ownArity > 0)
            {
                sb.Append('{');
                for (var j = 0; j < ownArity; j++)
                {
                    if (j > 0)
                        sb.Append(',');
                    sb.Append(FormatParameterType(allArgs[argOffset + j], declaringTypeArgs));
                }
                sb.Append('}');
                argOffset += ownArity;
            }
        }

        return sb.ToString();
    }

    private static string FormatFunctionPointer(Type type, Type[]? declaringTypeArgs)
    {
        try
        {
            var paramTypes = type.GetFunctionPointerParameterTypes()
                .Select(p => FormatParameterType(p, declaringTypeArgs));
            var returnType = FormatParameterType(type.GetFunctionPointerReturnType(), declaringTypeArgs);
            return $"delegate*{{{string.Join(",", paramTypes.Append(returnType))}}}";
        }
        catch
        {
            return "System.IntPtr";
        }
    }

    private static Type UnwrapTypeDefinition(Type type) =>
        type.IsGenericType && !type.IsGenericTypeDefinition ? type.GetGenericTypeDefinition() : type;

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static int TryGetMetadataToken(MemberInfo member)
    {
        try { return member.MetadataToken; }
        catch { return 0; }
    }

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }
}
