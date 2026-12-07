using System.Collections.Concurrent;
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

            foreach (var method in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var references = ReadBodyReferences(pe, md, resolver, method.MetadataToken);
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
                var references = ReadBodyReferences(pe, md, resolver, MetadataTokens.GetToken(handle));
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

                    if (edgeKeys.Add((fromId, node.Id)))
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

    public InboundCallHit[] FindInboundCallers(
        string[] assemblyPaths, string typeName, ReverseLookupOptions options,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var hits = new ConcurrentBag<InboundCallHit>();
        var cap = Math.Max(1, options.HardCap);
        var reserved = 0;
        var truncated = 0;

        bool TryAdd(InboundCallHit hit)
        {
            if (Interlocked.Increment(ref reserved) > cap)
            {
                Interlocked.Exchange(ref truncated, 1);
                return false;
            }
            hits.Add(hit);
            return true;
        }

        var paths = assemblyPaths.Where(File.Exists).Distinct(PathComparers.Comparer).ToArray();
        var counter = new ProgressCounter(progress, paths.Length);
        Parallel.ForEach(
            paths,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
            path =>
            {
                if (Volatile.Read(ref truncated) != 1)
                    ScanAssemblyForCallers(path, typeName, options, TryAdd, () => Volatile.Read(ref truncated) == 1, cancellationToken);
                counter.Increment(Path.GetFileName(path));
            });

        return hits
            .OrderBy(h => h.AssemblyPath, StringComparer.Ordinal)
            .ThenBy(h => h.CallerTypeFullName, StringComparer.Ordinal)
            .ThenBy(h => h.CallerMethod, StringComparer.Ordinal)
            .ThenBy(h => h.ReferenceKind, StringComparer.Ordinal)
            .ThenBy(h => h.TargetMember, StringComparer.Ordinal)
            .ToArray();
    }

    private void ScanAssemblyForCallers(
        string path, string typeName, ReverseLookupOptions options,
        Func<InboundCallHit, bool> tryAdd, Func<bool> isTruncated, CancellationToken cancellationToken)
    {
        try
        {
            using var metadata = _readers.AcquireMetadata(path);
            var pe = metadata.PEReader;
            var md = metadata.Reader;
            var resolver = metadata.Resolver;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var stateMachineTypes = StateMachines.OwnersByStateMachine(md).Keys.ToHashSet();
            var unwrappedProxies = new HashSet<MethodDefinitionHandle>();
            var proxies = new List<(string CallerType, MethodDefinitionHandle Method)>();

            bool ScanMethod(string callerType, MethodDefinitionHandle methodHandle)
            {
                var references = ReadBodyReferences(pe, md, resolver, MetadataTokens.GetToken(methodHandle), unwrappedProxies);
                if (references == null) return true;

                var callerMethod = md.GetString(md.GetMethodDefinition(methodHandle).Name);
                foreach (var (tokenRef, resolved) in references)
                {
                    if (!MetadataTypeNameMatcher.Matches(resolved.DeclaringType, typeName, options.CaseSensitive)) continue;

                    var referenceKind = ReferenceKindName(tokenRef.Kind);
                    if (!seen.Add($"{callerType}|{callerMethod}|{referenceKind}|{resolved.Display}")) continue;

                    if (!tryAdd(new InboundCallHit(path, callerType, callerMethod, referenceKind, resolved.Display)))
                        return false;
                }
                return true;
            }

            foreach (var typeHandle in md.TypeDefinitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (isTruncated()) return;
                if (stateMachineTypes.Contains(typeHandle)) continue;
                var typeDef = md.GetTypeDefinition(typeHandle);
                if (!options.IncludeNonPublic && !IsTypeVisible(md, typeDef)) continue;

                var callerType = resolver.TypeDefName(typeHandle);

                foreach (var methodHandle in typeDef.GetMethods())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var methodDef = md.GetMethodDefinition(methodHandle);
                    if (!options.IncludeNonPublic && !IsMethodPublic(methodDef.Attributes)) continue;

                    if (md.GetString(methodDef.Name).StartsWith(BaseCallProxyPrefix, StringComparison.Ordinal))
                        proxies.Add((callerType, methodHandle));
                    else if (!ScanMethod(callerType, methodHandle))
                        return;
                }
            }

            foreach (var (callerType, proxy) in proxies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!unwrappedProxies.Contains(proxy) && !ScanMethod(callerType, proxy)) return;
            }
        }
        catch (BadImageFormatException) { }
        catch (FileLoadException) { }
        catch (FileNotFoundException) { }
        catch (IOException) { }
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
                if (IsStaticConstructorName(methodName))
                {
                    var cctor = SafeGetTypeInitializer(targetType);
                    if (cctor != null) targets.Add(cctor);
                }
                else if (IsInstanceConstructorName(methodName))
                {
                    foreach (var ctor in SafeGetConstructors(targetType, flags))
                        if (!ctor.IsStatic) targets.Add(ctor);
                }
            }
        }

        return (targetType, targets);
    }

    private const string BaseCallProxyPrefix = "<>n__";

    private static List<(IlTokenRef Ref, ResolvedMember Member)>? ReadBodyReferences(
        PEReader pe, MetadataReader md, MetadataTokenResolver resolver, int metadataToken,
        HashSet<MethodDefinitionHandle>? unwrappedProxies = null)
    {
        if (!TryGetMethodHandle(metadataToken, out MethodDefinitionHandle handle)) return null;

        StateMachineBody body = StateMachines.BodyOf(md, handle);
        string? stateMachine = body.StateMachine.IsNil ? null : resolver.TypeDefName(body.StateMachine);
        List<(IlTokenRef, ResolvedMember)>? references = null;

        foreach (var method in body.Methods)
        {
            var il = TryGetMethodBody(pe, md, MetadataTokens.GetToken(method), out var hadBody);
            if (!hadBody) continue;

            references ??= [];
            var promisePending = false;
            foreach (var tokenRef in IlInstructionReader.ReadTokenInstructions(il, includeFieldAddresses: stateMachine != null))
            {
                if (resolver.Resolve(tokenRef.Token) is not { } resolved) continue;
                if (tokenRef.Kind == IlRefKind.LdFldA)
                {
                    promisePending = resolved.DeclaringType == stateMachine && MethodBodyKinds.IsIteratorPromiseField(resolved);
                    continue;
                }
                if (resolved.DeclaringType == stateMachine) continue;
                if (promisePending && !IsFieldAccess(tokenRef.Kind) && MethodBodyKinds.IsValueTaskSourceCore(resolved))
                {
                    promisePending = false;
                    continue;
                }
                if (stateMachine != null && IsBaseCallProxy(resolved))
                    references.AddRange(BaseCallProxyTargets(pe, md, resolver, tokenRef.Token, unwrappedProxies));
                else
                    references.Add((tokenRef, resolved));
            }
        }

        return references != null && MethodBodyKinds.IsAsync(body.Kind) ? WithoutAwaitPlumbing(references) : references;
    }

    private static bool IsBaseCallProxy(ResolvedMember member) =>
        member.Kind == MemberRefKind.Method && member.MemberName.StartsWith(BaseCallProxyPrefix, StringComparison.Ordinal);

    private static IEnumerable<(IlTokenRef Ref, ResolvedMember Member)> BaseCallProxyTargets(
        PEReader pe, MetadataReader md, MetadataTokenResolver resolver, int proxyToken,
        HashSet<MethodDefinitionHandle>? unwrappedProxies)
    {
        var proxy = resolver.LocalMethodDefinition(proxyToken);
        if (proxy.IsNil) yield break;
        unwrappedProxies?.Add(proxy);

        var il = TryGetMethodBody(pe, md, MetadataTokens.GetToken(proxy), out var hadBody);
        if (!hadBody) yield break;

        foreach (var tokenRef in IlInstructionReader.ReadTokenInstructions(il))
            if (!IsFieldAccess(tokenRef.Kind) && resolver.Resolve(tokenRef.Token) is { } target)
                yield return (tokenRef, target);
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

    private static byte[]? TryGetMethodBody(PEReader pe, MetadataReader md, int metadataToken, out bool hadBody)
    {
        hadBody = false;
        EntityHandle handle;
        try { handle = MetadataTokens.EntityHandle(metadataToken); }
        catch (ArgumentException) { return null; }
        if (handle.Kind != HandleKind.MethodDefinition) return null;

        var def = md.GetMethodDefinition((MethodDefinitionHandle)handle);
        if (def.RelativeVirtualAddress == 0) return null;

        MethodBodyBlock body;
        try { body = pe.GetMethodBody(def.RelativeVirtualAddress); }
        catch (BadImageFormatException) { return null; }

        hadBody = true;
        return body.GetILBytes();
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

    private static bool IsInstanceConstructorName(string methodName) =>
        methodName is ".ctor" or "ctor";

    private static bool IsStaticConstructorName(string methodName) =>
        methodName is ".cctor" or "cctor";

    private static bool IsFieldAccess(IlRefKind kind) =>
        kind is IlRefKind.LdFld or IlRefKind.LdsFld or IlRefKind.StFld or IlRefKind.StsFld;

    private static string FieldAccessName(IlRefKind kind) =>
        kind is IlRefKind.LdFld or IlRefKind.LdsFld ? "read" : "write";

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
