namespace Sherlock.MCP.Runtime;

internal static class TypeNameFormatter
{
    public static string FriendlyFullName(System.Type type)
    {
        if (type.IsByRef) return FriendlyFullName(type.GetElementType()!) + "&";
        if (type.IsPointer) return FriendlyFullName(type.GetElementType()!) + "*";
        if (type.IsArray)
        {
            var rank = type.GetArrayRank();
            var brackets = rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]";
            return FriendlyFullName(type.GetElementType()!) + brackets;
        }
        if (type.IsGenericParameter) return type.Name;
        if (!type.IsGenericType) return type.FullName ?? type.Name;

        var def = type.GetGenericTypeDefinition();
        var raw = def.FullName ?? def.Name;
        var args = type.GetGenericArguments();
        var consumed = 0;
        var segments = raw.Split('+').Select(segment =>
        {
            var tick = segment.IndexOf('`');
            if (tick < 0 || !int.TryParse(segment.AsSpan(tick + 1), out var arity)) return segment;
            var own = args.Skip(consumed).Take(arity).Select(FriendlyFullName);
            consumed += arity;
            return $"{segment[..tick]}<{string.Join(", ", own)}>";
        });
        return string.Join("+", segments);
    }

    public static string FriendlyName(System.Type type)
    {
        if (type.IsByRef) return FriendlyName(type.GetElementType()!) + "&";
        if (type.IsPointer) return FriendlyName(type.GetElementType()!) + "*";
        if (type.IsArray)
        {
            var rank = type.GetArrayRank();
            var brackets = rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]";
            return FriendlyName(type.GetElementType()!) + brackets;
        }
        if (type.IsGenericParameter) return type.Name;
        if (type.IsGenericType && !type.IsGenericTypeDefinition && type.GetGenericTypeDefinition().FullName == "System.Nullable`1")
            return FriendlyName(type.GetGenericArguments()[0]) + "?";
        if (type.IsGenericType)
            return FormatGenericFriendlyName(type);

        return type.FullName is string fullName && BuiltInTypeNames.TryGetValue(fullName, out var builtInName)
            ? builtInName
            : type.Name;
    }

    private static string FormatGenericFriendlyName(System.Type type)
    {
        var def = type.GetGenericTypeDefinition();
        var args = type.GetGenericArguments();

        if (!def.IsNested)
            return FormatSegment(def.Name, args, 0, out _);

        var chain = new List<System.Type>(4);
        for (System.Type? current = def; current != null; current = current.DeclaringType)
            chain.Add(current);
        chain.Reverse();

        var formatted = new List<string>(chain.Count);
        var consumed = 0;
        var firstGenericIndex = -1;

        for (var i = 0; i < chain.Count; i++)
        {
            var text = FormatSegment(chain[i].Name, args, consumed, out var arity);
            if (arity > 0 && firstGenericIndex < 0)
                firstGenericIndex = i;
            consumed += arity;
            formatted.Add(text);
        }

        if (firstGenericIndex < 0)
            return formatted[^1];

        return firstGenericIndex == formatted.Count - 1
            ? formatted[^1]
            : string.Join(".", formatted.GetRange(firstGenericIndex, formatted.Count - firstGenericIndex));
    }

    private static string FormatSegment(string rawName, System.Type[] args, int offset, out int arity)
    {
        var tick = rawName.IndexOf('`');
        if (tick > 0 && int.TryParse(rawName.AsSpan(tick + 1), out arity) && arity > 0 && offset + arity <= args.Length)
        {
            var own = new string[arity];
            for (var i = 0; i < arity; i++)
                own[i] = FriendlyName(args[offset + i]);
            return $"{rawName[..tick]}<{string.Join(", ", own)}>";
        }

        arity = 0;
        return rawName;
    }

    private static readonly Dictionary<string, string> BuiltInTypeNames = new(StringComparer.Ordinal)
    {
        ["System.Boolean"] = "bool",
        ["System.Byte"] = "byte",
        ["System.SByte"] = "sbyte",
        ["System.Char"] = "char",
        ["System.Decimal"] = "decimal",
        ["System.Double"] = "double",
        ["System.Single"] = "float",
        ["System.Int32"] = "int",
        ["System.UInt32"] = "uint",
        ["System.Int64"] = "long",
        ["System.UInt64"] = "ulong",
        ["System.Int16"] = "short",
        ["System.UInt16"] = "ushort",
        ["System.Object"] = "object",
        ["System.String"] = "string",
        ["System.Void"] = "void"
    };
}
