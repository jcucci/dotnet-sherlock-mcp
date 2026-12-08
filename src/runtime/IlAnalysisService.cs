using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Sherlock.MCP.Runtime.Contracts.Il;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Il;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime;

public class IlAnalysisService : IIlAnalysisService
{
    private const string BaseCallProxyPrefix = "<>n__";

    private readonly IInspectionContextProvider _contexts;
    private readonly IMetadataReaderProvider _readers;

    public IlAnalysisService() : this(new SharedInspectionContextProvider(new RuntimeOptions()))
    {
    }

    private IlAnalysisService(SharedInspectionContextProvider provider) : this(contexts: provider, readers: provider)
    {
    }

    public IlAnalysisService(IInspectionContextProvider contexts, IMetadataReaderProvider readers)
    {
        _contexts = contexts;
        _readers = readers;
    }

    public MethodCallsResult? GetMethodCalls(
        string assemblyPath, string typeName, string methodName, IlAnalysisOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(assemblyPath)) return null;

        var (targetType, targets) = ResolveTargets(assemblyPath, typeName, methodName, options, cancellationToken);
        if (targetType == null || targets.Count == 0) return null;

        var declaringFullName = TypeNameFormatter.FriendlyFullName(targetType);
        var calls = new List<MethodCallInfo>();
        var fieldAccesses = new List<FieldAccessInfo>();
        var anyBodyless = false;

        using (var metadata = _readers.AcquireMetadata(assemblyPath))
        {
            var pe = metadata.PEReader;
            var md = metadata.Reader;
            var resolver = metadata.Resolver;
            var stateMachines = metadata.StateMachines;

            foreach (var method in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var references = TryGetMethodHandle(method.MetadataToken, out var handle)
                    ? ReadBodyReferences(pe, md, resolver, stateMachines, handle)
                    : null;
                if (references == null)
                {
                    anyBodyless = true;
                    continue;
                }

                var sourceMethod = FormatSignature(method);
                foreach (var (tokenRef, resolved) in references)
                {
                    if (IsFieldAccess(tokenRef.Kind))
                        fieldAccesses.Add(new FieldAccessInfo(resolved.Display, FieldAccessName(tokenRef.Kind), sourceMethod));
                    else
                        calls.Add(new MethodCallInfo(resolved.Display, CallKindName(tokenRef.Kind), sourceMethod));
                }
            }
        }

        var distinctCalls = calls
            .GroupBy(c => (c.Target, c.Kind, c.SourceMethod))
            .Select(g => g.First())
            .OrderBy(c => c.Target, StringComparer.Ordinal)
            .ThenBy(c => c.Kind, StringComparer.Ordinal)
            .ThenBy(c => c.SourceMethod, StringComparer.Ordinal)
            .ToArray();

        var distinctFields = fieldAccesses
            .GroupBy(f => (f.Target, f.Access, f.SourceMethod))
            .Select(g => g.First())
            .OrderBy(f => f.Target, StringComparer.Ordinal)
            .ThenBy(f => f.Access, StringComparer.Ordinal)
            .ThenBy(f => f.SourceMethod, StringComparer.Ordinal)
            .ToArray();

        return new MethodCallsResult(declaringFullName, methodName, targets.Count, anyBodyless, distinctCalls, distinctFields);
    }

    public CallGraph? GetCallGraph(
        string assemblyPath, string typeName, string methodName, IlAnalysisOptions options, int depth, int maxNodes,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(assemblyPath)) return null;

        var (targetType, targets) = ResolveTargets(assemblyPath, typeName, methodName, options, cancellationToken);
        if (targetType == null || targets.Count == 0) return null;

        depth = Math.Max(1, depth);
        maxNodes = Math.Max(1, maxNodes);
        var nodes = new Dictionary<string, CallGraphNode>(StringComparer.Ordinal);
        var edges = new List<CallGraphEdge>();
        var edgeKeys = new HashSet<(string, string)>();
        var visited = new HashSet<MethodDefinitionHandle>();
        var queue = new Queue<(MethodDefinitionHandle Handle, string NodeId, int Level)>();
        var anyBodyless = false;
        var truncated = false;

        using (var metadata = _readers.AcquireMetadata(assemblyPath))
        {
            var pe = metadata.PEReader;
            var md = metadata.Reader;
            var resolver = metadata.Resolver;
            var stateMachines = metadata.StateMachines;

            var rootDisplay = resolver.Resolve(targets[0].MetadataToken)?.Display
                ?? $"{TypeNameFormatter.FriendlyFullName(targetType)}.{targets[0].Name}";
            var root = AddNode(nodes, rootDisplay, external: false);
            foreach (var method in targets)
            {
                var handle = (MethodDefinitionHandle)MetadataTokens.EntityHandle(method.MetadataToken);
                if (visited.Add(handle)) queue.Enqueue((handle, root.Id, 0));
            }

            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (handle, fromId, level) = queue.Dequeue();
                var references = ReadBodyReferences(pe, md, resolver, stateMachines, handle);
                if (references == null)
                {
                    if (level == 0) anyBodyless = true;
                    continue;
                }

                foreach (var (tokenRef, resolved) in references)
                {
                    if (IsFieldAccess(tokenRef.Kind)) continue;

                    var local = resolver.LocalMethodDefinition(tokenRef.Token);
                    var display = resolved.Display;
                    if (!nodes.TryGetValue(display, out var node))
                    {
                        if (nodes.Count >= maxNodes)
                        {
                            truncated = true;
                            continue;
                        }
                        node = AddNode(nodes, display, external: local.IsNil);
                    }
                    else if (node.External && !local.IsNil)
                    {
                        node = node with { External = false };
                        nodes[display] = node;
                    }

                    var isFalseSelfLoop = fromId == node.Id && (local.IsNil || local != handle);
                    if (!isFalseSelfLoop && edgeKeys.Add((fromId, node.Id)))
                        edges.Add(new CallGraphEdge(fromId, node.Id, CallKindName(tokenRef.Kind)));

                    if (!local.IsNil && level + 1 < depth && visited.Add(local))
                        queue.Enqueue((local, node.Id, level + 1));
                }
            }
        }

        return new CallGraph(
            TypeNameFormatter.FriendlyFullName(targetType), methodName, targets.Count, anyBodyless, depth,
            nodes.Values.ToArray(), edges.ToArray(), truncated);
    }

    private static CallGraphNode AddNode(Dictionary<string, CallGraphNode> nodes, string display, bool external)
    {
        var node = new CallGraphNode($"n{nodes.Count}", display, external);
        nodes[display] = node;
        return node;
    }

    public InboundCallersResult FindInboundCallers(
        string[] assemblyPaths, string typeName, ReverseLookupOptions options,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var cap = Math.Max(1, options.HardCap);
        var paths = assemblyPaths
            .Where(File.Exists)
            .Distinct(PathComparers.Comparer)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        if (paths.Length == 0)
            return new InboundCallersResult([], false);

        var perAssemblyHits = new List<InboundCallHit>?[paths.Length];
        var perAssemblyTruncated = new bool[paths.Length];
        var completed = new bool[paths.Length];
        var prefixGate = new object();
        var completedPrefix = 0;
        var prefixCount = 0;
        var prefixTruncated = false;
        var stopFromIndex = paths.Length;

        var counter = new ProgressCounter(progress, paths.Length);
        Parallel.For(
            0,
            paths.Length,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
            index =>
            {
                if (index < Volatile.Read(ref stopFromIndex))
                {
                    var (hits, assemblyTruncated) = ScanAssemblyForCallers(
                        paths[index], typeName, options, cap,
                        () => index >= Volatile.Read(ref stopFromIndex),
                        cancellationToken);
                    perAssemblyHits[index] = hits;
                    perAssemblyTruncated[index] = assemblyTruncated;
                }

                lock (prefixGate)
                {
                    completed[index] = true;
                    if (stopFromIndex == paths.Length)
                    {
                        while (completedPrefix < paths.Length && completed[completedPrefix])
                        {
                            prefixCount += perAssemblyHits[completedPrefix]?.Count ?? 0;
                            if (perAssemblyTruncated[completedPrefix]) prefixTruncated = true;
                            completedPrefix++;
                            if (prefixTruncated || prefixCount > cap)
                            {
                                Volatile.Write(ref stopFromIndex, completedPrefix);
                                break;
                            }
                        }
                    }
                }

                counter.Increment(Path.GetFileName(paths[index]));
            });

        var result = new List<InboundCallHit>(Math.Min(cap, Math.Max(prefixCount, 0)));
        var truncated = false;
        var mergeLimit = Volatile.Read(ref stopFromIndex);

        for (var i = 0; i < mergeLimit; i++)
        {
            var hits = perAssemblyHits[i];
            if (hits == null || hits.Count == 0)
            {
                if (perAssemblyTruncated[i]) truncated = true;
                continue;
            }

            hits.Sort(CompareInboundHits);

            var remaining = cap - result.Count;
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }

            if (hits.Count > remaining)
            {
                result.AddRange(hits.GetRange(0, remaining));
                truncated = true;
                break;
            }

            result.AddRange(hits);
            if (perAssemblyTruncated[i])
            {
                truncated = true;
                break;
            }
        }

        return new InboundCallersResult(result.ToArray(), truncated);
    }

    private (List<InboundCallHit> Hits, bool Truncated) ScanAssemblyForCallers(
        string path, string typeName, ReverseLookupOptions options,
        int cap, Func<bool> shouldStop, CancellationToken cancellationToken)
    {
        var hits = new List<InboundCallHit>();
        var truncated = false;

        try
        {
            using var metadata = _readers.AcquireMetadata(path);
            var pe = metadata.PEReader;
            var md = metadata.Reader;
            var resolver = metadata.Resolver;
            var stateMachines = metadata.StateMachines;
            var seen = new HashSet<(string CallerType, string CallerMethod, string ReferenceKind, string Target)>();
            var unwrappedProxies = new HashSet<MethodDefinitionHandle>();
            var proxies = new List<(string CallerType, MethodDefinitionHandle Method, MethodDefinition MethodDef)>();

            bool ScanMethod(string callerType, MethodDefinitionHandle methodHandle, MethodDefinition methodDef)
            {
                string? callerMethod = null;

                bool RecordIfMatch(IlRefKind kind, ResolvedMember resolved)
                {
                    if (!MetadataTypeNameMatcher.Matches(resolved.DeclaringType, typeName, options.CaseSensitive))
                        return true;

                    callerMethod ??= md.GetString(methodDef.Name);
                    var referenceKind = ReferenceKindName(kind);
                    if (!seen.Add((callerType, callerMethod, referenceKind, resolved.Display)))
                        return true;

                    if (hits.Count >= cap)
                    {
                        truncated = true;
                        return false;
                    }

                    hits.Add(new InboundCallHit(path, callerType, callerMethod, referenceKind, resolved.Display));
                    return true;
                }

                if (!stateMachines.TryGetBody(methodHandle, out _) && (methodDef.ImplAttributes & MethodBodyKinds.RuntimeAsyncFlag) == 0)
                {
                    if (!TryGetMethodBody(pe, methodDef, out var il)) return true;

                    foreach (var tokenRef in IlInstructionReader.ReadTokenInstructions(il))
                    {
                        if (resolver.Resolve(tokenRef.Token) is not { } resolved) continue;
                        if (!RecordIfMatch(tokenRef.Kind, resolved)) return false;
                    }
                    return true;
                }

                var references = ReadBodyReferences(pe, md, resolver, stateMachines, methodHandle, unwrappedProxies);
                if (references == null) return true;

                foreach (var (tokenRef, resolved) in references)
                {
                    if (!RecordIfMatch(tokenRef.Kind, resolved))
                        return false;
                }
                return true;
            }

            foreach (var typeHandle in md.TypeDefinitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop()) return (hits, truncated);
                if (stateMachines.IsStateMachineType(typeHandle)) continue;

                var typeDef = md.GetTypeDefinition(typeHandle);
                if (!options.IncludeNonPublic && !IsTypeVisible(md, typeDef)) continue;

                var callerType = resolver.TypeDefName(typeHandle);

                foreach (var methodHandle in typeDef.GetMethods())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (shouldStop()) return (hits, truncated);

                    var methodDef = md.GetMethodDefinition(methodHandle);
                    if (!options.IncludeNonPublic && !IsMethodPublic(methodDef.Attributes)) continue;

                    if (md.StringComparer.StartsWith(methodDef.Name, BaseCallProxyPrefix))
                        proxies.Add((callerType, methodHandle, methodDef));
                    else if (!ScanMethod(callerType, methodHandle, methodDef))
                        return (hits, truncated);
                }
            }

            foreach (var (callerType, proxy, proxyDef) in proxies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop()) return (hits, truncated);
                if (!unwrappedProxies.Contains(proxy) && !ScanMethod(callerType, proxy, proxyDef))
                    return (hits, truncated);
            }
        }
        catch (BadImageFormatException) { }
        catch (FileLoadException) { }
        catch (FileNotFoundException) { }
        catch (IOException) { }

        return (hits, truncated);
    }

    private static int CompareInboundHits(InboundCallHit a, InboundCallHit b)
    {
        var cmp = StringComparer.Ordinal.Compare(a.CallerTypeFullName, b.CallerTypeFullName);
        if (cmp != 0) return cmp;
        cmp = StringComparer.Ordinal.Compare(a.CallerMethod, b.CallerMethod);
        if (cmp != 0) return cmp;
        cmp = StringComparer.Ordinal.Compare(a.ReferenceKind, b.ReferenceKind);
        if (cmp != 0) return cmp;
        return StringComparer.Ordinal.Compare(a.TargetMember, b.TargetMember);
    }

    private (Type? TargetType, List<MethodBase> Targets) ResolveTargets(
        string assemblyPath, string typeName, string methodName, IlAnalysisOptions options, CancellationToken cancellationToken)
    {
        var flags = BuildMemberFlags(options.IncludeNonPublic);
        Type? targetType;
        var targets = new List<MethodBase>();

        using (var lease = _contexts.Acquire(assemblyPath))
        {
            var matches = new List<Type>();
            foreach (var candidate in SafeGetTypes(lease.Context))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TypeNameMatcher.Matches(candidate, typeName, options.CaseSensitive)) matches.Add(candidate);
            }

            var comparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            targetType = TypeNameResolver.FromMatches(matches, typeName, comparison).OrThrowIfAmbiguous(typeName);
            if (targetType != null)
            {
                foreach (var method in SafeGetMethods(targetType, flags))
                {
                    if (NameEquals(method.Name, methodName, options.CaseSensitive)) targets.Add(method);
                }
                if (IsStaticConstructorName(methodName, options.CaseSensitive))
                {
                    var cctor = SafeGetTypeInitializer(targetType);
                    if (cctor != null && (options.IncludeNonPublic || cctor.IsPublic)) targets.Add(cctor);
                }
                else if (IsInstanceConstructorName(methodName, options.CaseSensitive))
                {
                    foreach (var ctor in SafeGetConstructors(targetType, flags))
                        if (!ctor.IsStatic) targets.Add(ctor);
                }
            }
        }

        return (targetType, targets);
    }

    private static List<(IlTokenRef Ref, ResolvedMember Member)>? ReadBodyReferences(
        PEReader pe, MetadataReader md, MetadataTokenResolver resolver, StateMachineMap stateMachines,
        MethodDefinitionHandle handle, HashSet<MethodDefinitionHandle>? unwrappedProxies = null)
    {
        List<(IlTokenRef, ResolvedMember)>? references = null;
        MethodBodyKind bodyKind;

        if (stateMachines.TryGetBody(handle, out var body))
        {
            bodyKind = body.Kind;
            var stateMachine = resolver.TypeDefName(body.StateMachine);
            foreach (var method in body.Methods)
            {
                if (!TryGetMethodBody(pe, md.GetMethodDefinition(method), out var il)) continue;

                references ??= [];
                AppendBodyReferences(pe, md, resolver, il, stateMachine, unwrappedProxies, references);
            }
        }
        else
        {
            var methodDef = md.GetMethodDefinition(handle);
            bodyKind = (methodDef.ImplAttributes & MethodBodyKinds.RuntimeAsyncFlag) != 0
                ? MethodBodyKind.RuntimeAsync
                : MethodBodyKind.Plain;

            if (TryGetMethodBody(pe, methodDef, out var il))
            {
                references = [];
                AppendBodyReferences(pe, md, resolver, il, stateMachine: null, unwrappedProxies, references);
            }
        }

        return references != null && MethodBodyKinds.IsAsync(bodyKind) ? WithoutAwaitPlumbing(references) : references;
    }

    private static void AppendBodyReferences(
        PEReader pe, MetadataReader md, MetadataTokenResolver resolver, BlobReader il,
        string? stateMachine, HashSet<MethodDefinitionHandle>? unwrappedProxies,
        List<(IlTokenRef Ref, ResolvedMember Member)> references)
    {
        var promisePending = false;
        foreach (var tokenRef in IlInstructionReader.ReadTokenInstructions(il))
        {
            if (resolver.Resolve(tokenRef.Token) is not { } resolved) continue;

            if (tokenRef.Kind is IlRefKind.LdFldA or IlRefKind.LdsFldA)
                promisePending = stateMachine != null
                    && resolved.DeclaringType == stateMachine
                    && MethodBodyKinds.IsIteratorPromiseField(resolved);

            if (stateMachine != null && resolved.DeclaringType == stateMachine) continue;

            if (promisePending && !IsFieldAccess(tokenRef.Kind) && MethodBodyKinds.IsValueTaskSourceCore(resolved))
            {
                promisePending = false;
                continue;
            }

            if (stateMachine != null && IsBaseCallProxy(resolved))
                AppendBaseCallProxyTargets(pe, md, resolver, tokenRef.Token, unwrappedProxies, references);
            else
                references.Add((tokenRef, resolved));
        }
    }

    private static bool IsBaseCallProxy(ResolvedMember member) =>
        member.Kind == MemberRefKind.Method && member.MemberName.StartsWith(BaseCallProxyPrefix, StringComparison.Ordinal);

    private static void AppendBaseCallProxyTargets(
        PEReader pe, MetadataReader md, MetadataTokenResolver resolver, int proxyToken,
        HashSet<MethodDefinitionHandle>? unwrappedProxies,
        List<(IlTokenRef Ref, ResolvedMember Member)> references)
    {
        var proxy = resolver.LocalMethodDefinition(proxyToken);
        if (proxy.IsNil) return;
        unwrappedProxies?.Add(proxy);

        if (!TryGetMethodBody(pe, md.GetMethodDefinition(proxy), out var il)) return;

        foreach (var tokenRef in IlInstructionReader.ReadTokenInstructions(il))
        {
            if (!IsFieldAccess(tokenRef.Kind) && resolver.Resolve(tokenRef.Token) is { } target)
                references.Add((tokenRef, target));
        }
    }

    private static List<(IlTokenRef Ref, ResolvedMember Member)> WithoutAwaitPlumbing(List<(IlTokenRef Ref, ResolvedMember Member)> references)
    {
        var generated = GeneratedAwaitCalls(references);
        var kept = new List<(IlTokenRef, ResolvedMember)>(references.Count);
        for (var i = 0; i < references.Count; i++)
        {
            var (tokenRef, member) = references[i];
            if (IsFieldAccess(tokenRef.Kind) || (!generated.Contains(i) && !MethodBodyKinds.IsAsyncInfrastructure(member)))
                kept.Add((tokenRef, member));
        }
        return kept;
    }

    private static HashSet<int> GeneratedAwaitCalls(List<(IlTokenRef Ref, ResolvedMember Member)> references)
    {
        var generated = new HashSet<int>();
        for (var i = 0; i < references.Count; i++)
        {
            if (IsFieldAccess(references[i].Ref.Kind) || references[i].Member.MemberName != "GetAwaiter") continue;

            var isCompleted = NextCallIndex(references, i);
            if (isCompleted < 0 || references[isCompleted].Member.MemberName != "get_IsCompleted") continue;

            var suspension = NextCallIndex(references, isCompleted);
            if (suspension < 0 || !MethodBodyKinds.IsAwaitSuspension(references[suspension].Member)) continue;

            var result = NextCallIndex(references, suspension);
            if (result < 0 || references[result].Member is not { MemberName: "GetResult" } getResult
                || getResult.DeclaringType != references[isCompleted].Member.DeclaringType) continue;

            generated.UnionWith([i, isCompleted, result]);
        }
        return generated;
    }

    private static int NextCallIndex(List<(IlTokenRef Ref, ResolvedMember Member)> references, int index)
    {
        for (var i = index + 1; i < references.Count; i++)
            if (!IsFieldAccess(references[i].Ref.Kind)) return i;
        return -1;
    }

    private static bool TryGetMethodHandle(int metadataToken, out MethodDefinitionHandle handle)
    {
        handle = default;
        EntityHandle entity;
        try { entity = MetadataTokens.EntityHandle(metadataToken); }
        catch (ArgumentException) { return false; }
        if (entity.Kind != HandleKind.MethodDefinition) return false;
        handle = (MethodDefinitionHandle)entity;
        return true;
    }

    private static bool TryGetMethodBody(PEReader pe, MethodDefinition def, out BlobReader il)
    {
        il = default;
        if (def.RelativeVirtualAddress == 0) return false;

        try
        {
            il = pe.GetMethodBody(def.RelativeVirtualAddress).GetILReader();
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static BindingFlags BuildMemberFlags(bool includeNonPublic)
    {
        var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        if (includeNonPublic) flags |= BindingFlags.NonPublic;
        return flags;
    }

    private static IEnumerable<Type> SafeGetTypes(IAssemblyInspectionContext ctx)
    {
        try { return ctx.GetTypes(); }
        catch { return Array.Empty<Type>(); }
    }

    private static MethodInfo[] SafeGetMethods(Type t, BindingFlags flags)
    {
        try { return t.GetMethods(flags); }
        catch { return Array.Empty<MethodInfo>(); }
    }

    private static ConstructorInfo[] SafeGetConstructors(Type t, BindingFlags flags)
    {
        try { return t.GetConstructors(flags); }
        catch { return Array.Empty<ConstructorInfo>(); }
    }

    private static ConstructorInfo? SafeGetTypeInitializer(Type t)
    {
        try { return t.TypeInitializer; }
        catch { return null; }
    }

    private static bool NameEquals(string a, string b, bool caseSensitive) =>
        string.Equals(a, b, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static bool IsInstanceConstructorName(string methodName, bool caseSensitive) =>
        NameEquals(methodName, ".ctor", caseSensitive) || NameEquals(methodName, "ctor", caseSensitive);

    private static bool IsStaticConstructorName(string methodName, bool caseSensitive) =>
        NameEquals(methodName, ".cctor", caseSensitive) || NameEquals(methodName, "cctor", caseSensitive);

    private static bool IsFieldAccess(IlRefKind kind) =>
        kind is IlRefKind.LdFld or IlRefKind.LdsFld or IlRefKind.StFld or IlRefKind.StsFld or IlRefKind.LdFldA or IlRefKind.LdsFldA;

    private static string FieldAccessName(IlRefKind kind) => kind switch
    {
        IlRefKind.LdFld or IlRefKind.LdsFld => "read",
        IlRefKind.StFld or IlRefKind.StsFld => "write",
        IlRefKind.LdFldA or IlRefKind.LdsFldA => "address",
        _ => "read"
    };

    private static string CallKindName(IlRefKind kind) => kind switch
    {
        IlRefKind.Call => "call",
        IlRefKind.CallVirt => "callvirt",
        IlRefKind.NewObj => "newobj",
        IlRefKind.LdFtn => "ldftn",
        IlRefKind.LdVirtFtn => "ldvirtftn",
        _ => "call"
    };

    private static string ReferenceKindName(IlRefKind kind) => kind switch
    {
        IlRefKind.LdFld or IlRefKind.LdsFld => "ilFieldRead",
        IlRefKind.StFld or IlRefKind.StsFld => "ilFieldWrite",
        IlRefKind.LdFldA or IlRefKind.LdsFldA => "ilFieldAddress",
        _ => "ilCall"
    };

    private static bool IsTypeVisible(MetadataReader md, TypeDefinition typeDef)
    {
        var current = typeDef;
        for (var depth = 0; depth < 64; depth++)
        {
            var visibility = current.Attributes & TypeAttributes.VisibilityMask;
            var declaring = current.GetDeclaringType();
            if (declaring.IsNil)
                return visibility == TypeAttributes.Public;
            if (visibility != TypeAttributes.NestedPublic)
                return false;
            current = md.GetTypeDefinition(declaring);
        }
        return false;
    }

    private static bool IsMethodPublic(MethodAttributes attributes) =>
        (attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;

    private static string FormatSignature(MethodBase method)
    {
        string ret;
        try { ret = method is MethodInfo mi ? TypeNameFormatter.FriendlyName(mi.ReturnType) : "void"; }
        catch { ret = "?"; }

        ParameterInfo[] parameters;
        try { parameters = method.GetParameters(); }
        catch { parameters = Array.Empty<ParameterInfo>(); }

        var ps = string.Join(", ", parameters.Select(p =>
        {
            string pt;
            try { pt = TypeNameFormatter.FriendlyName(p.ParameterType); }
            catch { pt = "?"; }
            return $"{pt} {p.Name}";
        }));

        return $"{ret} {method.Name}({ps})";
    }
}
