using System.Buffers;

namespace Sherlock.MCP.Runtime;

public sealed class CompiledTypeNameMatcher
{
    private static readonly CompiledTypeNameMatcher Invalid = new();
    private static readonly SearchValues<char> NonIdentifierChars = SearchValues.Create(".+/<`[");

    private static readonly Dictionary<string, string> BuiltInToClrName = new(StringComparer.Ordinal)
    {
        ["bool"] = "Boolean",
        ["byte"] = "Byte",
        ["sbyte"] = "SByte",
        ["char"] = "Char",
        ["decimal"] = "Decimal",
        ["double"] = "Double",
        ["float"] = "Single",
        ["int"] = "Int32",
        ["uint"] = "UInt32",
        ["long"] = "Int64",
        ["ulong"] = "UInt64",
        ["object"] = "Object",
        ["short"] = "Int16",
        ["ushort"] = "UInt16",
        ["string"] = "String",
        ["void"] = "Void",
        ["nint"] = "IntPtr",
        ["nuint"] = "UIntPtr"
    };

    private readonly record struct PatternSegment(string Name, int? Arity);

    private readonly PatternSegment[] _segments;
    private readonly StringComparison _comparison;
    private readonly bool _requireFullMatch;
    private readonly CompiledTypeNameMatcher? _nullableInner;

    private CompiledTypeNameMatcher()
    {
        _segments = [];
        _comparison = StringComparison.OrdinalIgnoreCase;
    }

    private CompiledTypeNameMatcher(PatternSegment[] segments, StringComparison comparison, bool requireFullMatch)
    {
        _segments = segments;
        _comparison = comparison;
        _requireFullMatch = requireFullMatch;
    }

    private CompiledTypeNameMatcher(CompiledTypeNameMatcher nullableInner, StringComparison comparison)
    {
        _segments = [];
        _comparison = comparison;
        _nullableInner = nullableInner;
    }

    public bool IsValid => _nullableInner != null || _segments.Length > 0;

    public static CompiledTypeNameMatcher Compile(string? userSuppliedName, bool caseSensitive = false)
    {
        if (string.IsNullOrWhiteSpace(userSuppliedName))
            return Invalid;

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var span = StripAssemblyQualification(userSuppliedName.AsSpan().Trim());
        if (span.IsEmpty)
            return Invalid;

        if (span.Length > 1 && span[^1] == '?')
        {
            var inner = Compile(span[..^1].Trim().ToString(), caseSensitive);
            return inner.IsValid && inner._nullableInner == null
                ? new CompiledTypeNameMatcher(inner, comparison)
                : Invalid;
        }

        if (TryCompileBuiltInAlias(span, caseSensitive, comparison) is { } builtIn)
            return builtIn;

        var segments = ParsePatternSegments(span);
        return segments is { Length: > 0 }
            ? new CompiledTypeNameMatcher(segments, comparison, requireFullMatch: false)
            : Invalid;
    }

    public bool Matches(Type? candidate)
    {
        if (!IsValid || candidate == null || candidate.IsGenericParameter)
            return false;

        while (candidate.IsArray || candidate.IsByRef || candidate.IsPointer)
        {
            candidate = candidate.GetElementType();
            if (candidate == null || candidate.IsGenericParameter)
                return false;
        }

        if (_nullableInner != null)
            return IsClosedNullable(candidate) && _nullableInner.Matches(candidate.GetGenericArguments()[0]);

        return MatchesTypeSegments(candidate);
    }

    public bool Matches(string? metadataName) =>
        !string.IsNullOrEmpty(metadataName) && Matches(metadataName.AsSpan());

    public bool Matches(ReadOnlySpan<char> metadataName)
    {
        if (!IsValid || metadataName.IsEmpty)
            return false;

        metadataName = UnwrapMetadataSuffixes(metadataName.Trim());
        if (metadataName.IsEmpty)
            return false;

        if (_nullableInner != null)
            return MatchesNullableMetadata(metadataName);

        return MatchesMetadataSegments(metadataName);
    }

    private bool MatchesTypeSegments(Type candidate)
    {
        if (_requireFullMatch && candidate.DeclaringType != null)
            return false;

        var patternIndex = _segments.Length - 1;
        Type? current = candidate;
        Type outermost = candidate;

        while (current != null && patternIndex >= 0)
        {
            outermost = current;
            if (!MatchesCandidateSegment(current.Name.AsSpan(), _segments[patternIndex]))
                return false;

            patternIndex--;
            current = current.DeclaringType;
        }

        if (patternIndex < 0)
            return !_requireFullMatch || (current == null && string.IsNullOrEmpty(outermost.Namespace));

        if (current != null)
            return false;

        var ns = outermost.Namespace;
        if (string.IsNullOrEmpty(ns))
            return false;

        return MatchesNamespaceSegments(ns.AsSpan(), patternIndex);
    }

    private bool MatchesNamespaceSegments(ReadOnlySpan<char> ns, int patternIndex)
    {
        var end = ns.Length;

        while (patternIndex >= 0)
        {
            if (end <= 0)
                return false;

            var dot = ns[..end].LastIndexOf('.');
            var segment = dot >= 0 ? ns[(dot + 1)..end] : ns[..end];
            var expected = _segments[patternIndex];

            if (expected.Arity is > 0 || !segment.Equals(expected.Name.AsSpan(), _comparison))
                return false;

            patternIndex--;
            end = dot;
        }

        return !_requireFullMatch || end < 0;
    }

    private bool MatchesNullableMetadata(ReadOnlySpan<char> metadataName)
    {
        if (metadataName.Equals("System.Nullable`1", _comparison))
            return true;

        const string prefix = "System.Nullable<";
        if (metadataName.Length > prefix.Length + 1
            && metadataName.StartsWith(prefix, _comparison)
            && metadataName[^1] == '>')
        {
            var inner = metadataName[prefix.Length..^1].Trim();
            return _nullableInner!.Matches(inner);
        }

        return false;
    }

    private bool MatchesMetadataSegments(ReadOnlySpan<char> metadataName)
    {
        var patternIndex = _segments.Length - 1;
        var segmentEnd = metadataName.Length;
        var depth = 0;

        for (var i = metadataName.Length - 1; i >= 0; i--)
        {
            var c = metadataName[i];
            if (c is '>' or ']')
            {
                depth++;
            }
            else if (c is '<' or '[')
            {
                if (depth > 0) depth--;
            }
            else if (depth == 0 && c is '.' or '+' or '/')
            {
                if (_requireFullMatch && c != '.')
                    return false;

                var segment = metadataName[(i + 1)..segmentEnd];
                if (!MatchesCandidateSegment(segment, _segments[patternIndex]))
                    return false;

                patternIndex--;
                segmentEnd = i;
                if (patternIndex < 0)
                    return !_requireFullMatch;
            }
        }

        if (patternIndex >= 0)
        {
            var firstSegment = metadataName[..segmentEnd];
            if (!MatchesCandidateSegment(firstSegment, _segments[patternIndex]))
                return false;
            patternIndex--;
        }

        return patternIndex < 0;
    }

    private bool MatchesCandidateSegment(ReadOnlySpan<char> segment, PatternSegment expected)
    {
        if (!TryParseCandidateSegment(segment, out var stem, out var arity))
            return false;

        if (!stem.Equals(expected.Name.AsSpan(), _comparison))
            return false;

        return expected.Arity is null || expected.Arity.Value == arity;
    }

    private static bool IsClosedNullable(Type candidate)
    {
        if (!candidate.IsGenericType || candidate.IsGenericTypeDefinition)
            return false;

        try
        {
            return candidate.GetGenericTypeDefinition().FullName == "System.Nullable`1";
        }
        catch
        {
            return false;
        }
    }

    private static CompiledTypeNameMatcher? TryCompileBuiltInAlias(
        ReadOnlySpan<char> span, bool caseSensitive, StringComparison comparison)
    {
        if (span.IndexOfAny(NonIdentifierChars) >= 0)
            return null;

        var lookup = BuiltInToClrName.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(span, out var exactClr))
            return BuiltInMatcher(exactClr, comparison);

        if (caseSensitive)
            return null;

        foreach (var (alias, clrName) in BuiltInToClrName)
        {
            if (span.Equals(alias.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (span.Equals(clrName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return null;

                return BuiltInMatcher(clrName, comparison);
            }
        }

        return null;
    }

    private static CompiledTypeNameMatcher BuiltInMatcher(string clrName, StringComparison comparison) =>
        new([new PatternSegment("System", 0), new PatternSegment(clrName, 0)], comparison, requireFullMatch: true);

    private static ReadOnlySpan<char> StripAssemblyQualification(ReadOnlySpan<char> span)
    {
        var depth = 0;
        for (var i = 0; i < span.Length; i++)
        {
            switch (span[i])
            {
                case '<' or '[':
                    depth++;
                    break;
                case '>' or ']':
                    if (depth > 0) depth--;
                    break;
                case ',' when depth == 0:
                    return span[..i].Trim();
            }
        }

        return span;
    }

    private static ReadOnlySpan<char> UnwrapMetadataSuffixes(ReadOnlySpan<char> span)
    {
        while (span.Length > 0)
        {
            var last = span[^1];
            if (last is '&' or '*')
            {
                span = span[..^1].TrimEnd();
                continue;
            }

            if (last == ']')
            {
                var open = span.LastIndexOf('[');
                if (open > 0 && IsArrayRankSuffix(span[(open + 1)..^1]))
                {
                    span = span[..open].TrimEnd();
                    continue;
                }
            }

            break;
        }

        return span;
    }

    private static bool IsArrayRankSuffix(ReadOnlySpan<char> inside)
    {
        foreach (var c in inside)
        {
            if (c != ',' && c != ' ')
                return false;
        }

        return true;
    }

    private static PatternSegment[]? ParsePatternSegments(ReadOnlySpan<char> span)
    {
        var segments = new List<PatternSegment>(4);
        var depth = 0;
        var start = 0;

        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (c is '<' or '[')
            {
                depth++;
            }
            else if (c is '>' or ']')
            {
                if (depth == 0) return null;
                depth--;
            }
            else if (depth == 0 && c is '.' or '+' or '/')
            {
                if (!TryParsePatternSegment(span[start..i], out var seg))
                    return null;
                segments.Add(seg);
                start = i + 1;
            }
        }

        if (depth != 0)
            return null;

        if (!TryParsePatternSegment(span[start..], out var last))
            return null;
        segments.Add(last);

        return [.. segments];
    }

    private static bool TryParsePatternSegment(ReadOnlySpan<char> segment, out PatternSegment result)
    {
        segment = segment.Trim();
        if (segment.IsEmpty)
        {
            result = default;
            return false;
        }

        var lt = segment.IndexOf('<');
        if (lt >= 0)
        {
            if (segment[^1] != '>')
            {
                result = default;
                return false;
            }

            var stem = StripBacktick(segment[..lt].TrimEnd());
            if (stem.IsEmpty)
            {
                result = default;
                return false;
            }

            var arity = CountGenericArguments(segment[(lt + 1)..^1]);
            result = new PatternSegment(stem.ToString(), arity);
            return true;
        }

        var bt = segment.IndexOf('`');
        if (bt >= 0)
        {
            var stem = segment[..bt].TrimEnd();
            if (stem.IsEmpty)
            {
                result = default;
                return false;
            }

            var afterTick = segment[(bt + 1)..];
            var bracket = afterTick.IndexOf('[');
            var digits = bracket >= 0 ? afterTick[..bracket] : afterTick;
            if (!int.TryParse(digits, out var arity) || arity <= 0)
            {
                result = default;
                return false;
            }

            result = new PatternSegment(stem.ToString(), arity);
            return true;
        }

        result = new PatternSegment(segment.ToString(), null);
        return true;
    }

    private static bool TryParseCandidateSegment(ReadOnlySpan<char> segment, out ReadOnlySpan<char> stem, out int arity)
    {
        segment = segment.Trim();
        if (segment.IsEmpty)
        {
            stem = default;
            arity = 0;
            return false;
        }

        if (segment[^1] == '>')
        {
            var lt = FindMatchingOpenAngle(segment);
            if (lt <= 0)
            {
                stem = default;
                arity = 0;
                return false;
            }

            stem = StripBacktick(segment[..lt].TrimEnd());
            arity = CountGenericArguments(segment[(lt + 1)..^1]);
            return !stem.IsEmpty;
        }

        var bt = segment.IndexOf('`');
        if (bt >= 0)
        {
            stem = segment[..bt];
            var afterTick = segment[(bt + 1)..];
            var bracket = afterTick.IndexOf('[');
            var digits = bracket >= 0 ? afterTick[..bracket] : afterTick;
            arity = int.TryParse(digits, out var parsed) && parsed >= 0 ? parsed : 0;
            return !stem.IsEmpty;
        }

        stem = segment;
        arity = 0;
        return true;
    }

    private static int FindMatchingOpenAngle(ReadOnlySpan<char> segment)
    {
        var depth = 0;
        for (var i = segment.Length - 1; i >= 0; i--)
        {
            switch (segment[i])
            {
                case '>':
                    depth++;
                    break;
                case '<':
                    depth--;
                    if (depth == 0) return i;
                    break;
            }
        }

        return -1;
    }

    private static int CountGenericArguments(ReadOnlySpan<char> args)
    {
        var count = 1;
        var depth = 0;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case '<' or '[':
                    depth++;
                    break;
                case '>' or ']':
                    if (depth > 0) depth--;
                    break;
                case ',' when depth == 0:
                    count++;
                    break;
            }
        }

        return count;
    }

    private static ReadOnlySpan<char> StripBacktick(ReadOnlySpan<char> span)
    {
        var bt = span.IndexOf('`');
        return bt >= 0 ? span[..bt] : span;
    }
}
