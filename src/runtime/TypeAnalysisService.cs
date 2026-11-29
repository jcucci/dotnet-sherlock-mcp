using System.Reflection;
using DerivedTypeRef = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.DerivedTypeRef;
using Sherlock.MCP.Runtime.Inspection;
using TypeAnalysisInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo;
using TypeAnalysisHierarchy = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeHierarchy;
using TypeAnalysisGenericTypeInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.GenericTypeInfo;
using TypeAnalysisAttributeInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.AttributeInfo;
using TypeAnalysisGenericParameterInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.GenericParameterInfo;
using TypeAnalysisTypeKind = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeKind;
using TypeAnalysisAccessibilityLevel = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.AccessibilityLevel;
using TypeAnalysisGenericVariance = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.GenericVariance;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Runtime;

public class TypeAnalysisService : ITypeAnalysisService
{
    private readonly IInspectionContextProvider _contexts;

    public TypeAnalysisService() : this(new SharedInspectionContextProvider(new RuntimeOptions()))
    {
    }

    public TypeAnalysisService(IInspectionContextProvider contexts) => _contexts = contexts;

    public TypeAnalysisInfo GetTypeInfo(Type type)
    {
        return new TypeAnalysisInfo(
            FullName: TypeNameFormatter.FriendlyFullName(type),
            MetadataName: type.FullName,
            Name: type.Name,
            Namespace: type.Namespace,
            Kind: GetTypeKind(type),
            Accessibility: GetAccessibilityLevel(type),
            IsAbstract: type.IsAbstract,
            IsSealed: type.IsSealed,
            IsStatic: type.IsAbstract && type.IsSealed && !type.IsInterface,
            IsGeneric: type.IsGenericType,
            IsNested: type.IsNested,
            AssemblyName: type.Assembly.GetName().Name,
            BaseType: type.BaseType is null ? null : TypeNameFormatter.FriendlyFullName(type.BaseType),
            Interfaces: [.. type.GetInterfaces().Select(TypeNameFormatter.FriendlyFullName)],
            Attributes: GetTypeAttributes(type),
            GenericParameters: type.IsGenericType ? GetGenericParameters(type) : [],
            NestedTypes: GetNestedTypes(type),
            UnionCases: FriendlyNames(CompilerTypeShapes.UnionCases(type)),
            ClosedDerivedTypes: FriendlyNames(CompilerTypeShapes.ClosedDerivedTypes(type))
        );
    }

    private static string[]? FriendlyNames(Type[]? types) => types?.Select(TypeNameFormatter.FriendlyFullName).ToArray();

    public TypeAnalysisInfo? GetTypeInfo(string assemblyPath, string typeName)
    {
        using var lease = _contexts.Acquire(assemblyPath);
        var type = ResolveType(lease.Context, typeName);
        return type != null ? GetTypeInfo(type) : null;
    }

    public TypeAnalysisHierarchy? GetTypeHierarchy(string assemblyPath, string typeName)
    {
        using var lease = _contexts.Acquire(assemblyPath);
        var type = ResolveType(lease.Context, typeName);
        return type != null ? GetTypeHierarchy(type) : null;
    }

    public TypeAnalysisGenericTypeInfo? GetGenericTypeInfo(string assemblyPath, string typeName)
    {
        using var lease = _contexts.Acquire(assemblyPath);
        var type = ResolveType(lease.Context, typeName);
        return type != null ? GetGenericTypeInfo(type) : null;
    }

    public (string TypeFullName, TypeAnalysisAttributeInfo[] Attributes)? GetTypeAttributes(string assemblyPath, string typeName)
    {
        using var lease = _contexts.Acquire(assemblyPath);
        var type = ResolveType(lease.Context, typeName);
        return type != null ? (type.FullName ?? type.Name, GetTypeAttributes(type)) : null;
    }

    public (string TypeFullName, TypeAnalysisInfo[] NestedTypes)? GetNestedTypes(string assemblyPath, string typeName)
    {
        using var lease = _contexts.Acquire(assemblyPath);
        var type = ResolveType(lease.Context, typeName);
        return type != null ? (type.FullName ?? type.Name, GetNestedTypes(type)) : null;
    }

    private static Type? ResolveType(IAssemblyInspectionContext ctx, string typeName) =>
        TypeNameResolver.Resolve(ctx.Assembly, ctx.GetTypes, typeName).OrThrowIfAmbiguous(typeName);

    public TypeAnalysisHierarchy GetTypeHierarchy(Type type)
    {
        var inheritanceChain = new List<string>();
        var baseTypes = new List<TypeAnalysisInfo>();
        var current = type.BaseType;

        while (current != null)
        {
            inheritanceChain.Add(TypeNameFormatter.FriendlyFullName(current));
            baseTypes.Add(GetTypeInfo(current));
            current = current.BaseType;
        }

        var allInterfaces = type.GetInterfaces()
            .Select(TypeNameFormatter.FriendlyFullName)
            .ToArray();

        var closedDerived = CompilerTypeShapes.ClosedDerivedTypes(type);
        return new TypeAnalysisHierarchy(
            TypeName: TypeNameFormatter.FriendlyFullName(type),
            InheritanceChain: inheritanceChain.ToArray(),
            AllInterfaces: allInterfaces,
            BaseTypes: baseTypes.ToArray(),
            DerivedTypes: closedDerived?.Select(d => new DerivedTypeRef(TypeNameFormatter.FriendlyFullName(d), AssemblyLocations.Of(d.Assembly), "baseType")).ToArray(),
            Note: closedDerived == null ? null : ClosedHierarchyNote(closedDerived)
        );
    }

    private static string ClosedHierarchyNote(Type[] derived) =>
        derived.Any(d => !d.IsSealed)
            ? "derivedTypes lists the direct subclasses this closed type permits; some are not sealed, so pass additionalAssemblies to find their descendants"
            : "derivedTypes lists every subclass this closed type permits";

    public TypeAnalysisGenericTypeInfo GetGenericTypeInfo(Type type)
    {
        if (!type.IsGenericType)
        {
            return new TypeAnalysisGenericTypeInfo(
                TypeName: TypeNameFormatter.FriendlyFullName(type),
                IsGenericTypeDefinition: false,
                IsConstructedGenericType: false,
                GenericParameters: [],
                GenericArguments: [],
                ParameterVariances: []
            );
        }

        var genericParameters = GetGenericParameters(type);
        var genericArguments = type.IsGenericTypeDefinition
            ? []
            : type.GetGenericArguments().Select(TypeNameFormatter.FriendlyFullName).ToArray();

        var variances = type.IsGenericTypeDefinition
            ? type.GetGenericArguments().Select(GetGenericVariance).ToArray()
            : [];

        return new TypeAnalysisGenericTypeInfo(
            TypeName: TypeNameFormatter.FriendlyFullName(type),
            IsGenericTypeDefinition: type.IsGenericTypeDefinition,
            IsConstructedGenericType: type.IsConstructedGenericType,
            GenericParameters: genericParameters,
            GenericArguments: genericArguments,
            ParameterVariances: variances
        );
    }

    public TypeAnalysisAttributeInfo[] GetTypeAttributes(Type type)
    {
        try
        {
            return type.GetCustomAttributesData().Select(AttributeUtils.Convert).ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    public TypeAnalysisInfo[] GetNestedTypes(Type parentType)
    {
        try
        {
            return parentType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
                .Where(t => !ExtensionMemberReader.IsSkeletonType(t))
                .Select(GetTypeInfo)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<TypeAnalysisInfo>();
        }
    }

    public TypeAnalysisInfo[] GetTypesFromAssembly(string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        using var lease = _contexts.Acquire(assemblyPath, additionalSearchDirectories: additionalSearchDirectories);
        var context = lease.Context;
        TypeAnalysisInfo[] types;
        try
        {
            types = context.GetTypes()
                .Where(IsListedType)
                .Select(GetTypeInfo)
                .ToArray();
        }
        catch (ReflectionTypeLoadException ex)
        {
            var unresolved = Combine(context.UnresolvedDependencies, DependencyDiagnostics.ExtractUnresolved(ex));
            if (unresolved.Length > 0)
                throw new DependencyResolutionException(assemblyPath, unresolved);
            types = ex.Types
                .Where(t => t != null && IsListedType(t))
                .Select(t => GetTypeInfo(t!))
                .ToArray();
        }
        catch (Exception ex)
        {
            var unresolved = Combine(context.UnresolvedDependencies, DependencyDiagnostics.ExtractUnresolved(ex));
            if (unresolved.Length == 0) throw;
            throw new DependencyResolutionException(assemblyPath, unresolved);
        }

        if (types.Length == 0 && context.UnresolvedDependencies.Count > 0)
            throw new DependencyResolutionException(assemblyPath, context.UnresolvedDependencies);

        return types;
    }

    private static bool IsListedType(Type type) =>
        (type.IsPublic || type.IsNestedPublic) && !ExtensionMemberReader.IsSkeletonType(type);

    private static string[] Combine(IReadOnlyList<string> existing, params string?[] extras)
    {
        var names = new SortedSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        foreach (var extra in extras)
            if (!string.IsNullOrWhiteSpace(extra)) names.Add(extra);
        return names.ToArray();
    }

    private static bool InheritsFromDelegate(Type type)
    {
        for (var current = type.BaseType; current != null; current = current.BaseType)
        {
            if (current.FullName == "System.Delegate" || current.FullName == "System.MulticastDelegate")
                return true;
        }
        return false;
    }

    private static TypeAnalysisTypeKind GetTypeKind(Type type)
    {
        if (type.IsEnum) return TypeAnalysisTypeKind.Enum;
        if (type.IsInterface) return TypeAnalysisTypeKind.Interface;
        if (type.IsValueType) return TypeAnalysisTypeKind.Struct;
        if (type.IsArray) return TypeAnalysisTypeKind.Array;
        if (type.IsPointer) return TypeAnalysisTypeKind.Pointer;
        if (type.IsByRef) return TypeAnalysisTypeKind.ByRef;
        if (type.IsGenericParameter) return TypeAnalysisTypeKind.GenericParameter;
        if (InheritsFromDelegate(type)) return TypeAnalysisTypeKind.Delegate;
        if (type.IsClass) return TypeAnalysisTypeKind.Class;
        return TypeAnalysisTypeKind.Unknown;
    }

    private static TypeAnalysisAccessibilityLevel GetAccessibilityLevel(Type type)
    {
        if (type.IsPublic || type.IsNestedPublic) return TypeAnalysisAccessibilityLevel.Public;
        if (type.IsNestedPrivate) return TypeAnalysisAccessibilityLevel.Private;
        if (type.IsNestedFamily) return TypeAnalysisAccessibilityLevel.Protected;
        if (type.IsNestedAssembly) return TypeAnalysisAccessibilityLevel.Internal;
        if (type.IsNestedFamORAssem) return TypeAnalysisAccessibilityLevel.ProtectedInternal;
        if (type.IsNestedFamANDAssem) return TypeAnalysisAccessibilityLevel.PrivateProtected;
        if (!type.IsVisible) return TypeAnalysisAccessibilityLevel.Internal;
        return TypeAnalysisAccessibilityLevel.Unknown;
    }

    private TypeAnalysisGenericParameterInfo[] GetGenericParameters(Type type)
    {
        if (!type.IsGenericType)
            return [];

        return type.GetGenericArguments()
            .Where(t => t.IsGenericParameter)
            .Select(CreateGenericParameterInfo)
            .ToArray();
    }

    private TypeAnalysisGenericParameterInfo CreateGenericParameterInfo(Type genericParameter)
    {
        var constraints = genericParameter.GetGenericParameterConstraints()
            .Select(TypeNameFormatter.FriendlyFullName)
            .ToArray();

        var attrs = genericParameter.GenericParameterAttributes;
        return new TypeAnalysisGenericParameterInfo(
            Name: genericParameter.Name,
            Position: genericParameter.GenericParameterPosition,
            Constraints: attrs,
            TypeConstraints: constraints,
            HasReferenceTypeConstraint: (attrs & GenericParameterAttributes.ReferenceTypeConstraint) != 0,
            HasValueTypeConstraint: (attrs & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0,
            HasDefaultConstructorConstraint: (attrs & GenericParameterAttributes.DefaultConstructorConstraint) != 0
        );
    }

    private TypeAnalysisGenericVariance GetGenericVariance(Type genericParameter)
    {
        if (!genericParameter.IsGenericParameter)
            return TypeAnalysisGenericVariance.None;

        var attrs = genericParameter.GenericParameterAttributes;
        if ((attrs & GenericParameterAttributes.Covariant) != 0)
            return TypeAnalysisGenericVariance.Covariant;

        if ((attrs & GenericParameterAttributes.Contravariant) != 0)
            return TypeAnalysisGenericVariance.Contravariant;

        return TypeAnalysisGenericVariance.None;
    }
}
