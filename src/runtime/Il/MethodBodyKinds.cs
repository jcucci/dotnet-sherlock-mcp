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

internal static class StateMachines
{
    private const string FinallyPrefix = "<>m__Finally";

    internal static StateMachineBody BodyOf(MetadataReader md, MethodDefinitionHandle handle)
    {
        var def = md.GetMethodDefinition(handle);
        if ((def.ImplAttributes & MethodBodyKinds.RuntimeAsyncFlag) != 0)
            return new StateMachineBody(MethodBodyKind.RuntimeAsync, default, [handle]);

        var (kind, stateMachine) = Classify(md, def);
        if (kind == MethodBodyKind.Plain || stateMachine.IsNil)
            return new StateMachineBody(MethodBodyKind.Plain, default, [handle]);

        MethodDefinitionHandle[] methods;
        try
        {
            methods = md.GetTypeDefinition(stateMachine).GetMethods()
                .Where(method => IsStateMachineBodyMethod(md.GetString(md.GetMethodDefinition(method).Name)))
                .ToArray();
        }
        catch (BadImageFormatException)
        {
            methods = [];
        }
        return methods.Length == 0
            ? new StateMachineBody(MethodBodyKind.Plain, default, [handle])
            : new StateMachineBody(kind, stateMachine, methods);
    }

    internal static Dictionary<TypeDefinitionHandle, MethodDefinitionHandle> OwnersByStateMachine(MetadataReader md)
    {
        var owners = new Dictionary<TypeDefinitionHandle, MethodDefinitionHandle>();
        foreach (var methodHandle in md.MethodDefinitions)
        {
            var body = BodyOf(md, methodHandle);
            if (!body.StateMachine.IsNil)
                owners.TryAdd(body.StateMachine, methodHandle);
        }
        return owners;
    }

    private static bool IsStateMachineBodyMethod(string name) =>
        name == "MoveNext" || name.StartsWith(FinallyPrefix, StringComparison.Ordinal);

    private static (MethodBodyKind Kind, TypeDefinitionHandle StateMachine) Classify(MetadataReader md, MethodDefinition def)
    {
        try
        {
            return ClassifyAttributes(md, def);
        }
        catch (BadImageFormatException)
        {
            return (MethodBodyKind.Plain, default);
        }
    }

    private static (MethodBodyKind Kind, TypeDefinitionHandle StateMachine) ClassifyAttributes(MetadataReader md, MethodDefinition def)
    {
        foreach (var attributeHandle in def.GetCustomAttributes())
        {
            var attribute = md.GetCustomAttribute(attributeHandle);
            var kind = MethodBodyKinds.FromAttributeName(AttributeTypeName(md, attribute));
            if (kind == MethodBodyKind.Plain) continue;
            return (kind, FindNestedType(md, def.GetDeclaringType(), StateMachineTypeName(md, attribute)));
        }
        return (MethodBodyKind.Plain, default);
    }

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
        try
        {
            var reader = md.GetBlobReader(attribute.Value);
            if (reader.ReadUInt16() != 1) return null;
            var serialized = reader.ReadSerializedString();
            if (string.IsNullOrEmpty(serialized)) return null;
            var withoutAssembly = serialized.Split(',')[0];
            return withoutAssembly[(withoutAssembly.LastIndexOf('+') + 1)..];
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    private static TypeDefinitionHandle FindNestedType(MetadataReader md, TypeDefinitionHandle declaringType, string? name)
    {
        if (name is null || declaringType.IsNil) return default;
        return md.GetTypeDefinition(declaringType).GetNestedTypes()
            .FirstOrDefault(nested => md.GetString(md.GetTypeDefinition(nested).Name) == name);
    }
}
