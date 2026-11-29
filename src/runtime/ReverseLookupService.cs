using System.Collections.Concurrent;
using System.Reflection;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Runtime;

public class ReverseLookupService : IReverseLookupService
{
    private readonly IInspectionContextProvider _contexts;

    public ReverseLookupService() : this(new SharedInspectionContextProvider(new RuntimeOptions()))
    {
    }

    public ReverseLookupService(IInspectionContextProvider contexts) => _contexts = contexts;

    public ImplementationHit[] FindImplementations(
        string[] assemblyPaths, string typeName, ReverseLookupOptions options,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var hits = new ConcurrentBag<ImplementationHit>();

        AssemblyScanner.ScanInParallel(_contexts, assemblyPaths, (path, ctx) =>
        {
            foreach (var candidate in AssemblyScanner.GetScannableTypes(ctx, options, cancellationToken))
            {
                var matchedInterfaces = AssemblyScanner.GetInterfacesSafe(candidate)
                    .Where(i => TypeNameMatcher.Matches(i, typeName, options.CaseSensitive))
                    .Select(TypeNameFormatter.FriendlyFullName)
                    .ToArray();

                var baseTypeChain = AssemblyScanner.GetBaseTypeChain(candidate);
                var matchedBases = baseTypeChain
                    .Where(b => TypeNameMatcher.Matches(b, typeName, options.CaseSensitive))
                    .Select(TypeNameFormatter.FriendlyFullName)
                    .ToArray();

                if (matchedInterfaces.Length == 0 && matchedBases.Length == 0) continue;

                var kind = matchedInterfaces.Length > 0 ? "interface" : "baseType";
                hits.Add(new ImplementationHit(
                    AssemblyPath: path,
                    TypeFullName: TypeNameFormatter.FriendlyFullName(candidate),
                    Kind: kind,
                    MatchedInterfaces: matchedInterfaces,
                    BaseTypeChain: baseTypeChain.Select(TypeNameFormatter.FriendlyFullName).ToArray(),
                    TypeMetadataName: candidate.FullName));
            }
        }, progress, cancellationToken);

        return hits
            .OrderBy(h => h.AssemblyPath, StringComparer.Ordinal)
            .ThenBy(h => h.TypeFullName, StringComparer.Ordinal)
            .ToArray();
    }

    public MethodReturnHit[] FindMethodsReturning(
        string[] assemblyPaths, string typeName, ReverseLookupOptions options,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var hits = new ConcurrentBag<MethodReturnHit>();
        var flags = AssemblyScanner.BuildMemberFlags(options);

        AssemblyScanner.ScanInParallel(_contexts, assemblyPaths, (path, ctx) =>
        {
            foreach (var candidate in AssemblyScanner.GetScannableTypes(ctx, options, cancellationToken))
            {
                foreach (var method in AssemblyScanner.GetMethodsSafe(candidate, flags))
                {
                    Type? returnType;
                    try { returnType = method.ReturnType; }
                    catch { continue; }

                    if (!TypeNameMatcher.Matches(returnType, typeName, options.CaseSensitive)) continue;

                    hits.Add(new MethodReturnHit(
                        AssemblyPath: path,
                        DeclaringTypeFullName: TypeNameFormatter.FriendlyFullName(candidate),
                        MethodName: method.Name,
                        Signature: FormatMethodSignature(method),
                        ReturnTypeFriendlyName: FriendlyTypeName(returnType),
                        IsStatic: method.IsStatic,
                        TypeMetadataName: candidate.FullName));
                }
            }
        }, progress, cancellationToken);

        return hits
            .OrderBy(h => h.AssemblyPath, StringComparer.Ordinal)
            .ThenBy(h => h.DeclaringTypeFullName, StringComparer.Ordinal)
            .ThenBy(h => h.MethodName, StringComparer.Ordinal)
            .ThenBy(h => h.Signature, StringComparer.Ordinal)
            .ToArray();
    }

    public ExtensionMethodHit[] FindExtensionMethodsFor(
        string[] assemblyPaths, string typeName, ReverseLookupOptions options,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var hits = new ConcurrentBag<ExtensionMethodHit>();
        var flags = AssemblyScanner.BuildMemberFlags(options);

        AssemblyScanner.ScanInParallel(_contexts, assemblyPaths, (path, ctx) =>
        {
            foreach (var candidate in AssemblyScanner.GetScannableTypes(ctx, options, cancellationToken))
            {
                if (!IsStaticClass(candidate)) continue;
                var extensions = ExtensionMemberReader.Read(candidate);

                foreach (var extension in extensions.Members)
                {
                    if (!options.IncludeNonPublic && !IsPublicExtension(extension)) continue;
                    if (!TypeNameMatcher.Matches(extension.Receiver.Type, typeName, options.CaseSensitive)) continue;

                    hits.Add(new ExtensionMethodHit(
                        AssemblyPath: path,
                        DeclaringTypeFullName: TypeNameFormatter.FriendlyFullName(candidate),
                        MethodName: extension.Skeleton.Name,
                        Signature: extension.Qualify(extension.Skeleton is MethodInfo skeleton
                            ? FormatMethodSignature(skeleton)
                            : FormatPropertySignature((PropertyInfo)extension.Skeleton)),
                        ExtendedTypeFriendlyName: FriendlyTypeName(extension.Receiver.DisplayType),
                        TypeMetadataName: candidate.FullName,
                        MemberKind: extension.Kind));
                }

                foreach (var method in AssemblyScanner.GetMethodsSafe(candidate, flags))
                {
                    if (!IsExtensionMethod(method) || extensions.IsImplementation(method)) continue;

                    ParameterInfo[] parameters;
                    try { parameters = method.GetParameters(); }
                    catch { continue; }
                    if (parameters.Length == 0) continue;

                    Type extendedType;
                    try { extendedType = parameters[0].ParameterType; }
                    catch { continue; }

                    if (!TypeNameMatcher.Matches(extendedType, typeName, options.CaseSensitive)) continue;

                    hits.Add(new ExtensionMethodHit(
                        AssemblyPath: path,
                        DeclaringTypeFullName: TypeNameFormatter.FriendlyFullName(candidate),
                        MethodName: method.Name,
                        Signature: FormatMethodSignature(method),
                        ExtendedTypeFriendlyName: FriendlyTypeName(extendedType),
                        TypeMetadataName: candidate.FullName));
                }
            }
        }, progress, cancellationToken);

        return hits
            .OrderBy(h => h.AssemblyPath, StringComparer.Ordinal)
            .ThenBy(h => h.DeclaringTypeFullName, StringComparer.Ordinal)
            .ThenBy(h => h.MethodName, StringComparer.Ordinal)
            .ThenBy(h => h.Signature, StringComparer.Ordinal)
            .ToArray();
    }

    public ReferencesResult FindReferences(
        string[] assemblyPaths, string typeName, ReverseLookupOptions options,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var hits = new ConcurrentBag<ReferenceHit>();
        var flags = AssemblyScanner.BuildMemberFlags(options);
        var cap = Math.Max(1, options.HardCap);
        var reserved = 0;
        var truncated = 0;

        bool TryAdd(ReferenceHit hit)
        {
            if (Interlocked.Increment(ref reserved) > cap)
            {
                Interlocked.Exchange(ref truncated, 1);
                return false;
            }
            hits.Add(hit);
            return true;
        }

        AssemblyScanner.ScanInParallel(_contexts, assemblyPaths, (path, ctx) =>
        {
            foreach (var candidate in AssemblyScanner.GetScannableTypes(ctx, options, cancellationToken))
            {
                if (Volatile.Read(ref truncated) == 1) return;

                var declaringName = TypeNameFormatter.FriendlyFullName(candidate);

                Type? baseType = null;
                try { baseType = candidate.BaseType; } catch { }
                if (baseType != null && TypeNameMatcher.Matches(baseType, typeName, options.CaseSensitive))
                {
                    if (!TryAdd(MakeRefHit(path, candidate, "type", declaringName, "baseType",
                        $"{declaringName} : {FriendlyTypeName(baseType)}",
                        disambiguator: TypeNameFormatter.FriendlyFullName(baseType)))) return;
                }

                foreach (var iface in AssemblyScanner.GetInterfacesSafe(candidate))
                {
                    if (!TypeNameMatcher.Matches(iface, typeName, options.CaseSensitive)) continue;
                    if (!TryAdd(MakeRefHit(path, candidate, "type", declaringName, "interface",
                        $"{declaringName} : {FriendlyTypeName(iface)}",
                        disambiguator: TypeNameFormatter.FriendlyFullName(iface)))) return;
                }

                if (candidate.IsGenericType)
                {
                    Type[] args;
                    try { args = candidate.GetGenericArguments(); } catch { args = Array.Empty<Type>(); }
                    foreach (var arg in args)
                    {
                        if (!TypeNameMatcher.Matches(arg, typeName, options.CaseSensitive)) continue;
                        if (!TryAdd(MakeRefHit(path, candidate, "type", declaringName, "genericArg",
                            $"{declaringName}<{FriendlyTypeName(arg)}>",
                            disambiguator: TypeNameFormatter.FriendlyFullName(arg)))) return;
                    }
                }

                foreach (var method in AssemblyScanner.GetMethodsSafe(candidate, flags))
                {
                    var sig = FormatMethodSignature(method);

                    Type? returnType = null;
                    try { returnType = method.ReturnType; } catch { }
                    var returnMatch = FindMatchingType(returnType, typeName, options.CaseSensitive);
                    if (returnMatch != null)
                    {
                        if (!TryAdd(MakeRefHit(path, candidate, "method", method.Name, "return", sig,
                            disambiguator: TypeNameFormatter.FriendlyFullName(returnMatch)))) return;
                    }

                    ParameterInfo[] parameters;
                    try { parameters = method.GetParameters(); } catch { parameters = Array.Empty<ParameterInfo>(); }
                    foreach (var p in parameters)
                    {
                        Type? pt;
                        try { pt = p.ParameterType; } catch { continue; }
                        if (FindMatchingType(pt, typeName, options.CaseSensitive) == null) continue;
                        if (!TryAdd(MakeRefHit(path, candidate, "method", method.Name, "parameter", sig,
                            disambiguator: p.Name ?? p.Position.ToString(System.Globalization.CultureInfo.InvariantCulture)))) return;
                    }
                }

                foreach (var constructor in AssemblyScanner.GetConstructorsSafe(candidate, flags))
                {
                    ParameterInfo[] parameters;
                    try { parameters = constructor.GetParameters(); } catch { continue; }
                    foreach (var p in parameters)
                    {
                        Type? pt;
                        try { pt = p.ParameterType; } catch { continue; }
                        if (FindMatchingType(pt, typeName, options.CaseSensitive) == null) continue;
                        if (!TryAdd(MakeRefHit(path, candidate, "constructor", constructor.Name, "parameter",
                            $"{FriendlyTypeName(candidate)}({FormatParameters(parameters)})",
                            disambiguator: p.Name ?? p.Position.ToString(System.Globalization.CultureInfo.InvariantCulture)))) return;
                    }
                }

                foreach (var prop in AssemblyScanner.GetPropertiesSafe(candidate, flags))
                {
                    Type? pt;
                    try { pt = prop.PropertyType; } catch { continue; }
                    var propMatch = FindMatchingType(pt, typeName, options.CaseSensitive);
                    if (propMatch == null) continue;
                    if (!TryAdd(MakeRefHit(path, candidate, "property", prop.Name, "property",
                        $"{FriendlyTypeName(pt)} {prop.Name}",
                        disambiguator: TypeNameFormatter.FriendlyFullName(propMatch)))) return;
                }

                foreach (var field in AssemblyScanner.GetFieldsSafe(candidate, flags))
                {
                    Type? ft;
                    try { ft = field.FieldType; } catch { continue; }
                    var fieldMatch = FindMatchingType(ft, typeName, options.CaseSensitive);
                    if (fieldMatch == null) continue;
                    if (!TryAdd(MakeRefHit(path, candidate, "field", field.Name, "field",
                        $"{FriendlyTypeName(ft)} {field.Name}",
                        disambiguator: TypeNameFormatter.FriendlyFullName(fieldMatch)))) return;
                }

                foreach (var evt in AssemblyScanner.GetEventsSafe(candidate, flags))
                {
                    Type? et;
                    try { et = evt.EventHandlerType; } catch { continue; }
                    var eventMatch = FindMatchingType(et, typeName, options.CaseSensitive);
                    if (eventMatch == null) continue;
                    if (!TryAdd(MakeRefHit(path, candidate, "event", evt.Name, "event",
                        $"event {FriendlyTypeName(et!)} {evt.Name}",
                        disambiguator: TypeNameFormatter.FriendlyFullName(eventMatch)))) return;
                }
            }
        }, progress, cancellationToken);

        var sorted = hits
            .OrderBy(h => h.AssemblyPath, StringComparer.Ordinal)
            .ThenBy(h => h.DeclaringTypeFullName, StringComparer.Ordinal)
            .ThenBy(h => h.MemberKind, StringComparer.Ordinal)
            .ThenBy(h => h.MemberName, StringComparer.Ordinal)
            .ThenBy(h => h.ReferenceKind, StringComparer.Ordinal)
            .ThenBy(h => h.DedupeKey, StringComparer.Ordinal)
            .ToArray();

        return new ReferencesResult(sorted, truncated == 1);
    }

    private static ReferenceHit MakeRefHit(
        string assemblyPath, Type declaringTypeInfo, string memberKind, string memberName,
        string referenceKind, string signature, string disambiguator)
    {
        var declaringType = TypeNameFormatter.FriendlyFullName(declaringTypeInfo);
        var isMethodLike =
            string.Equals(memberKind, "method", StringComparison.Ordinal) ||
            string.Equals(memberKind, "constructor", StringComparison.Ordinal);

        var dedupeKey = isMethodLike
            ? $"{declaringType}|{memberKind}|{memberName}|{referenceKind}|{signature}|{disambiguator}"
            : $"{declaringType}|{memberKind}|{memberName}|{referenceKind}|{disambiguator}";

        return new(assemblyPath, declaringType, memberKind, memberName, referenceKind, signature, dedupeKey, declaringTypeInfo.FullName);
    }

    private static Type? FindMatchingType(Type? container, string userName, bool caseSensitive)
    {
        if (container == null) return null;
        if (TypeNameMatcher.Matches(container, userName, caseSensitive)) return container;

        Type? inner = null;
        try { inner = container.IsGenericType ? null : container.GetElementType(); }
        catch { inner = null; }
        if (inner != null)
        {
            var match = FindMatchingType(inner, userName, caseSensitive);
            if (match != null) return match;
        }

        if (container.IsGenericType)
        {
            Type[] args;
            try { args = container.GetGenericArguments(); } catch { args = Array.Empty<Type>(); }
            foreach (var arg in args)
            {
                var match = FindMatchingType(arg, userName, caseSensitive);
                if (match != null) return match;
            }
        }
        return null;
    }

    private static string FormatMethodSignature(MethodInfo m)
    {
        string ret;
        try { ret = FriendlyTypeName(m.ReturnType); }
        catch { ret = "?"; }

        ParameterInfo[] parameters;
        try { parameters = m.GetParameters(); }
        catch { parameters = Array.Empty<ParameterInfo>(); }

        return $"{ret} {m.Name}({FormatParameters(parameters)})";
    }

    private static string FormatParameters(ParameterInfo[] parameters) =>
        string.Join(", ", parameters.Select(p =>
        {
            string pt;
            try { pt = FriendlyTypeName(p.ParameterType); }
            catch { pt = "?"; }
            return $"{pt} {p.Name}";
        }));

    private static string FriendlyTypeName(Type t) => TypeNameFormatter.FriendlyName(t);

    private static bool IsPublicExtension(ExtensionMember extension) => extension.Skeleton switch
    {
        MethodInfo method => method.IsPublic,
        PropertyInfo property => property.GetAccessors(nonPublic: true).Any(a => a.IsPublic),
        _ => false
    };

    private static string FormatPropertySignature(PropertyInfo property)
    {
        string type;
        try { type = FriendlyTypeName(property.PropertyType); }
        catch { type = "?"; }
        var indexParameters = property.GetIndexParameters();
        return indexParameters.Length == 0
            ? $"{type} {property.Name}"
            : $"{type} this[{FormatParameters(indexParameters)}]";
    }

    private static bool IsStaticClass(Type t) => t.IsAbstract && t.IsSealed && !t.IsGenericType;

    private static bool IsExtensionMethod(MethodInfo method)
    {
        if (!method.IsStatic) return false;
        try
        {
            return method.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.ExtensionAttribute");
        }
        catch { return false; }
    }
}
