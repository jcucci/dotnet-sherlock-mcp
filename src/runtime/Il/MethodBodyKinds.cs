using System.Reflection;
using System.Reflection.Metadata;

namespace Sherlock.MCP.Runtime.Il;

public enum MethodBodyKind
{
    Plain,
    RuntimeAsync,
    AsyncStateMachine,
    Iterator,
    AsyncIterator
}

public static class MethodBodyKinds
{
    public const MethodImplAttributes RuntimeAsyncFlag = (MethodImplAttributes)0x2000;

    private const string CompilerServices = "System.Runtime.CompilerServices.";

    public static string? WireName(MethodBodyKind kind) => kind switch
    {
        MethodBodyKind.RuntimeAsync => "runtimeAsync",
        MethodBodyKind.AsyncStateMachine => "asyncStateMachine",
        MethodBodyKind.Iterator => "iterator",
        MethodBodyKind.AsyncIterator => "asyncIterator",
        _ => null
    };

    public static MethodBodyKind Of(MethodBase method)
    {
        if (HasRuntimeAsyncFlag(method)) return MethodBodyKind.RuntimeAsync;

        try
        {
            return method.CustomAttributes
                .Select(attribute => FromAttributeName(attribute.AttributeType.FullName))
                .FirstOrDefault(kind => kind != MethodBodyKind.Plain);
        }
        catch
        {
            return MethodBodyKind.Plain;
        }
    }

    internal static MethodBodyKind FromAttributeName(string? fullName) => fullName switch
    {
        CompilerServices + "AsyncStateMachineAttribute" => MethodBodyKind.AsyncStateMachine,
        CompilerServices + "IteratorStateMachineAttribute" => MethodBodyKind.Iterator,
        CompilerServices + "AsyncIteratorStateMachineAttribute" => MethodBodyKind.AsyncIterator,
        _ => MethodBodyKind.Plain
    };

    internal static bool IsAsync(MethodBodyKind kind) =>
        kind is MethodBodyKind.RuntimeAsync or MethodBodyKind.AsyncStateMachine or MethodBodyKind.AsyncIterator;

    internal static bool IsAsyncInfrastructure(ResolvedMember member) =>
        member.DeclaringType == CompilerServices + "AsyncHelpers" || IsMethodBuilder(member.DeclaringType);

    internal static bool IsAwaitSuspension(ResolvedMember member) => member switch
    {
        { DeclaringType: CompilerServices + "AsyncHelpers", MemberName: "AwaitAwaiter" or "UnsafeAwaitAwaiter" } => true,
        { MemberName: "AwaitOnCompleted" or "AwaitUnsafeOnCompleted" } => IsMethodBuilder(member.DeclaringType),
        _ => false
    };

    internal static bool IsIteratorPromiseField(ResolvedMember member) =>
        member.MemberName.StartsWith("<>v__promiseOfValueOrEnd", StringComparison.Ordinal);

    internal static bool IsValueTaskSourceCore(ResolvedMember member) =>
        member.DeclaringType.StartsWith("System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore", StringComparison.Ordinal);

    private static bool IsMethodBuilder(string type) =>
        type.StartsWith(CompilerServices, StringComparison.Ordinal) && type.Contains("MethodBuilder", StringComparison.Ordinal);

    private static bool HasRuntimeAsyncFlag(MethodBase method)
    {
        try { return (method.MethodImplementationFlags & RuntimeAsyncFlag) != 0; }
        catch { return false; }
    }
}

internal readonly record struct StateMachineBody(MethodBodyKind Kind, TypeDefinitionHandle StateMachine, IReadOnlyList<MethodDefinitionHandle> Methods);

internal sealed class StateMachineMap
{
    internal static readonly StateMachineMap Empty = new([], []);

    private readonly Dictionary<MethodDefinitionHandle, StateMachineBody> _bodiesByOwner;
    private readonly HashSet<TypeDefinitionHandle> _stateMachineTypes;

    internal StateMachineMap(
        Dictionary<MethodDefinitionHandle, StateMachineBody> bodiesByOwner,
        HashSet<TypeDefinitionHandle> stateMachineTypes)
    {
        _bodiesByOwner = bodiesByOwner;
        _stateMachineTypes = stateMachineTypes;
    }

    internal bool IsStateMachineType(TypeDefinitionHandle typeHandle) =>
        _stateMachineTypes.Count > 0 && _stateMachineTypes.Contains(typeHandle);

    internal bool TryGetBody(MethodDefinitionHandle ownerHandle, out StateMachineBody body)
    {
        if (_bodiesByOwner.Count > 0)
            return _bodiesByOwner.TryGetValue(ownerHandle, out body);

        body = default;
        return false;
    }
}

internal static class StateMachines
{
    private const string FinallyPrefix = "<>m__Finally";

    internal static StateMachineMap BuildMap(MetadataReader md)
    {
        Dictionary<EntityHandle, MethodBodyKind>? ctorKinds = null;
        Dictionary<TypeDefinitionHandle, Dictionary<string, TypeDefinitionHandle>>? nestedByParent = null;
        Dictionary<MethodDefinitionHandle, StateMachineBody>? bodiesByOwner = null;
        HashSet<TypeDefinitionHandle>? stateMachineTypes = null;

        foreach (var attributeHandle in md.CustomAttributes)
        {
            try
            {
                var attribute = md.GetCustomAttribute(attributeHandle);
                if (attribute.Parent.Kind != HandleKind.MethodDefinition) continue;

                ctorKinds ??= new Dictionary<EntityHandle, MethodBodyKind>();
                if (!ctorKinds.TryGetValue(attribute.Constructor, out var kind))
                {
                    kind = MethodBodyKinds.FromAttributeName(AttributeTypeName(md, attribute));
                    ctorKinds[attribute.Constructor] = kind;
                }
                if (kind == MethodBodyKind.Plain) continue;

                var ownerHandle = (MethodDefinitionHandle)attribute.Parent;
                if (bodiesByOwner != null && bodiesByOwner.ContainsKey(ownerHandle)) continue;

                var ownerDef = md.GetMethodDefinition(ownerHandle);
                if ((ownerDef.ImplAttributes & MethodBodyKinds.RuntimeAsyncFlag) != 0) continue;

                var stateMachineName = StateMachineTypeName(md, attribute);
                if (stateMachineName is null) continue;

                var declaringType = ownerDef.GetDeclaringType();
                if (declaringType.IsNil) continue;

                nestedByParent ??= new Dictionary<TypeDefinitionHandle, Dictionary<string, TypeDefinitionHandle>>();
                var stateMachine = FindNestedType(md, declaringType, stateMachineName, nestedByParent);
                if (stateMachine.IsNil) continue;

                var methods = ReadBodyMethods(md, stateMachine);
                if (methods.Length == 0) continue;

                bodiesByOwner ??= new Dictionary<MethodDefinitionHandle, StateMachineBody>();
                stateMachineTypes ??= new HashSet<TypeDefinitionHandle>();
                bodiesByOwner[ownerHandle] = new StateMachineBody(kind, stateMachine, methods);
                stateMachineTypes.Add(stateMachine);
            }
            catch (BadImageFormatException)
            {
            }
        }

        return bodiesByOwner is null
            ? StateMachineMap.Empty
            : new StateMachineMap(bodiesByOwner, stateMachineTypes!);
    }

    private static MethodDefinitionHandle[] ReadBodyMethods(MetadataReader md, TypeDefinitionHandle stateMachine)
    {
        var list = new List<MethodDefinitionHandle>(2);
        foreach (var method in md.GetTypeDefinition(stateMachine).GetMethods())
        {
            if (IsStateMachineBodyMethod(md.GetString(md.GetMethodDefinition(method).Name)))
                list.Add(method);
        }
        return list.Count == 0 ? [] : list.ToArray();
    }

    private static bool IsStateMachineBodyMethod(string name) =>
        name == "MoveNext" || name.StartsWith(FinallyPrefix, StringComparison.Ordinal);

    private static string? AttributeTypeName(MetadataReader md, CustomAttribute attribute)
    {
        EntityHandle type = attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => md.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => md.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
            _ => default
        };
        return type.Kind switch
        {
            HandleKind.TypeReference => QualifiedName(md, md.GetTypeReference((TypeReferenceHandle)type)),
            HandleKind.TypeDefinition => QualifiedName(md, md.GetTypeDefinition((TypeDefinitionHandle)type)),
            _ => null
        };
    }

    private static string QualifiedName(MetadataReader md, TypeReference type) =>
        $"{md.GetString(type.Namespace)}.{md.GetString(type.Name)}";

    private static string QualifiedName(MetadataReader md, TypeDefinition type) =>
        $"{md.GetString(type.Namespace)}.{md.GetString(type.Name)}";

    private static string? StateMachineTypeName(MetadataReader md, CustomAttribute attribute)
    {
        var reader = md.GetBlobReader(attribute.Value);
        if (reader.ReadUInt16() != 1) return null;
        var serialized = reader.ReadSerializedString();
        if (string.IsNullOrEmpty(serialized)) return null;
        var withoutAssembly = serialized.Split(',')[0];
        return withoutAssembly[(withoutAssembly.LastIndexOf('+') + 1)..];
    }

    private static TypeDefinitionHandle FindNestedType(
        MetadataReader md,
        TypeDefinitionHandle declaringType,
        string name,
        Dictionary<TypeDefinitionHandle, Dictionary<string, TypeDefinitionHandle>> cache)
    {
        if (!cache.TryGetValue(declaringType, out var nestedByName))
        {
            nestedByName = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
            foreach (var nested in md.GetTypeDefinition(declaringType).GetNestedTypes())
                nestedByName.TryAdd(md.GetString(md.GetTypeDefinition(nested).Name), nested);
            cache[declaringType] = nestedByName;
        }

        return nestedByName.TryGetValue(name, out var found) ? found : default;
    }
}
