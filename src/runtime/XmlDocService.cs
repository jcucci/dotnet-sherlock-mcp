using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Sherlock.MCP.Runtime.Contracts.XmlDocs;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime;

public class XmlDocService : IXmlDocService
{
    private const int DefaultMaxCachedDocs = 32;
    private const int MaxInheritDocHops = 8;

    private const BindingFlags DeclaredAll =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private sealed class CachedDoc(
        long stampTicks,
        long length,
        Dictionary<string, XElement> membersById,
        Dictionary<string, XElement> firstMethodByBaseKey)
    {
        public long StampTicks { get; } = stampTicks;

        public long Length { get; } = length;

        public Dictionary<string, XElement> MembersById { get; } = membersById;

        public Dictionary<string, XElement> FirstMethodByBaseKey { get; } = firstMethodByBaseKey;

        public long LastAccess;
    }

    private readonly ConcurrentDictionary<string, Lazy<CachedDoc?>> _docs = new(PathComparers.Comparer);
    private readonly int _maxCachedDocs;
    private long _accessCounter;
    private int _count;
    private int _evicting;

    public XmlDocService() : this(DefaultMaxCachedDocs)
    {
    }

    internal XmlDocService(int maxCachedDocs)
    {
        _maxCachedDocs = Math.Max(1, maxCachedDocs);
    }

    internal int CachedDocCount => Volatile.Read(ref _count);

    public XmlDocInfo? GetXmlDocsForType(Type type)
    {
        var doc = LoadDoc(type.Assembly);
        if (doc == null) return null;

        var id = XmlDocIdBuilder.BuildTypeId(type);
        if (id == null || !doc.MembersById.TryGetValue(id, out var el))
            return null;

        var def = type.IsGenericType && !type.IsGenericTypeDefinition ? type.GetGenericTypeDefinition() : type;
        return Extract(InheritanceChain(doc, el, member: null, type: def));
    }

    public XmlDocInfo? GetXmlDocsForMember(MemberInfo member) =>
        GetXmlDocsForMember(member, exactOnly: false);

    public XmlDocInfo? GetXmlDocsForMember(MemberInfo member, bool exactOnly)
    {
        if (member is Type type)
            return GetXmlDocsForType(type);

        var open = XmlDocIdBuilder.ResolveOpenMember(member);
        var doc = LoadDoc(open.Module.Assembly);
        if (doc == null) return null;

        var id = XmlDocIdBuilder.BuildMemberId(open);
        if (id != null && doc.MembersById.TryGetValue(id, out var el))
            return Extract(InheritanceChain(doc, el, member: open, type: null));

        if (!exactOnly && open is MethodBase mb && XmlDocIdBuilder.BuildMethodBaseKey(mb) is { } baseKey
            && doc.FirstMethodByBaseKey.TryGetValue(baseKey, out var fallback))
            return Extract(InheritanceChain(doc, fallback, member: open, type: null));

        return null;
    }

    public XmlDocInfo? GetXmlDocsById(string assemblyPath, string memberId)
    {
        var doc = LoadDoc(assemblyPath);
        return doc != null && doc.MembersById.TryGetValue(memberId, out var el)
            ? Extract(InheritanceChain(doc, el, member: null, type: null))
            : null;
    }

    public IReadOnlyCollection<string> GetDocumentedMemberIds(string assemblyPath) =>
        LoadDoc(assemblyPath)?.MembersById.Keys ?? (IReadOnlyCollection<string>)[];

    private CachedDoc? LoadDoc(Assembly assembly) => LoadDoc(AssemblyLocations.Of(assembly));

    private CachedDoc? LoadDoc(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;

        var key = Path.GetFullPath(path);
        var xmlPath = Path.ChangeExtension(key, ".xml");
        var fileInfo = new FileInfo(xmlPath);
        if (!fileInfo.Exists) return null;

        var stampTicks = fileInfo.LastWriteTimeUtc.Ticks;
        var length = fileInfo.Length;

        while (true)
        {
            if (!_docs.TryGetValue(key, out var lazy))
            {
                var candidate = new Lazy<CachedDoc?>(
                    () => ParseDoc(xmlPath, stampTicks, length),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                if (!_docs.TryAdd(key, candidate))
                    continue;

                Interlocked.Increment(ref _count);
                lazy = candidate;
            }

            var cached = lazy.Value;
            if (cached == null)
            {
                RemoveEntry(key, lazy);
                return null;
            }

            if (cached.StampTicks != stampTicks || cached.Length != length)
            {
                RemoveEntry(key, lazy);
                continue;
            }

            Interlocked.Exchange(ref cached.LastAccess, Interlocked.Increment(ref _accessCounter));
            EvictOverflow(key);
            return cached;
        }
    }

    private static CachedDoc? ParseDoc(string xmlPath, long stampTicks, long length)
    {
        try
        {
            var doc = XDocument.Load(xmlPath);
            var membersById = new Dictionary<string, XElement>(StringComparer.Ordinal);
            var bestMethodByBaseKey = new Dictionary<string, (string Id, XElement Element)>(StringComparer.Ordinal);

            foreach (var el in doc.Descendants("member"))
            {
                var name = (string?)el.Attribute("name");
                if (name == null || !membersById.TryAdd(name, el))
                    continue;

                if (XmlDocIdBuilder.ExtractMethodBaseKey(name) is { } baseKey)
                {
                    if (!bestMethodByBaseKey.TryGetValue(baseKey, out var existing)
                        || string.CompareOrdinal(name, existing.Id) < 0)
                    {
                        bestMethodByBaseKey[baseKey] = (name, el);
                    }
                }
            }

            var firstMethodByBaseKey = new Dictionary<string, XElement>(bestMethodByBaseKey.Count, StringComparer.Ordinal);
            foreach (var pair in bestMethodByBaseKey)
                firstMethodByBaseKey[pair.Key] = pair.Value.Element;

            return new CachedDoc(stampTicks, length, membersById, firstMethodByBaseKey);
        }
        catch
        {
            return null;
        }
    }

    private bool RemoveEntry(string key, Lazy<CachedDoc?> lazy)
    {
        if (!_docs.TryRemove(new KeyValuePair<string, Lazy<CachedDoc?>>(key, lazy)))
            return false;

        Interlocked.Decrement(ref _count);
        return true;
    }

    private void EvictOverflow(string protectedKey)
    {
        if (Volatile.Read(ref _count) <= _maxCachedDocs) return;
        if (Interlocked.CompareExchange(ref _evicting, 1, 0) != 0) return;

        try
        {
            var overflow = Volatile.Read(ref _count) - _maxCachedDocs;
            if (overflow <= 0) return;

            var victims = _docs
                .Where(p => p.Value.IsValueCreated
                    && p.Value.Value != null
                    && !string.Equals(p.Key, protectedKey, PathComparers.Comparison))
                .OrderBy(p => Interlocked.Read(ref p.Value.Value!.LastAccess))
                .Take(overflow)
                .ToArray();

            foreach (var pair in victims)
                RemoveEntry(pair.Key, pair.Value);
        }
        finally
        {
            Volatile.Write(ref _evicting, 0);
        }
    }

    private List<XElement> InheritanceChain(CachedDoc doc, XElement el, MemberInfo? member, Type? type)
    {
        var chain = new List<XElement> { el };
        var visited = new HashSet<XElement> { el };
        var currentDoc = doc;
        var currentMember = member;
        var currentType = type;

        for (var hop = 0; hop < MaxInheritDocHops; hop++)
        {
            var inherit = chain[^1].Element("inheritdoc");
            if (inherit == null)
                break;

            var cref = ((string?)inherit.Attribute("cref"))?.Trim();
            if (!string.IsNullOrEmpty(cref))
            {
                if (!TryResolveCref(cref, currentDoc, currentMember?.DeclaringType ?? currentType, out var targetDoc, out var targetEl, out var targetAssembly)
                    || !visited.Add(targetEl))
                    break;

                chain.Add(targetEl);
                currentDoc = targetDoc;
                (currentMember, currentType) = targetAssembly != null
                    ? ResolveCrefTarget(targetAssembly, cref)
                    : (null, null);
                continue;
            }

            if (currentMember != null)
            {
                if (!TryResolveInheritedMember(currentMember, visited, out var nextMember, out var nextDoc, out var nextEl))
                    break;

                visited.Add(nextEl);
                chain.Add(nextEl);
                currentDoc = nextDoc;
                currentMember = nextMember;
                continue;
            }

            if (currentType != null)
            {
                if (!TryResolveInheritedType(currentType, visited, out var nextType, out var nextDoc, out var nextEl))
                    break;

                visited.Add(nextEl);
                chain.Add(nextEl);
                currentDoc = nextDoc;
                currentType = nextType;
                continue;
            }

            break;
        }

        return chain;
    }

    private bool TryResolveCref(
        string cref,
        CachedDoc currentDoc,
        Type? contextType,
        out CachedDoc targetDoc,
        out XElement targetEl,
        out Assembly? targetAssembly)
    {
        if (currentDoc.MembersById.TryGetValue(cref, out var local))
        {
            targetDoc = currentDoc;
            targetEl = local;
            targetAssembly = contextType?.Assembly;
            return true;
        }

        if (contextType != null)
        {
            var checkedAssemblies = new HashSet<Assembly> { contextType.Assembly };
            foreach (var ancestor in EnumerateAncestorTypes(contextType))
            {
                var def = ancestor.IsGenericType && !ancestor.IsGenericTypeDefinition
                    ? ancestor.GetGenericTypeDefinition()
                    : ancestor;
                if (!checkedAssemblies.Add(def.Assembly))
                    continue;

                var ancestorDoc = LoadDoc(def.Assembly);
                if (ancestorDoc != null && ancestorDoc.MembersById.TryGetValue(cref, out var found))
                {
                    targetDoc = ancestorDoc;
                    targetEl = found;
                    targetAssembly = def.Assembly;
                    return true;
                }
            }
        }

        targetDoc = null!;
        targetEl = null!;
        targetAssembly = null;
        return false;
    }

    private static (MemberInfo? Member, Type? Type) ResolveCrefTarget(Assembly assembly, string cref)
    {
        if (cref.Length <= 2 || cref[1] != ':')
            return (null, null);

        var body = cref[2..];
        if (cref[0] == 'T')
            return (null, FindTypeByDocName(assembly, body));

        if (cref[0] is not ('M' or 'P' or 'F' or 'E'))
            return (null, null);

        var sigStart = body.IndexOfAny(['(', '~']);
        var withoutSig = sigStart >= 0 ? body[..sigStart] : body;
        var lastDot = withoutSig.LastIndexOf('.');
        if (lastDot <= 0)
            return (null, null);

        var declaringType = FindTypeByDocName(assembly, withoutSig[..lastDot]);
        if (declaringType == null)
            return (null, null);

        var members = Safe(() => declaringType.GetMembers(DeclaredAll));
        if (members == null)
            return (null, null);

        foreach (var candidate in members)
        {
            if (string.Equals(Safe(() => XmlDocIdBuilder.BuildMemberId(candidate)), cref, StringComparison.Ordinal))
                return (candidate, null);
        }

        return (null, null);
    }

    private static Type? FindTypeByDocName(Assembly assembly, string docTypeName)
    {
        if (Safe(() => assembly.GetType(docTypeName)) is { } direct)
            return direct;

        var chars = docTypeName.ToCharArray();
        for (var i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] != '.')
                continue;

            chars[i] = '+';
            if (Safe(() => assembly.GetType(new string(chars))) is { } nested)
                return nested;
        }

        return null;
    }

    private bool TryResolveInheritedType(
        Type type,
        HashSet<XElement> visited,
        out Type nextType,
        out CachedDoc nextDoc,
        out XElement nextEl)
    {
        foreach (var ancestor in EnumerateAncestorTypes(type))
        {
            var def = ancestor.IsGenericType && !ancestor.IsGenericTypeDefinition
                ? ancestor.GetGenericTypeDefinition()
                : ancestor;

            var ancestorDoc = LoadDoc(def.Assembly);
            if (ancestorDoc == null) continue;

            var id = XmlDocIdBuilder.BuildTypeId(def);
            if (id != null && ancestorDoc.MembersById.TryGetValue(id, out var el) && !visited.Contains(el))
            {
                nextType = def;
                nextDoc = ancestorDoc;
                nextEl = el;
                return true;
            }
        }

        nextType = null!;
        nextDoc = null!;
        nextEl = null!;
        return false;
    }

    private bool TryResolveInheritedMember(
        MemberInfo member,
        HashSet<XElement> visited,
        out MemberInfo nextMember,
        out CachedDoc nextDoc,
        out XElement nextEl)
    {
        if (member.DeclaringType is { } declaringType)
        {
            foreach (var candidate in EnumerateInheritedMembers(member, declaringType))
            {
                var candidateDoc = LoadDoc(candidate.Module.Assembly);
                if (candidateDoc == null) continue;

                var id = XmlDocIdBuilder.BuildMemberId(candidate);
                if (id != null && candidateDoc.MembersById.TryGetValue(id, out var el) && !visited.Contains(el))
                {
                    nextMember = candidate;
                    nextDoc = candidateDoc;
                    nextEl = el;
                    return true;
                }
            }
        }

        nextMember = null!;
        nextDoc = null!;
        nextEl = null!;
        return false;
    }

    private static IEnumerable<Type> EnumerateAncestorTypes(Type type)
    {
        for (var current = Safe(() => type.BaseType); current != null; current = Safe(() => current.BaseType))
            yield return current;

        if (Safe(() => type.GetInterfaces()) is { } interfaces)
        {
            foreach (var iface in interfaces)
                yield return iface;
        }
    }

    private static IEnumerable<MemberInfo> EnumerateInheritedMembers(MemberInfo member, Type declaringType)
    {
        var (explicitInterfacePrefix, simpleName) = XmlDocIdBuilder.SplitExplicitInterfaceName(member.Name);

        if (explicitInterfacePrefix == null)
        {
            for (var baseType = Safe(() => declaringType.BaseType); baseType != null; baseType = Safe(() => baseType.BaseType))
            {
                var match = FindMatchingMember(baseType, member, simpleName);
                if (match != null)
                    yield return match;
            }
        }

        if (member is ConstructorInfo)
            yield break;

        if (Safe(() => declaringType.GetInterfaces()) is not { } interfaces)
            yield break;

        foreach (var iface in interfaces)
        {
            if (explicitInterfacePrefix != null && !XmlDocIdBuilder.InterfaceMatchesPrefix(iface, explicitInterfacePrefix))
                continue;

            var match = FindMatchingMember(iface, member, simpleName);
            if (match != null)
                yield return match;
        }
    }

    private static MemberInfo? FindMatchingMember(Type targetType, MemberInfo member, string simpleName)
    {
        var def = targetType.IsGenericType && !targetType.IsGenericTypeDefinition
            ? targetType.GetGenericTypeDefinition()
            : targetType;
        var typeArgs = targetType.IsGenericType ? Safe(() => targetType.GetGenericArguments()) : null;

        return member switch
        {
            ConstructorInfo ctor => FindMatchingConstructor(def, typeArgs, ctor),
            MethodInfo method => FindMatchingMethod(def, typeArgs, method, simpleName),
            PropertyInfo prop => FindMatchingProperty(def, typeArgs, prop, simpleName),
            EventInfo => Safe(() => def.GetEvents(DeclaredAll))?.FirstOrDefault(e => string.Equals(e.Name, simpleName, StringComparison.Ordinal)),
            _ => null
        };
    }

    private static ConstructorInfo? FindMatchingConstructor(Type def, Type[]? typeArgs, ConstructorInfo ctor)
    {
        var wantedParams = Safe(() => ctor.GetParameters().Select(p => XmlDocIdBuilder.FormatParameterType(p.ParameterType)).ToArray());
        if (wantedParams == null) return null;

        var candidates = Safe(() => def.GetConstructors(DeclaredAll));
        if (candidates == null) return null;

        foreach (var candidate in candidates)
        {
            if (candidate.IsStatic != ctor.IsStatic) continue;
            if (ParametersMatch(candidate.GetParameters(), typeArgs, wantedParams))
                return candidate;
        }

        return null;
    }

    private static MethodInfo? FindMatchingMethod(Type def, Type[]? typeArgs, MethodInfo method, string simpleName)
    {
        var wantedArity = method.IsGenericMethod ? method.GetGenericArguments().Length : 0;
        var wantedParams = Safe(() => method.GetParameters().Select(p => XmlDocIdBuilder.FormatParameterType(p.ParameterType)).ToArray());
        if (wantedParams == null) return null;

        var candidates = Safe(() => def.GetMethods(DeclaredAll));
        if (candidates == null) return null;

        foreach (var candidate in candidates)
        {
            if (!string.Equals(candidate.Name, simpleName, StringComparison.Ordinal)) continue;
            var candidateArity = candidate.IsGenericMethod ? candidate.GetGenericArguments().Length : 0;
            if (candidateArity != wantedArity) continue;

            if (ParametersMatch(candidate.GetParameters(), typeArgs, wantedParams))
                return candidate;
        }

        return null;
    }

    private static PropertyInfo? FindMatchingProperty(Type def, Type[]? typeArgs, PropertyInfo property, string simpleName)
    {
        var wantedParams = Safe(() => property.GetIndexParameters().Select(p => XmlDocIdBuilder.FormatParameterType(p.ParameterType)).ToArray());
        if (wantedParams == null) return null;

        var candidates = Safe(() => def.GetProperties(DeclaredAll));
        if (candidates == null) return null;

        foreach (var candidate in candidates)
        {
            if (!string.Equals(candidate.Name, simpleName, StringComparison.Ordinal)) continue;
            if (ParametersMatch(candidate.GetIndexParameters(), typeArgs, wantedParams))
                return candidate;
        }

        return null;
    }

    private static bool ParametersMatch(ParameterInfo[] candidateParams, Type[]? declaringTypeArgs, string[] wantedParams)
    {
        if (candidateParams.Length != wantedParams.Length)
            return false;

        for (var i = 0; i < candidateParams.Length; i++)
        {
            var formatted = Safe(() => XmlDocIdBuilder.FormatParameterType(candidateParams[i].ParameterType, declaringTypeArgs));
            if (!string.Equals(formatted, wantedParams[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static XmlDocInfo Extract(IReadOnlyList<XElement> chain)
    {
        string? GetText(string name) =>
            chain.Select(el => el.Element(name) is { } child ? RenderText(child) : null)
                .FirstOrDefault(text => text != null);

        var @params = chain
            .SelectMany(el => el.Elements("param"))
            .Select(p => (Name: ((string?)p.Attribute("name") ?? string.Empty).Trim(), Text: RenderText(p)))
            .Where(p => p.Name.Length > 0 && p.Text != null)
            .DistinctBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new XmlParamInfo(p.Name, p.Text!))
            .ToArray();

        var typeParams = chain
            .SelectMany(el => el.Elements("typeparam"))
            .Select(p => (Name: ((string?)p.Attribute("name") ?? string.Empty).Trim(), Text: RenderText(p)))
            .Where(p => p.Name.Length > 0 && p.Text != null)
            .DistinctBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new XmlParamInfo(p.Name, p.Text!))
            .ToArray();

        var exceptions = chain
            .SelectMany(el => el.Elements("exception"))
            .Select(e => (Type: FormatCref((string?)e.Attribute("cref") ?? string.Empty), Text: RenderText(e)))
            .Where(e => e.Type.Length > 0 || e.Text != null)
            .DistinctBy(e => (e.Type, e.Text ?? string.Empty))
            .Select(e => new XmlExceptionInfo(e.Type, e.Text ?? string.Empty))
            .ToArray();

        var examples = chain
            .Select(el => el.Elements("example").Select(RenderText).OfType<string>().ToArray())
            .FirstOrDefault(list => list.Length > 0);

        return new XmlDocInfo(
            GetText("summary"),
            GetText("remarks"),
            GetText("returns"),
            @params,
            TypeParams: typeParams.Length > 0 ? typeParams : null,
            Exceptions: exceptions.Length > 0 ? exceptions : null,
            Examples: examples is { Length: > 0 } ? examples : null);
    }

    private static string? RenderText(XElement element)
    {
        var sb = new StringBuilder();
        AppendNodes(element, sb);
        var rendered = sb.ToString().Trim();
        return rendered.Length == 0 ? null : rendered;
    }

    private static void AppendNodes(XElement element, StringBuilder sb)
    {
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XText text:
                    AppendProseText(text.Value, sb);
                    break;

                case XElement child:
                    AppendElement(child, sb);
                    break;
            }
        }
    }

    private static void AppendProseText(string value, StringBuilder sb)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch is '\r' or '\n')
            {
                while (i + 1 < value.Length && value[i + 1] is '\r' or '\n' or ' ' or '\t')
                    i++;

                while (sb.Length > 0 && sb[^1] is ' ' or '\t')
                    sb.Length--;

                if (sb.Length > 0 && sb[^1] != '\n')
                    sb.Append(' ');

                continue;
            }

            sb.Append(ch);
        }
    }

    private static void AppendElement(XElement child, StringBuilder sb)
    {
        switch (child.Name.LocalName)
        {
            case "see":
            case "seealso":
                if (!string.IsNullOrWhiteSpace(child.Value))
                    AppendNodes(child, sb);
                else if ((string?)child.Attribute("cref") is { Length: > 0 } cref)
                    sb.Append(FormatCref(cref));
                else if ((string?)child.Attribute("langword") is { Length: > 0 } langword)
                    sb.Append(langword);
                else if ((string?)child.Attribute("href") is { Length: > 0 } href)
                    sb.Append(href);
                break;

            case "paramref":
            case "typeparamref":
                if (!string.IsNullOrWhiteSpace(child.Value))
                    AppendNodes(child, sb);
                else if ((string?)child.Attribute("name") is { Length: > 0 } name)
                    sb.Append(name);
                break;

            case "c":
                var inline = new StringBuilder();
                AppendNodes(child, inline);
                var code = inline.ToString().Trim();
                if (code.Length > 0)
                {
                    sb.Append('`');
                    sb.Append(code);
                    sb.Append('`');
                }
                break;

            case "code":
                AppendCodeBlock(child.Value, sb);
                break;

            case "para":
                var para = new StringBuilder();
                AppendNodes(child, para);
                var paraText = para.ToString().Trim();
                if (paraText.Length > 0)
                {
                    TrimTrailingWhitespace(sb);
                    if (sb.Length > 0)
                        sb.Append("\n\n");
                    sb.Append(paraText);
                }
                break;

            default:
                AppendNodes(child, sb);
                break;
        }
    }

    private static void AppendCodeBlock(string raw, StringBuilder sb)
    {
        var lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        var start = 0;
        while (start < lines.Length && string.IsNullOrWhiteSpace(lines[start]))
            start++;

        var end = lines.Length - 1;
        while (end >= start && string.IsNullOrWhiteSpace(lines[end]))
            end--;

        if (start > end)
            return;

        var minIndent = int.MaxValue;
        for (var i = start; i <= end; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;

            var indent = 0;
            while (indent < lines[i].Length && lines[i][indent] is ' ' or '\t')
                indent++;
            if (indent < minIndent)
                minIndent = indent;
        }

        if (minIndent == int.MaxValue)
            minIndent = 0;

        TrimTrailingWhitespace(sb);
        if (sb.Length > 0)
            sb.Append("\n\n");

        for (var i = start; i <= end; i++)
        {
            if (i > start)
                sb.Append('\n');

            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var slice = line.Length >= minIndent ? line[minIndent..] : line;
            sb.Append(slice.TrimEnd());
        }
    }

    private static void TrimTrailingWhitespace(StringBuilder sb)
    {
        while (sb.Length > 0 && char.IsWhiteSpace(sb[^1]))
            sb.Length--;
    }

    private static string FormatCref(string cref)
    {
        var trimmed = cref.Trim();
        return trimmed.Length > 2
            && trimmed[1] == ':'
            && trimmed[0] is 'T' or 'M' or 'P' or 'F' or 'E' or 'N' or '!'
            ? trimmed[2..]
            : trimmed;
    }

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }
}
