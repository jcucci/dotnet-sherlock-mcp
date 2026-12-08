using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.ExtensionMembers;
using Sherlock.MCP.Runtime.Il;
using Sherlock.MCP.Runtime.Inspection;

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
        var matcher = TypeNameMatcher.Compile(typeName, options.CaseSensitive);
        if (!matcher.IsValid) return [];

        var hits = new ConcurrentBag<ImplementationHit>();

        AssemblyScanner.ScanInParallel(_contexts, assemblyPaths, (path, ctx) =>
        {
            foreach (var candidate in AssemblyScanner.GetScannableTypes(ctx, options, cancellationToken))
            {
                List<string>? matchedInterfaces = null;
                foreach (var iface in AssemblyScanner.GetInterfacesSafe(candidate))
                {
                    if (!matcher.Matches(iface)) continue;
                    matchedInterfaces ??= [];
                    matchedInterfaces.Add(TypeNameFormatter.FriendlyFullName(iface));
                }

                var baseTypeChain = AssemblyScanner.GetBaseTypeChain(candidate);
                List<string>? matchedBases = null;
                foreach (var baseType in baseTypeChain)
                {
                    if (!matcher.Matches(baseType)) continue;
                    matchedBases ??= [];
                    matchedBases.Add(TypeNameFormatter.FriendlyFullName(baseType));
                }

                if (matchedInterfaces == null && matchedBases == null) continue;

                var kind = matchedInterfaces != null ? "interface" : "baseType";
                hits.Add(new ImplementationHit(
                    AssemblyPath: path,
                    TypeFullName: TypeNameFormatter.FriendlyFullName(candidate),
                    Kind: kind,
                    MatchedInterfaces: matchedInterfaces?.ToArray() ?? [],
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
        var matcher = TypeNameMatcher.Compile(typeName, options.CaseSensitive);
        if (!matcher.IsValid) return [];

        var hits = new ConcurrentBag<MethodReturnHit>();
        var flags = AssemblyScanner.BuildMemberFlags(options);

        AssemblyScanner.ScanInParallel(_contexts, assemblyPaths, (path, ctx) =>
        {
            foreach (var candidate in AssemblyScanner.GetScannableTypes(ctx, options, cancellationToken))
            {
                string? declaringName = null;
                string DeclaringName() => declaringName ??= TypeNameFormatter.FriendlyFullName(candidate);

                var extensions = ExtensionMemberReader.CouldHaveExtensions(candidate)
                    ? ExtensionMemberReader.Read(candidate)
                    : null;

                if (extensions != null)
                {
                    foreach (var extension in extensions.Members)
                    {
                        if (extension.Skeleton is not MethodInfo extMethod) continue;
                        if (!options.IncludeNonPublic && !IsPublicExtension(extension)) continue;

                        Type? returnType;
                        try { returnType = extMethod.ReturnType; }
                        catch { continue; }

                        if (!matcher.Matches(returnType)) continue;

                        hits.Add(new MethodReturnHit(
                            AssemblyPath: path,
                            DeclaringTypeFullName: DeclaringName(),
                            MethodName: extMethod.Name,
                            Signature: MemberSignatureFormatter.FormatExtension(extension),
                            ReturnTypeFriendlyName: extension.Normalize(TypeNameFormatter.FriendlyName(returnType)),
                            IsStatic: extension.IsStatic,
                            TypeMetadataName: candidate.FullName));
                    }
                }

                foreach (var method in AssemblyScanner.GetMethodsSafe(candidate, flags))
                {
                    if (extensions != null && extensions.IsImplementation(method)) continue;

                    Type? returnType;
                    try { returnType = method.ReturnType; }
                    catch { continue; }

                    if (!matcher.Matches(returnType)) continue;

                    hits.Add(new MethodReturnHit(
                        AssemblyPath: path,
                        DeclaringTypeFullName: DeclaringName(),
                        MethodName: method.Name,
                        Signature: MemberSignatureFormatter.FormatMethod(method),
                        ReturnTypeFriendlyName: TypeNameFormatter.FriendlyName(returnType),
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
        var matcher = TypeNameMatcher.Compile(typeName, options.CaseSensitive);
        if (!matcher.IsValid) return [];

        var hits = new ConcurrentBag<ExtensionMethodHit>();
        var flags = AssemblyScanner.BuildMemberFlags(options);

        AssemblyScanner.ScanInParallel(_contexts, assemblyPaths, (path, ctx) =>
        {
            foreach (var candidate in AssemblyScanner.GetScannableTypes(ctx, options, cancellationToken))
            {
                if (!ExtensionMemberReader.CouldHaveExtensions(candidate)) continue;

                string? declaringName = null;
                string DeclaringName() => declaringName ??= TypeNameFormatter.FriendlyFullName(candidate);

                var extensions = ExtensionMemberReader.Read(candidate);

                foreach (var extension in extensions.Members)
                {
                    if (!options.IncludeNonPublic && !IsPublicExtension(extension)) continue;
                    if (!matcher.Matches(extension.Receiver.Type)) continue;

                    hits.Add(new ExtensionMethodHit(
                        AssemblyPath: path,
                        DeclaringTypeFullName: DeclaringName(),
                        MethodName: extension.Skeleton.Name,
                        Signature: MemberSignatureFormatter.FormatExtension(extension),
                        ExtendedTypeFriendlyName: TypeNameFormatter.FriendlyName(extension.Receiver.DisplayType),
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

                    if (!matcher.Matches(extendedType)) continue;

                    hits.Add(new ExtensionMethodHit(
                        AssemblyPath: path,
                        DeclaringTypeFullName: DeclaringName(),
                        MethodName: method.Name,
                        Signature: MemberSignatureFormatter.FormatMethod(method),
                        ExtendedTypeFriendlyName: TypeNameFormatter.FriendlyName(extendedType),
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
        var matcher = TypeNameMatcher.Compile(typeName, options.CaseSensitive);
        if (!matcher.IsValid) return new ReferencesResult([], false);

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

        AssemblyScanner.ScanInParallel(
            _contexts,
            assemblyPaths,
            (path, ctx) =>
            {
                var attributeFilter = BuildAttributeFilter(path, matcher);
                foreach (var candidate in AssemblyScanner.GetScannableTypes(ctx, options, cancellationToken))
                {
                    if (Volatile.Read(ref truncated) == 1) return;
                    if (!ScanTypeReferences(path, candidate, matcher, options, flags, attributeFilter, TryAdd)) return;
                }
            },
            progress,
            cancellationToken,
            shouldStop: () => Volatile.Read(ref truncated) == 1);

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

    private static bool ScanTypeReferences(
        string path, Type candidate, CompiledTypeNameMatcher matcher,
        ReverseLookupOptions options, BindingFlags flags, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd)
    {
        string? declaringName = null;
        string DeclaringName() => declaringName ??= TypeNameFormatter.FriendlyFullName(candidate);

        Type? baseType = null;
        try { baseType = candidate.BaseType; } catch { }
        if (FindMatchingType(baseType, matcher) != null)
        {
            var owner = DeclaringName();
            if (!tryAdd(MakeRefHit(path, candidate, owner, "type", owner, "baseType",
                $"{owner} : {TypeNameFormatter.FriendlyName(baseType!)}",
                disambiguator: TypeNameFormatter.FriendlyFullName(baseType!))))
                return false;
        }

        foreach (var iface in AssemblyScanner.GetInterfacesSafe(candidate))
        {
            if (FindMatchingType(iface, matcher) == null) continue;
            var owner = DeclaringName();
            if (!tryAdd(MakeRefHit(path, candidate, owner, "type", owner, "interface",
                $"{owner} : {TypeNameFormatter.FriendlyName(iface)}",
                disambiguator: TypeNameFormatter.FriendlyFullName(iface))))
                return false;
        }

        if (candidate.IsGenericType)
        {
            if (!TryAddGenericConstraintHits(
                path, candidate, DeclaringName, "type", DeclaringName, DeclaringName,
                GetGenericArgumentsSafe(candidate), matcher, tryAdd))
                return false;
        }

        if (!TryAddAttributeHits(path, candidate, DeclaringName, candidate, "type", DeclaringName, DeclaringName, matcher, attributeFilter, tryAdd))
            return false;

        var extensions = ExtensionMemberReader.CouldHaveExtensions(candidate)
            ? ExtensionMemberReader.Read(candidate)
            : null;

        if (extensions != null && !ScanExtensionReferences(path, candidate, DeclaringName, extensions, options, matcher, attributeFilter, tryAdd))
            return false;

        if (!ScanMethodReferences(path, candidate, DeclaringName, extensions, flags, matcher, attributeFilter, tryAdd))
            return false;

        if (!ScanConstructorReferences(path, candidate, DeclaringName, flags, matcher, attributeFilter, tryAdd))
            return false;

        if (!ScanPropertyReferences(path, candidate, DeclaringName, flags, matcher, attributeFilter, tryAdd))
            return false;

        if (!ScanFieldReferences(path, candidate, DeclaringName, flags, matcher, attributeFilter, tryAdd))
            return false;

        return ScanEventReferences(path, candidate, DeclaringName, flags, matcher, attributeFilter, tryAdd);
    }

    private static bool ScanExtensionReferences(
        string path, Type candidate, Func<string> declaringName, ExtensionMemberSet extensions,
        ReverseLookupOptions options, CompiledTypeNameMatcher matcher, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd)
    {
        foreach (var extension in extensions.Members)
        {
            if (!options.IncludeNonPublic && !IsPublicExtension(extension)) continue;

            string? signature = null;
            string ExtSig() => signature ??= MemberSignatureFormatter.FormatExtension(extension);
            var memberKind = extension.Kind;
            var memberName = extension.Skeleton.Name;

            var receiverMatch = FindMatchingType(extension.Receiver.Type, matcher);
            if (receiverMatch != null)
            {
                if (!tryAdd(MakeRefHit(path, candidate, declaringName(), memberKind, memberName, "extensionReceiver",
                    ExtSig(), disambiguator: extension.Normalize(TypeNameFormatter.FriendlyFullName(receiverMatch)),
                    includeSignatureInDedupeKey: true)))
                    return false;
            }

            if (extension.Receiver.TypeParameters.Count > 0)
            {
                if (!TryAddGenericConstraintHits(
                    path, candidate, declaringName, memberKind, () => memberName, ExtSig,
                    extension.Receiver.TypeParameters, matcher, tryAdd,
                    includeSignatureInDedupeKey: true, appendWhereClause: false, normalize: extension.Normalize))
                    return false;
            }

            if (extension.Skeleton is MethodInfo extMethod)
            {
                Type? returnType = null;
                try { returnType = extMethod.ReturnType; } catch { }
                var returnMatch = FindMatchingType(returnType, matcher);
                if (returnMatch != null)
                {
                    if (!tryAdd(MakeRefHit(path, candidate, declaringName(), memberKind, memberName, "return",
                        ExtSig(), disambiguator: extension.Normalize(TypeNameFormatter.FriendlyFullName(returnMatch)),
                        includeSignatureInDedupeKey: true)))
                        return false;
                }

                ParameterInfo[] parameters;
                try { parameters = extMethod.GetParameters(); } catch { parameters = []; }
                foreach (var p in parameters)
                {
                    Type? pt;
                    try { pt = p.ParameterType; } catch { continue; }
                    if (FindMatchingType(pt, matcher) != null)
                    {
                        if (!tryAdd(MakeRefHit(path, candidate, declaringName(), memberKind, memberName, "parameter",
                            ExtSig(), disambiguator: ParameterDisambiguator(p), includeSignatureInDedupeKey: true)))
                            return false;
                    }

                    if (!TryAddParameterAttributeHits(
                        path, candidate, declaringName, p, memberKind, () => memberName, ExtSig,
                        matcher, attributeFilter, tryAdd, includeSignatureInDedupeKey: true))
                        return false;
                }

                if (extMethod.IsGenericMethod)
                {
                    if (!TryAddGenericConstraintHits(
                        path, candidate, declaringName, memberKind, () => memberName, ExtSig,
                        GetGenericArgumentsSafe(extMethod), matcher, tryAdd,
                        includeSignatureInDedupeKey: true, normalize: extension.Normalize))
                        return false;
                }
            }
            else if (extension.Skeleton is PropertyInfo extProp)
            {
                Type? pt = null;
                try { pt = extProp.PropertyType; } catch { }
                var propMatch = FindMatchingType(pt, matcher);
                if (propMatch != null)
                {
                    if (!tryAdd(MakeRefHit(path, candidate, declaringName(), memberKind, memberName, "property",
                        ExtSig(), disambiguator: extension.Normalize(TypeNameFormatter.FriendlyFullName(propMatch)),
                        includeSignatureInDedupeKey: true)))
                        return false;
                }

                foreach (var p in GetIndexParametersSafe(extProp))
                {
                    Type? paramType;
                    try { paramType = p.ParameterType; } catch { continue; }
                    if (FindMatchingType(paramType, matcher) != null)
                    {
                        if (!tryAdd(MakeRefHit(path, candidate, declaringName(), memberKind, memberName, "parameter",
                            ExtSig(), disambiguator: ParameterDisambiguator(p), includeSignatureInDedupeKey: true)))
                            return false;
                    }

                    if (!TryAddParameterAttributeHits(
                        path, candidate, declaringName, p, memberKind, () => memberName, ExtSig,
                        matcher, attributeFilter, tryAdd, includeSignatureInDedupeKey: true))
                        return false;
                }
            }

            if (!TryAddAttributeHits(
                path, candidate, declaringName, extension.Skeleton, memberKind, () => memberName, ExtSig,
                matcher, attributeFilter, tryAdd, includeSignatureInDedupeKey: true, skipExtensionMarker: true))
                return false;
        }

        return true;
    }

    private static bool ScanMethodReferences(
        string path, Type candidate, Func<string> declaringName, ExtensionMemberSet? extensions,
        BindingFlags flags, CompiledTypeNameMatcher matcher, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd)
    {
        foreach (var method in AssemblyScanner.GetMethodsSafe(candidate, flags))
        {
            if (extensions != null && extensions.IsImplementation(method)) continue;

            string? sig = null;
            string MethodSig() => sig ??= MemberSignatureFormatter.FormatMethod(method);

            Type? returnType = null;
            try { returnType = method.ReturnType; } catch { }
            var returnMatch = FindMatchingType(returnType, matcher);
            if (returnMatch != null)
            {
                if (!tryAdd(MakeRefHit(path, candidate, declaringName(), "method", method.Name, "return", MethodSig(),
                    disambiguator: TypeNameFormatter.FriendlyFullName(returnMatch))))
                    return false;
            }

            ParameterInfo[] parameters;
            try { parameters = method.GetParameters(); } catch { parameters = []; }
            foreach (var p in parameters)
            {
                Type? pt;
                try { pt = p.ParameterType; } catch { continue; }
                if (FindMatchingType(pt, matcher) != null)
                {
                    if (!tryAdd(MakeRefHit(path, candidate, declaringName(), "method", method.Name, "parameter", MethodSig(),
                        disambiguator: ParameterDisambiguator(p))))
                        return false;
                }

                if (!TryAddParameterAttributeHits(
                    path, candidate, declaringName, p, "method", () => method.Name, MethodSig, matcher, attributeFilter, tryAdd))
                    return false;
            }

            if (method.IsGenericMethod)
            {
                if (!TryAddGenericConstraintHits(
                    path, candidate, declaringName, "method", () => method.Name, MethodSig,
                    GetGenericArgumentsSafe(method), matcher, tryAdd))
                    return false;
            }

            if (!TryAddAttributeHits(path, candidate, declaringName, method, "method", () => method.Name, MethodSig, matcher, attributeFilter, tryAdd))
                return false;
        }

        return true;
    }

    private static bool ScanConstructorReferences(
        string path, Type candidate, Func<string> declaringName,
        BindingFlags flags, CompiledTypeNameMatcher matcher, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd)
    {
        foreach (var constructor in AssemblyScanner.GetConstructorsSafe(candidate, flags))
        {
            ParameterInfo[] parameters;
            try { parameters = constructor.GetParameters(); } catch { parameters = []; }

            string? sig = null;
            string CtorSig() => sig ??= MemberSignatureFormatter.FormatConstructor(candidate, parameters);

            foreach (var p in parameters)
            {
                Type? pt;
                try { pt = p.ParameterType; } catch { continue; }
                if (FindMatchingType(pt, matcher) != null)
                {
                    if (!tryAdd(MakeRefHit(path, candidate, declaringName(), "constructor", constructor.Name, "parameter",
                        CtorSig(), disambiguator: ParameterDisambiguator(p))))
                        return false;
                }

                if (!TryAddParameterAttributeHits(
                    path, candidate, declaringName, p, "constructor", () => constructor.Name, CtorSig, matcher, attributeFilter, tryAdd))
                    return false;
            }

            if (!TryAddAttributeHits(path, candidate, declaringName, constructor, "constructor", () => constructor.Name, CtorSig, matcher, attributeFilter, tryAdd))
                return false;
        }

        return true;
    }

    private static bool ScanPropertyReferences(
        string path, Type candidate, Func<string> declaringName,
        BindingFlags flags, CompiledTypeNameMatcher matcher, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd)
    {
        foreach (var prop in AssemblyScanner.GetPropertiesSafe(candidate, flags))
        {
            var indexParameters = GetIndexParametersSafe(prop);
            var isIndexer = indexParameters.Length > 0;

            string? sig = null;
            string PropSig() => sig ??= MemberSignatureFormatter.FormatProperty(prop);

            Type? pt = null;
            try { pt = prop.PropertyType; } catch { }
            var propMatch = FindMatchingType(pt, matcher);
            if (propMatch != null)
            {
                if (!tryAdd(MakeRefHit(path, candidate, declaringName(), "property", prop.Name, "property",
                    PropSig(), disambiguator: TypeNameFormatter.FriendlyFullName(propMatch),
                    includeSignatureInDedupeKey: isIndexer)))
                    return false;
            }

            foreach (var p in indexParameters)
            {
                Type? paramType;
                try { paramType = p.ParameterType; } catch { continue; }
                if (FindMatchingType(paramType, matcher) != null)
                {
                    if (!tryAdd(MakeRefHit(path, candidate, declaringName(), "property", prop.Name, "parameter",
                        PropSig(), disambiguator: ParameterDisambiguator(p), includeSignatureInDedupeKey: true)))
                        return false;
                }

                if (!TryAddParameterAttributeHits(
                    path, candidate, declaringName, p, "property", () => prop.Name, PropSig,
                    matcher, attributeFilter, tryAdd, includeSignatureInDedupeKey: true))
                    return false;
            }

            if (!TryAddAttributeHits(
                path, candidate, declaringName, prop, "property", () => prop.Name, PropSig,
                matcher, attributeFilter, tryAdd, includeSignatureInDedupeKey: isIndexer))
                return false;
        }

        return true;
    }

    private static bool ScanFieldReferences(
        string path, Type candidate, Func<string> declaringName,
        BindingFlags flags, CompiledTypeNameMatcher matcher, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd)
    {
        foreach (var field in AssemblyScanner.GetFieldsSafe(candidate, flags))
        {
            string? sig = null;
            string FieldSig() => sig ??= MemberSignatureFormatter.FormatField(field);

            Type? ft = null;
            try { ft = field.FieldType; } catch { }
            var fieldMatch = FindMatchingType(ft, matcher);
            if (fieldMatch != null)
            {
                if (!tryAdd(MakeRefHit(path, candidate, declaringName(), "field", field.Name, "field",
                    FieldSig(), disambiguator: TypeNameFormatter.FriendlyFullName(fieldMatch))))
                    return false;
            }

            if (!TryAddAttributeHits(path, candidate, declaringName, field, "field", () => field.Name, FieldSig, matcher, attributeFilter, tryAdd))
                return false;
        }

        return true;
    }

    private static bool ScanEventReferences(
        string path, Type candidate, Func<string> declaringName,
        BindingFlags flags, CompiledTypeNameMatcher matcher, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd)
    {
        foreach (var evt in AssemblyScanner.GetEventsSafe(candidate, flags))
        {
            string? sig = null;
            string EventSig() => sig ??= MemberSignatureFormatter.FormatEvent(evt);

            Type? et = null;
            try { et = evt.EventHandlerType; } catch { }
            var eventMatch = FindMatchingType(et, matcher);
            if (eventMatch != null)
            {
                if (!tryAdd(MakeRefHit(path, candidate, declaringName(), "event", evt.Name, "event",
                    EventSig(), disambiguator: TypeNameFormatter.FriendlyFullName(eventMatch))))
                    return false;
            }

            if (!TryAddAttributeHits(path, candidate, declaringName, evt, "event", () => evt.Name, EventSig, matcher, attributeFilter, tryAdd))
                return false;
        }

        return true;
    }

    private static bool TryAddGenericConstraintHits(
        string path, Type declaringTypeInfo, Func<string> declaringName, string memberKind,
        Func<string> memberName, Func<string> baseSignature, IReadOnlyList<Type> typeParameters,
        CompiledTypeNameMatcher matcher, Func<ReferenceHit, bool> tryAdd,
        bool includeSignatureInDedupeKey = false, bool appendWhereClause = true, Func<string, string>? normalize = null)
    {
        foreach (var gp in typeParameters)
        {
            if (!gp.IsGenericParameter) continue;

            var isStructConstraint = (gp.GenericParameterAttributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0;
            foreach (var constraint in GetGenericParameterConstraintsSafe(gp))
            {
                if (isStructConstraint && constraint.FullName == "System.ValueType") continue;
                if (FindMatchingType(constraint, matcher) == null) continue;

                var constraintDisplay = TypeNameFormatter.FriendlyName(constraint);
                var constraintFull = TypeNameFormatter.FriendlyFullName(constraint);
                if (normalize != null)
                {
                    constraintDisplay = normalize(constraintDisplay);
                    constraintFull = normalize(constraintFull);
                }

                var sig = appendWhereClause
                    ? $"{baseSignature()} where {gp.Name} : {constraintDisplay}"
                    : baseSignature();
                if (!tryAdd(MakeRefHit(path, declaringTypeInfo, declaringName(), memberKind, memberName(), "genericConstraint",
                    sig, disambiguator: $"{gp.Name}:{constraintFull}",
                    includeSignatureInDedupeKey: includeSignatureInDedupeKey)))
                    return false;
            }
        }

        return true;
    }

    private static bool TryAddAttributeHits(
        string path, Type declaringTypeInfo, Func<string> declaringName, MemberInfo member,
        string memberKind, Func<string> memberName, Func<string> memberSignature,
        CompiledTypeNameMatcher matcher, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd,
        bool includeSignatureInDedupeKey = false, bool skipExtensionMarker = false)
    {
        if (!attributeFilter.ShouldInspect(member)) return true;

        IList<CustomAttributeData> attributes;
        try { attributes = member.GetCustomAttributesData(); }
        catch { return true; }

        return TryAddAttributeHitsCore(
            path, declaringTypeInfo, declaringName, attributes, memberKind, memberName, memberSignature,
            matcher, tryAdd, disambiguatorPrefix: null, includeSignatureInDedupeKey, skipExtensionMarker);
    }

    private static bool TryAddParameterAttributeHits(
        string path, Type declaringTypeInfo, Func<string> declaringName, ParameterInfo parameter,
        string memberKind, Func<string> memberName, Func<string> memberSignature,
        CompiledTypeNameMatcher matcher, AttributeTokenFilter attributeFilter, Func<ReferenceHit, bool> tryAdd,
        bool includeSignatureInDedupeKey = false)
    {
        if (!attributeFilter.ShouldInspect(parameter)) return true;

        IList<CustomAttributeData> attributes;
        try { attributes = parameter.GetCustomAttributesData(); }
        catch { return true; }

        return TryAddAttributeHitsCore(
            path, declaringTypeInfo, declaringName, attributes, memberKind, memberName, memberSignature,
            matcher, tryAdd, disambiguatorPrefix: ParameterDisambiguator(parameter), includeSignatureInDedupeKey, skipExtensionMarker: false);
    }

    private AttributeTokenFilter BuildAttributeFilter(string assemblyPath, CompiledTypeNameMatcher matcher)
    {
        if (_contexts is not IMetadataReaderProvider readers)
            return AttributeTokenFilter.All;

        try
        {
            using var metadata = readers.AcquireMetadata(assemblyPath);
            var md = metadata.Reader;
            var resolver = metadata.Resolver;
            var matchedConstructors = new Dictionary<EntityHandle, bool>();
            HashSet<int>? tokens = null;

            foreach (var handle in md.CustomAttributes)
            {
                var attr = md.GetCustomAttribute(handle);
                if (!matchedConstructors.TryGetValue(attr.Constructor, out var matches))
                {
                    var attrTypeName = ResolveAttributeTypeName(md, resolver, attr.Constructor);
                    matches = attrTypeName != null && MatchesMetadataTypeOrGenericArgs(attrTypeName.AsSpan(), matcher);
                    matchedConstructors[attr.Constructor] = matches;
                }

                if (matches)
                {
                    tokens ??= [];
                    tokens.Add(MetadataTokens.GetToken(attr.Parent));
                }
            }

            return tokens == null ? AttributeTokenFilter.None : AttributeTokenFilter.ForTokens(tokens);
        }
        catch
        {
            return AttributeTokenFilter.All;
        }
    }

    private static string? ResolveAttributeTypeName(MetadataReader md, MetadataTokenResolver resolver, EntityHandle constructor)
    {
        try
        {
            return constructor.Kind switch
            {
                HandleKind.MethodDefinition =>
                    resolver.ResolveTypeToken(MetadataTokens.GetToken(md.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType())),
                HandleKind.MemberReference =>
                    resolver.ResolveTypeToken(MetadataTokens.GetToken(md.GetMemberReference((MemberReferenceHandle)constructor).Parent)),
                _ => null
            };
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    private static bool MatchesMetadataTypeOrGenericArgs(ReadOnlySpan<char> typeName, CompiledTypeNameMatcher matcher)
    {
        if (matcher.Matches(typeName))
            return true;

        var depth = 0;
        var openIndex = -1;
        for (var i = 0; i < typeName.Length; i++)
        {
            switch (typeName[i])
            {
                case '<':
                    if (depth == 0) openIndex = i;
                    depth++;
                    break;
                case '>':
                    if (depth > 0)
                    {
                        depth--;
                        if (depth == 0 && openIndex >= 0)
                        {
                            if (MatchesGenericArgumentList(typeName[(openIndex + 1)..i], matcher))
                                return true;
                            openIndex = -1;
                        }
                    }
                    break;
            }
        }

        return false;
    }

    private static bool MatchesGenericArgumentList(ReadOnlySpan<char> args, CompiledTypeNameMatcher matcher)
    {
        var depth = 0;
        var start = 0;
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
                    if (MatchesMetadataTypeOrGenericArgs(args[start..i].Trim(), matcher))
                        return true;
                    start = i + 1;
                    break;
            }
        }

        return MatchesMetadataTypeOrGenericArgs(args[start..].Trim(), matcher);
    }

    private readonly struct AttributeTokenFilter
    {
        public static readonly AttributeTokenFilter All = new(scanAll: true, tokens: null);
        public static readonly AttributeTokenFilter None = new(scanAll: false, tokens: null);

        private readonly bool _scanAll;
        private readonly HashSet<int>? _tokens;

        private AttributeTokenFilter(bool scanAll, HashSet<int>? tokens)
        {
            _scanAll = scanAll;
            _tokens = tokens;
        }

        public static AttributeTokenFilter ForTokens(HashSet<int> tokens) => new(scanAll: false, tokens);

        public bool ShouldInspect(MemberInfo member)
        {
            if (_scanAll) return true;
            if (_tokens == null) return false;
            try { return _tokens.Contains(member.MetadataToken); }
            catch { return true; }
        }

        public bool ShouldInspect(ParameterInfo parameter)
        {
            if (_scanAll) return true;
            if (_tokens == null) return false;
            try { return _tokens.Contains(parameter.MetadataToken); }
            catch { return true; }
        }
    }

    private static bool TryAddAttributeHitsCore(
        string path, Type declaringTypeInfo, Func<string> declaringName, IList<CustomAttributeData> attributes,
        string memberKind, Func<string> memberName, Func<string> memberSignature,
        CompiledTypeNameMatcher matcher, Func<ReferenceHit, bool> tryAdd,
        string? disambiguatorPrefix, bool includeSignatureInDedupeKey, bool skipExtensionMarker)
    {
        HashSet<string>? seen = null;
        foreach (var attr in attributes)
        {
            Type? attrType;
            try { attrType = attr.AttributeType; }
            catch { continue; }

            if (skipExtensionMarker && attrType.FullName == ExtensionMemberReader.MarkerAttribute) continue;
            if (FindMatchingType(attrType, matcher) == null) continue;

            var attrFullName = TypeNameFormatter.FriendlyFullName(attrType);
            seen ??= new HashSet<string>(StringComparer.Ordinal);
            if (!seen.Add(attrFullName)) continue;

            var disambiguator = disambiguatorPrefix == null ? attrFullName : $"{disambiguatorPrefix}:{attrFullName}";
            var sig = $"[{TypeNameFormatter.FriendlyName(attrType)}] {memberSignature()}";
            if (!tryAdd(MakeRefHit(path, declaringTypeInfo, declaringName(), memberKind, memberName(), "attribute",
                sig, disambiguator: disambiguator, includeSignatureInDedupeKey: includeSignatureInDedupeKey)))
                return false;
        }

        return true;
    }

    private static ReferenceHit MakeRefHit(
        string assemblyPath, Type declaringTypeInfo, string declaringType, string memberKind, string memberName,
        string referenceKind, string signature, string disambiguator, bool includeSignatureInDedupeKey = false)
    {
        var isMethodLike = includeSignatureInDedupeKey ||
            string.Equals(memberKind, "method", StringComparison.Ordinal) ||
            string.Equals(memberKind, "constructor", StringComparison.Ordinal);

        var dedupeKey = isMethodLike
            ? $"{declaringType}|{memberKind}|{memberName}|{referenceKind}|{signature}|{disambiguator}"
            : $"{declaringType}|{memberKind}|{memberName}|{referenceKind}|{disambiguator}";

        return new(assemblyPath, declaringType, memberKind, memberName, referenceKind, signature, dedupeKey, declaringTypeInfo.FullName);
    }

    private static Type? FindMatchingType(Type? container, CompiledTypeNameMatcher matcher)
    {
        if (container == null) return null;
        if (matcher.Matches(container)) return container;

        Type? inner = null;
        try { inner = container.IsGenericType ? null : container.GetElementType(); }
        catch { inner = null; }
        if (inner != null)
        {
            var match = FindMatchingType(inner, matcher);
            if (match != null) return match;
        }

        if (container.IsGenericType)
        {
            Type[] args;
            try { args = container.GetGenericArguments(); } catch { args = []; }
            foreach (var arg in args)
            {
                var match = FindMatchingType(arg, matcher);
                if (match != null) return match;
            }
        }
        return null;
    }

    private static string ParameterDisambiguator(ParameterInfo parameter) =>
        parameter.Name ?? parameter.Position.ToString(CultureInfo.InvariantCulture);

    private static Type[] GetGenericArgumentsSafe(Type type)
    {
        try { return type.GetGenericArguments(); }
        catch { return []; }
    }

    private static Type[] GetGenericArgumentsSafe(MethodInfo method)
    {
        try { return method.GetGenericArguments(); }
        catch { return []; }
    }

    private static Type[] GetGenericParameterConstraintsSafe(Type genericParameter)
    {
        try { return genericParameter.GetGenericParameterConstraints(); }
        catch { return []; }
    }

    private static ParameterInfo[] GetIndexParametersSafe(PropertyInfo property)
    {
        try { return property.GetIndexParameters(); }
        catch { return []; }
    }

    private static bool IsPublicExtension(ExtensionMember extension) => extension.Skeleton switch
    {
        MethodInfo method => method.IsPublic,
        PropertyInfo property => property.GetAccessors(nonPublic: true).Any(a => a.IsPublic),
        _ => false
    };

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
