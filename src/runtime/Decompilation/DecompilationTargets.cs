using System.Reflection;
using System.Text;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Runtime.Decompilation;

public static class DecompilationTargets
{
    private const string RequiresLocationAttribute = "System.Runtime.CompilerServices.RequiresLocationAttribute";

    private enum ByRefModifier
    {
        None,
        Ref,
        Out,
        In,
        RefReadOnly
    }

    public static IReadOnlyList<MemberInfo> SelectMembers(
        Type type, string memberName, string? parameterTypes, StringComparison comparison, bool includeNonPublic) =>
        SelectMembers(type, memberName, parameterTypes, comparison, includeNonPublic, extensions: null);

    public static IReadOnlyList<MemberInfo> SelectMembers(
        Type type, string memberName, string? parameterTypes, StringComparison comparison, bool includeNonPublic,
        ExtensionMemberSet? extensions)
    {
        var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        if (includeNonPublic) flags |= BindingFlags.NonPublic;

        extensions ??= ExtensionMemberReader.CouldHaveExtensions(type)
            ? ExtensionMemberReader.Read(type)
            : ExtensionMemberSet.Empty;

        var members = Candidates(type, memberName, flags, comparison, extensions, includeNonPublic);
        return parameterTypes == null
            ? members
            : FilterByParameterTypes(members, parameterTypes, comparison, extensions);
    }

    public static IReadOnlyList<MemberInfo> FilterByParameterTypes(
        IReadOnlyList<MemberInfo> members, string parameterTypes, StringComparison comparison) =>
        FilterByParameterTypes(members, parameterTypes, comparison, extensions: null);

    public static IReadOnlyList<MemberInfo> FilterByParameterTypes(
        IReadOnlyList<MemberInfo> members, string parameterTypes, StringComparison comparison, ExtensionMemberSet? extensions)
    {
        var wanted = SplitParameterTypes(parameterTypes);
        return members.Where(m => ParametersMatch(m, wanted, comparison, extensions)).ToArray();
    }

    public static string FormatSignature(MemberInfo member) => member switch
    {
        ConstructorInfo ctor => MemberSignatureFormatter.FormatConstructor(ctor, includeStaticModifier: true),
        MethodInfo method => MemberSignatureFormatter.FormatMethod(method),
        PropertyInfo property => MemberSignatureFormatter.FormatProperty(property),
        FieldInfo field => MemberSignatureFormatter.FormatField(field),
        EventInfo evt => MemberSignatureFormatter.FormatEvent(evt),
        _ => member.Name
    };

    public static IReadOnlyList<string> SplitParameterTypes(string parameterTypes)
    {
        if (string.IsNullOrWhiteSpace(parameterTypes)) return [];

        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < parameterTypes.Length; i++)
        {
            switch (parameterTypes[i])
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')': if (depth > 0) depth--; break;
                case ',' when depth == 0:
                    parts.Add(parameterTypes[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }
        parts.Add(parameterTypes[start..].Trim());
        return parts;
    }

    private static MemberInfo[] Candidates(
        Type type, string memberName, BindingFlags flags, StringComparison comparison,
        ExtensionMemberSet extensions, bool includeNonPublic)
    {
        if (IsStaticConstructorName(memberName))
            return Safe(() => type.TypeInitializer) is { } cctor && (flags.HasFlag(BindingFlags.NonPublic) || cctor.IsPublic) ? [cctor] : [];
        if (IsInstanceConstructorName(memberName))
            return Safe(() => type.GetConstructors(flags))?.Where(c => !c.IsStatic).ToArray<MemberInfo>() ?? [];

        var members = (Safe(() => type.GetMembers(flags)) ?? [])
            .Where(m => m is MethodInfo or PropertyInfo or FieldInfo or EventInfo)
            .Where(m => string.Equals(m.Name, memberName, comparison))
            .ToList();

        if (extensions.Members.Count > 0)
        {
            var seenTokens = members.Select(m => m.MetadataToken).ToHashSet();
            foreach (var extension in extensions.Named(memberName, comparison))
            {
                foreach (var implementation in extension.Implementations)
                {
                    if (!includeNonPublic && !implementation.IsPublic) continue;
                    if (seenTokens.Add(implementation.MetadataToken))
                        members.Add(implementation);
                }
            }
        }

        return [.. members];
    }

    private static bool ParametersMatch(
        MemberInfo member, IReadOnlyList<string> wanted, StringComparison comparison, ExtensionMemberSet? extensions)
    {
        if (ParametersMatchDirect(member, wanted, comparison, extension: null))
            return true;

        if (member is MethodInfo method && extensions?.ForImplementation(method) is { } extension)
            return ParametersMatchDirect(extension.Skeleton, wanted, comparison, extension);

        return false;
    }

    private static bool ParametersMatchDirect(
        MemberInfo member, IReadOnlyList<string> wanted, StringComparison comparison, ExtensionMember? extension)
    {
        var parameters = member switch
        {
            MethodBase method => Safe(method.GetParameters),
            PropertyInfo property => Safe(property.GetIndexParameters),
            _ => null
        };
        if (parameters == null || parameters.Length != wanted.Count) return false;

        return parameters.Zip(wanted).All(pair => TypeMatches(pair.First, pair.Second, comparison, extension));
    }

    private static bool TypeMatches(
        ParameterInfo parameter, string wanted, StringComparison comparison, ExtensionMember? extension)
    {
        var type = Safe(() => parameter.ParameterType);
        if (type == null) return false;

        var (modifier, typeSpec) = ParseModifier(wanted, comparison);
        if (modifier != ByRefModifier.None)
        {
            if (!type.IsByRef || !ByRefModifierMatches(parameter, modifier)) return false;
            var elementType = Safe(() => type.GetElementType());
            return elementType != null && TypeSpecMatches(elementType, typeSpec, comparison, extension);
        }

        return TypeSpecMatches(type, typeSpec, comparison, extension);
    }

    private static bool ByRefModifierMatches(ParameterInfo parameter, ByRefModifier modifier)
    {
        var isOut = parameter.IsOut && !parameter.IsIn;
        var isRefReadOnly = !isOut && AttributeUtils.HasAnyAttribute(
            AttributeUtils.GetCustomAttributesDataSafe(parameter), RequiresLocationAttribute);
        var isIn = !isRefReadOnly && parameter.IsIn && !parameter.IsOut;
        var isRef = !isOut && !isIn && !isRefReadOnly;

        return modifier switch
        {
            ByRefModifier.Out => isOut,
            ByRefModifier.In => isIn,
            ByRefModifier.RefReadOnly => isRefReadOnly,
            ByRefModifier.Ref => isRef,
            _ => false
        };
    }

    private static (ByRefModifier Modifier, string TypeSpec) ParseModifier(string wanted, StringComparison comparison)
    {
        var trimmed = wanted.Trim();
        if (TryConsumeKeyword(trimmed, "ref", comparison, out var afterRef))
        {
            if (TryConsumeKeyword(afterRef, "readonly", comparison, out var afterReadonly))
                return (ByRefModifier.RefReadOnly, afterReadonly);
            return (ByRefModifier.Ref, afterRef);
        }

        if (TryConsumeKeyword(trimmed, "out", comparison, out var afterOut))
            return (ByRefModifier.Out, afterOut);

        if (TryConsumeKeyword(trimmed, "in", comparison, out var afterIn))
            return (ByRefModifier.In, afterIn);

        return (ByRefModifier.None, trimmed);
    }

    private static bool TryConsumeKeyword(string text, string keyword, StringComparison comparison, out string remainder)
    {
        if (text.Length > keyword.Length
            && text.StartsWith(keyword, comparison)
            && char.IsWhiteSpace(text[keyword.Length]))
        {
            remainder = text[(keyword.Length + 1)..].TrimStart();
            return remainder.Length > 0;
        }

        remainder = text;
        return false;
    }

    private static bool TypeSpecMatches(Type type, string wanted, StringComparison comparison, ExtensionMember? extension)
    {
        wanted = wanted.Trim();
        if (wanted.Length == 0) return false;

        if (DirectNameMatches(type, Normalize(wanted), comparison, extension))
            return true;

        if (wanted.EndsWith('&'))
        {
            if (!type.IsByRef) return false;
            var elementType = Safe(() => type.GetElementType());
            return elementType != null && TypeSpecMatches(elementType, wanted[..^1], comparison, extension);
        }
        if (type.IsByRef) return false;

        if (wanted.EndsWith('*'))
        {
            if (!type.IsPointer) return false;
            var elementType = Safe(() => type.GetElementType());
            return elementType != null && TypeSpecMatches(elementType, wanted[..^1], comparison, extension);
        }
        if (type.IsPointer) return false;

        if (wanted.EndsWith(']') && TrySplitArraySuffix(wanted, out var elementSpec, out var rank))
        {
            if (!type.IsArray || SafeValue(type.GetArrayRank, fallback: -1) != rank) return false;
            var elementType = Safe(() => type.GetElementType());
            return elementType != null && TypeSpecMatches(elementType, elementSpec, comparison, extension);
        }

        if (wanted.EndsWith('?'))
        {
            var inner = wanted[..^1];
            if (TryGetNullableUnderlyingType(type) is { } underlying)
                return TypeSpecMatches(underlying, inner, comparison, extension);
            if (SafeValue(() => !type.IsValueType, fallback: false))
                return TypeSpecMatches(type, inner, comparison, extension);
            return false;
        }

        if (IsWrappedTuple(wanted))
        {
            var tupleElements = FlattenValueTuple(type);
            if (tupleElements == null) return false;
            var wantedElements = SplitParameterTypes(wanted[1..^1]);
            if (wantedElements.Count != tupleElements.Length) return false;
            for (var i = 0; i < tupleElements.Length; i++)
            {
                if (!TypeSpecMatches(tupleElements[i], StripTupleElementName(wantedElements[i]), comparison, extension))
                    return false;
            }
            return true;
        }

        if (wanted.Contains('<') && type.IsGenericType
            && TryParseGenericTypeSpec(wanted, out var wantedHead, out var wantedArgs))
        {
            var typeArgs = Safe(type.GetGenericArguments);
            var def = Safe(type.GetGenericTypeDefinition);
            if (def != null && typeArgs != null && typeArgs.Length == wantedArgs.Count
                && GenericDefinitionNameMatches(def, wantedHead, comparison))
            {
                for (var i = 0; i < typeArgs.Length; i++)
                {
                    if (!TypeSpecMatches(typeArgs[i], wantedArgs[i], comparison, extension))
                        return false;
                }
                return true;
            }
        }

        return false;
    }

    private static bool DirectNameMatches(Type type, string normalizedWanted, StringComparison comparison, ExtensionMember? extension)
    {
        string?[] names =
        [
            Safe(() => TypeNameFormatter.FriendlyName(type)),
            Safe(() => TypeNameFormatter.FriendlyFullName(type)),
            Safe(() => type.Name),
            Safe(() => type.FullName)
        ];

        foreach (var name in names)
        {
            if (name == null) continue;
            if (string.Equals(Normalize(name), normalizedWanted, comparison))
                return true;
            if (extension != null)
            {
                var normalized = extension.Normalize(name);
                if (!ReferenceEquals(normalized, name) && string.Equals(Normalize(normalized), normalizedWanted, comparison))
                    return true;
            }
        }

        return false;
    }

    private static Type? TryGetNullableUnderlyingType(Type type)
    {
        if (!type.IsGenericType || type.IsGenericTypeDefinition) return null;
        var def = Safe(type.GetGenericTypeDefinition);
        if (def?.FullName != "System.Nullable`1") return null;
        var args = Safe(type.GetGenericArguments);
        return args is [var underlying] ? underlying : null;
    }

    private static Type[]? FlattenValueTuple(Type type)
    {
        if (!type.IsGenericType || type.IsGenericTypeDefinition) return null;
        var fullName = Safe(() => type.GetGenericTypeDefinition().FullName);
        if (fullName == null || !fullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal))
            return null;

        var elements = new List<Type>();
        var current = type;
        while (true)
        {
            var args = Safe(current.GetGenericArguments);
            if (args == null) return null;
            if (args.Length < 8)
            {
                elements.AddRange(args);
                return [.. elements];
            }

            for (var i = 0; i < 7; i++)
                elements.Add(args[i]);

            var rest = args[7];
            var restName = rest.IsGenericType && !rest.IsGenericTypeDefinition
                ? Safe(() => rest.GetGenericTypeDefinition().FullName)
                : null;
            if (restName == null || !restName.StartsWith("System.ValueTuple`", StringComparison.Ordinal))
            {
                elements.Add(rest);
                return [.. elements];
            }
            current = rest;
        }
    }

    private static bool IsWrappedTuple(string spec)
    {
        if (spec.Length < 2 || spec[0] != '(' || spec[^1] != ')') return false;
        var depth = 0;
        for (var i = 0; i < spec.Length; i++)
        {
            switch (spec[i])
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')': depth--; break;
            }
            if (depth == 0 && i < spec.Length - 1) return false;
        }
        return depth == 0;
    }

    private static string StripTupleElementName(string element)
    {
        var trimmed = element.Trim();
        var depth = 0;
        var lastSpace = -1;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            switch (ch)
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')': if (depth > 0) depth--; break;
                default:
                    if (depth == 0 && char.IsWhiteSpace(ch))
                        lastSpace = i;
                    break;
            }
        }

        if (lastSpace <= 0) return trimmed;
        var tail = trimmed[(lastSpace + 1)..];
        if (!IsIdentifier(tail)) return trimmed;
        return trimmed[..lastSpace].TrimEnd();
    }

    private static bool IsIdentifier(string text)
    {
        if (text.Length == 0) return false;
        var start = text[0] == '@' ? 1 : 0;
        if (start >= text.Length) return false;
        if (!char.IsLetter(text[start]) && text[start] != '_') return false;
        for (var i = start + 1; i < text.Length; i++)
        {
            if (!char.IsLetterOrDigit(text[i]) && text[i] != '_')
                return false;
        }
        return true;
    }

    private static bool TrySplitArraySuffix(string spec, out string elementSpec, out int rank)
    {
        elementSpec = spec;
        rank = 0;
        var close = spec.Length - 1;
        if (close < 2 || spec[close] != ']') return false;

        var commas = 0;
        var open = close - 1;
        while (open >= 0 && spec[open] != '[')
        {
            if (spec[open] == ',') commas++;
            else if (!char.IsWhiteSpace(spec[open])) return false;
            open--;
        }

        if (open <= 0) return false;
        elementSpec = spec[..open];
        rank = commas + 1;
        return true;
    }

    private static bool TryParseGenericTypeSpec(string spec, out string normalizedHead, out List<string> args)
    {
        normalizedHead = string.Empty;
        args = [];
        var head = new StringBuilder(spec.Length);
        var i = 0;
        while (i < spec.Length)
        {
            var ch = spec[i];
            if (ch == '<')
            {
                var depth = 1;
                var start = i + 1;
                var j = start;
                while (j < spec.Length && depth > 0)
                {
                    switch (spec[j])
                    {
                        case '<' or '[' or '(': depth++; break;
                        case '>' or ']' or ')': depth--; break;
                    }
                    j++;
                }
                if (depth != 0 || spec[j - 1] != '>') return false;
                args.AddRange(SplitParameterTypes(spec[start..(j - 1)]));
                i = j;
                continue;
            }

            if (ch is '>' or '(' or ')' or '[' or ']') return false;
            if (!char.IsWhiteSpace(ch)) head.Append(ch);
            i++;
        }

        if (head.Length == 0 || args.Count == 0) return false;
        normalizedHead = head.ToString();
        return true;
    }

    private static bool GenericDefinitionNameMatches(Type def, string normalizedHead, StringComparison comparison)
    {
        var shortName = StripGenericArity(def.Name);
        if (string.Equals(shortName, normalizedHead, comparison))
            return true;

        var fullName = StripGenericArity(def.FullName);
        if (fullName != null)
        {
            if (string.Equals(fullName, normalizedHead, comparison))
                return true;
            if (fullName.Contains('+') && string.Equals(fullName.Replace('+', '.'), normalizedHead, comparison))
                return true;
        }

        if (def.IsNested)
        {
            var chain = new List<string>(4);
            for (var current = def; current != null; current = Safe(() => current.DeclaringType))
                chain.Add(StripGenericArity(current.Name) ?? current.Name);
            chain.Reverse();
            if (string.Equals(string.Join('.', chain), normalizedHead, comparison)
                || string.Equals(string.Join('+', chain), normalizedHead, comparison))
                return true;
        }

        return false;
    }

    private static string? StripGenericArity(string? name)
    {
        if (name == null) return null;
        var segments = name.Split('+');
        for (var i = 0; i < segments.Length; i++)
        {
            var tick = segments[i].IndexOf('`');
            if (tick > 0) segments[i] = segments[i][..tick];
        }
        return string.Join('+', segments);
    }

    private static string Normalize(string typeName) =>
        string.Concat(typeName.Where(c => !char.IsWhiteSpace(c)));

    private static bool IsInstanceConstructorName(string memberName) => memberName is ".ctor" or "ctor";

    private static bool IsStaticConstructorName(string memberName) => memberName is ".cctor" or "cctor";

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }

    private static T SafeValue<T>(Func<T> read, T fallback) where T : struct
    {
        try { return read(); }
        catch { return fallback; }
    }
}
