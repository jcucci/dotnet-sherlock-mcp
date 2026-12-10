using System.Reflection;
using Sherlock.MCP.Runtime.Contracts.Common;
using Sherlock.MCP.Runtime.Contracts.Search;
using Sherlock.MCP.Runtime.ExtensionMembers;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime;

public class SearchService : ISearchService
{
    private readonly IInspectionContextProvider _contexts;

    public SearchService() : this(new SharedInspectionContextProvider(new RuntimeOptions()))
    {
    }

    public SearchService(IInspectionContextProvider contexts) => _contexts = contexts;

    public PagedResult<MemberSearchHit> SearchMembers(
        string assemblyPath, string nameContains, SearchOptions options, int offset, int pageSize,
        IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default)
    {
        var comparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var flags = BuildMemberFlags(options);

        var wantsType = WantsKind(options, "type");
        var wantsMethod = WantsKind(options, "method");
        var wantsProperty = WantsKind(options, "property");
        var wantsField = WantsKind(options, "field");
        var wantsEvent = WantsKind(options, "event");

        bool NameMatches(string name) => name.Contains(nameContains, comparison);

        var candidates = new List<Candidate>();

        try
        {
            using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories);
            var ctx = lease.Context;

            foreach (var type in GetScannableTypes(ctx, options))
            {
                cancellationToken.ThrowIfCancellationRequested();

                string? declaringName = null;
                string? metadataName = null;
                string DeclaringName() => declaringName ??= TypeNameFormatter.FriendlyFullName(type);
                string MetadataName() => metadataName ??= type.FullName ?? DeclaringName();

                if (wantsType && NameMatches(type.Name))
                    candidates.Add(new Candidate(DeclaringTypeOf(type), "type", TypeNameFormatter.FriendlyName(type), TokenOf(type), type, MetadataName()));

                ExtensionMemberSet? extensions = null;
                if ((wantsMethod || wantsProperty) && ExtensionMemberReader.CouldHaveExtensions(type))
                    extensions = ExtensionMemberReader.Read(type);

                if (wantsMethod)
                    foreach (var method in GetMethodsSafe(type, flags))
                        if (NameMatches(method.Name) && (extensions == null || !extensions.IsImplementation(method)))
                            candidates.Add(new Candidate(DeclaringName(), "method", method.Name, TokenOf(method), method, MetadataName()));

                if (wantsProperty)
                    foreach (var prop in GetPropertiesSafe(type, flags))
                        if (NameMatches(prop.Name))
                            candidates.Add(new Candidate(DeclaringName(), "property", prop.Name, TokenOf(prop), prop, MetadataName()));

                if (extensions != null)
                {
                    foreach (var extension in extensions.Members)
                    {
                        var isMethod = extension.Skeleton is MethodInfo;
                        if (!(isMethod ? wantsMethod : wantsProperty)) continue;
                        if (NameMatches(extension.Skeleton.Name) && IsVisible(extension, options))
                            candidates.Add(new Candidate(DeclaringName(), isMethod ? "method" : "property", extension.Skeleton.Name, TokenOf(extension.Skeleton), extension, MetadataName()));
                    }
                }

                if (wantsField)
                    foreach (var field in GetFieldsSafe(type, flags))
                        if (NameMatches(field.Name))
                            candidates.Add(new Candidate(DeclaringName(), "field", field.Name, TokenOf(field), field, MetadataName()));

                if (wantsEvent)
                    foreach (var evt in GetEventsSafe(type, flags))
                        if (NameMatches(evt.Name))
                            candidates.Add(new Candidate(DeclaringName(), "event", evt.Name, TokenOf(evt), evt, MetadataName()));
            }

            var sorted = candidates
                .OrderBy(c => c.DeclaringType, StringComparer.Ordinal)
                .ThenBy(c => c.MemberKind, StringComparer.Ordinal)
                .ThenBy(c => c.Name, StringComparer.Ordinal)
                .ThenBy(c => c.Token)
                .ToArray();

            var page = sorted
                .Skip(Math.Max(0, offset))
                .Take(Math.Max(0, pageSize))
                .Select(BuildHit)
                .ToArray();

            return new PagedResult<MemberSearchHit>(sorted.Length, page);
        }
        catch (BadImageFormatException) { return Empty; }
        catch (FileLoadException) { return Empty; }
        catch (FileNotFoundException) { return Empty; }
        catch (ReflectionTypeLoadException) { return Empty; }
        catch (IOException) { return Empty; }
    }

    private static readonly PagedResult<MemberSearchHit> Empty = new(0, Array.Empty<MemberSearchHit>());

    private readonly record struct Candidate(
        string DeclaringType, string MemberKind, string Name, int Token, object Member, string TypeMetadataName);

    private static bool WantsKind(SearchOptions options, string kind) =>
        options.MemberKinds == null || options.MemberKinds.Contains(kind);

    private static MemberSearchHit BuildHit(Candidate c)
    {
        var signature = c.Member switch
        {
            MethodInfo m => MemberSignatureFormatter.FormatMethod(m),
            PropertyInfo p => MemberSignatureFormatter.FormatProperty(p),
            FieldInfo f => MemberSignatureFormatter.FormatField(f),
            EventInfo e => MemberSignatureFormatter.FormatEvent(e),
            Type t => MemberSignatureFormatter.FormatType(t),
            ExtensionMember e => MemberSignatureFormatter.FormatExtension(e),
            _ => c.Name
        };
        return new MemberSearchHit(c.DeclaringType, c.MemberKind, c.Name, signature, c.TypeMetadataName);
    }

    private static bool IsVisible(ExtensionMember extension, SearchOptions options) =>
        options.IncludeNonPublic || extension.Skeleton switch
        {
            MethodInfo method => method.IsPublic,
            PropertyInfo property => property.GetAccessors(nonPublic: true).Any(a => a.IsPublic),
            _ => false
        };

    private static string DeclaringTypeOf(Type type)
    {
        if (type.IsNested && type.DeclaringType != null)
            return TypeNameFormatter.FriendlyFullName(type.DeclaringType);
        return type.Namespace ?? string.Empty;
    }

    private static int TokenOf(MemberInfo member)
    {
        try { return member.MetadataToken; }
        catch { return 0; }
    }

    private static BindingFlags BuildMemberFlags(SearchOptions options)
    {
        var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        if (options.IncludeNonPublic) flags |= BindingFlags.NonPublic;
        return flags;
    }

    private static IEnumerable<Type> GetScannableTypes(IAssemblyInspectionContext ctx, SearchOptions options)
    {
        IEnumerable<Type> types;
        try { types = ctx.GetTypes(); }
        catch { yield break; }

        foreach (var t in types)
        {
            if (t == null) continue;
            if (t.IsGenericParameter) continue;
            if (ExtensionMemberReader.IsSkeletonType(t)) continue;
            if (!options.IncludeNonPublic && !t.IsVisible) continue;
            yield return t;
        }
    }

    private static MethodInfo[] GetMethodsSafe(Type t, BindingFlags flags)
    {
        try { return t.GetMethods(flags).Where(m => !MemberAnalysisService.IsAccessorMethod(m)).ToArray(); }
        catch { return Array.Empty<MethodInfo>(); }
    }

    private static PropertyInfo[] GetPropertiesSafe(Type t, BindingFlags flags)
    {
        try { return t.GetProperties(flags); }
        catch { return Array.Empty<PropertyInfo>(); }
    }

    private static FieldInfo[] GetFieldsSafe(Type t, BindingFlags flags)
    {
        try { return t.GetFields(flags); }
        catch { return Array.Empty<FieldInfo>(); }
    }

    private static EventInfo[] GetEventsSafe(Type t, BindingFlags flags)
    {
        try { return t.GetEvents(flags); }
        catch { return Array.Empty<EventInfo>(); }
    }
}
