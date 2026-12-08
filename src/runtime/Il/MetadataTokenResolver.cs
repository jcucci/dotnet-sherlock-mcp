using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Sherlock.MCP.Runtime.Il;

internal enum MemberRefKind
{
    Method,
    Field
}

internal readonly record struct ResolvedMember(string DeclaringType, string MemberName, MemberRefKind Kind)
{
    public string Display => string.IsNullOrEmpty(DeclaringType) ? MemberName : $"{DeclaringType}.{MemberName}";
}

internal sealed class MetadataTokenResolver
{
    internal readonly record struct MethodStackEffect(int ParameterCount, bool IsInstance, bool HasReturn, bool IsValid)
    {
        public int CallPopCount => ParameterCount + (IsInstance ? 1 : 0);
    }

    internal readonly record struct GenericNameContext(ImmutableArray<string> TypeParameters, ImmutableArray<string> MethodParameters)
    {
        public static readonly GenericNameContext Empty = new(ImmutableArray<string>.Empty, ImmutableArray<string>.Empty);

        public bool IsEmpty => TypeParameters.IsDefaultOrEmpty && MethodParameters.IsDefaultOrEmpty;

        public static GenericNameContext From(MetadataReader md, TypeDefinitionHandle typeHandle, MethodDefinitionHandle methodHandle)
        {
            var typeParams = ReadNames(md, md.GetTypeDefinition(typeHandle).GetGenericParameters());
            var methodParams = ReadNames(md, md.GetMethodDefinition(methodHandle).GetGenericParameters());
            return typeParams.IsEmpty && methodParams.IsEmpty ? Empty : new GenericNameContext(typeParams, methodParams);
        }

        private static ImmutableArray<string> ReadNames(MetadataReader md, GenericParameterHandleCollection handles)
        {
            if (handles.Count == 0) return ImmutableArray<string>.Empty;
            var builder = ImmutableArray.CreateBuilder<string>(handles.Count);
            foreach (var handle in handles)
                builder.Add(md.GetString(md.GetGenericParameter(handle).Name));
            return builder.MoveToImmutable();
        }
    }

    private readonly MetadataReader _md;
    private readonly StringSignatureTypeProvider _provider;
    private readonly StringSignatureTypeProvider _instantiatedProvider;
    private readonly ConcurrentDictionary<int, ResolvedMember?> _resolved = new();
    private readonly ConcurrentDictionary<int, MethodStackEffect> _stackEffects = new();
    private readonly ConcurrentDictionary<TypeDefinitionHandle, string> _typeDefNames = new();

    public MetadataTokenResolver(MetadataReader md)
    {
        _md = md;
        _provider = new StringSignatureTypeProvider(md);
        _instantiatedProvider = new StringSignatureTypeProvider(md, keepGenericArguments: true);
    }

    public ResolvedMember? Resolve(int token) => _resolved.GetOrAdd(token, ResolveUncached);

    private ResolvedMember? ResolveUncached(int token)
    {
        EntityHandle handle;
        try { handle = MetadataTokens.EntityHandle(token); }
        catch (ArgumentException) { return null; }
        if (handle.IsNil) return null;

        try
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                {
                    var def = _md.GetMethodDefinition((MethodDefinitionHandle)handle);
                    return new ResolvedMember(TypeDefName(def.GetDeclaringType()), _md.GetString(def.Name), MemberRefKind.Method);
                }
                case HandleKind.FieldDefinition:
                {
                    var def = _md.GetFieldDefinition((FieldDefinitionHandle)handle);
                    return new ResolvedMember(TypeDefName(def.GetDeclaringType()), _md.GetString(def.Name), MemberRefKind.Field);
                }
                case HandleKind.MemberReference:
                {
                    var mr = _md.GetMemberReference((MemberReferenceHandle)handle);
                    var kind = mr.GetKind() == MemberReferenceKind.Field ? MemberRefKind.Field : MemberRefKind.Method;
                    return new ResolvedMember(ParentName(mr.Parent), _md.GetString(mr.Name), kind);
                }
                case HandleKind.MethodSpecification:
                {
                    var spec = _md.GetMethodSpecification((MethodSpecificationHandle)handle);
                    return ResolveUncached(MetadataTokens.GetToken(spec.Method));
                }
                default:
                    return null;
            }
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    public ImmutableArray<string> ResolveMethodGenericArguments(int token, GenericNameContext genericContext = default)
    {
        if (!TryGetEntityHandle(token, out var handle) || handle.Kind != HandleKind.MethodSpecification)
            return ImmutableArray<string>.Empty;

        try { return _md.GetMethodSpecification((MethodSpecificationHandle)handle).DecodeSignature(_instantiatedProvider, genericContext); }
        catch (BadImageFormatException) { return ImmutableArray<string>.Empty; }
    }

    public ImmutableArray<string> ResolveMethodParameterTypes(int token)
    {
        if (!TryGetEntityHandle(token, out var handle)) return ImmutableArray<string>.Empty;
        try
        {
            if (handle.Kind == HandleKind.MethodSpecification)
                handle = _md.GetMethodSpecification((MethodSpecificationHandle)handle).Method;

            return handle.Kind switch
            {
                HandleKind.MethodDefinition => _md.GetMethodDefinition((MethodDefinitionHandle)handle).DecodeSignature(_instantiatedProvider, GenericNameContext.Empty).ParameterTypes,
                HandleKind.MemberReference when _md.GetMemberReference((MemberReferenceHandle)handle).GetKind() == MemberReferenceKind.Method =>
                    _md.GetMemberReference((MemberReferenceHandle)handle).DecodeMethodSignature(_instantiatedProvider, GenericNameContext.Empty).ParameterTypes,
                _ => ImmutableArray<string>.Empty
            };
        }
        catch (BadImageFormatException) { return ImmutableArray<string>.Empty; }
    }

    public MethodStackEffect ResolveMethodStackEffect(int token) =>
        _stackEffects.GetOrAdd(token, ResolveMethodStackEffectUncached);

    private MethodStackEffect ResolveMethodStackEffectUncached(int token)
    {
        if (!TryGetEntityHandle(token, out var handle)) return default;

        try
        {
            if (handle.Kind == HandleKind.MethodSpecification)
                handle = _md.GetMethodSpecification((MethodSpecificationHandle)handle).Method;

            BlobHandle signatureHandle;
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                    signatureHandle = _md.GetMethodDefinition((MethodDefinitionHandle)handle).Signature;
                    break;
                case HandleKind.MemberReference:
                    var mr = _md.GetMemberReference((MemberReferenceHandle)handle);
                    if (mr.GetKind() != MemberReferenceKind.Method) return default;
                    signatureHandle = mr.Signature;
                    break;
                default:
                    return default;
            }

            var blob = _md.GetBlobReader(signatureHandle);
            var header = blob.ReadSignatureHeader();
            if (header.Kind != SignatureKind.Method) return default;
            if (header.IsGeneric) blob.ReadCompressedInteger();
            var paramCount = blob.ReadCompressedInteger();
            if ((uint)paramCount > (uint)blob.RemainingBytes) return default;
            var hasReturn = !IsVoidReturn(ref blob);
            return new MethodStackEffect(paramCount, header.IsInstance && !header.HasExplicitThis, hasReturn, IsValid: true);
        }
        catch (BadImageFormatException)
        {
            return default;
        }
    }

    private static bool IsVoidReturn(ref BlobReader blob)
    {
        while (blob.RemainingBytes > 0)
        {
            var code = (SignatureTypeCode)blob.ReadByte();
            switch (code)
            {
                case SignatureTypeCode.RequiredModifier:
                case SignatureTypeCode.OptionalModifier:
                    blob.ReadTypeHandle();
                    continue;
                case SignatureTypeCode.Pinned:
                    continue;
                default:
                    return code == SignatureTypeCode.Void;
            }
        }

        return false;
    }

    public string? ResolveTypeToken(int token, GenericNameContext genericContext = default)
    {
        if (!TryGetEntityHandle(token, out var handle)) return null;

        try
        {
            return handle.Kind switch
            {
                HandleKind.TypeDefinition => _instantiatedProvider.GetTypeFromDefinition(_md, (TypeDefinitionHandle)handle, 0),
                HandleKind.TypeReference => _instantiatedProvider.GetTypeFromReference(_md, (TypeReferenceHandle)handle, 0),
                HandleKind.TypeSpecification => _md.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(_instantiatedProvider, genericContext),
                _ => null
            };
        }
        catch (BadImageFormatException) { return null; }
    }

    public bool IsLocalMember(int token)
    {
        if (!TryGetEntityHandle(token, out var handle)) return false;

        try
        {
            if (handle.Kind == HandleKind.MethodSpecification)
                handle = _md.GetMethodSpecification((MethodSpecificationHandle)handle).Method;

            return handle.Kind switch
            {
                HandleKind.MethodDefinition => !ValidateMethodDefinition((MethodDefinitionHandle)handle).IsNil,
                HandleKind.FieldDefinition => true,
                HandleKind.MemberReference => !LocalTypeDefinition(_md.GetMemberReference((MemberReferenceHandle)handle).Parent).IsNil,
                _ => false
            };
        }
        catch (BadImageFormatException) { return false; }
    }

    public string? ResolveUserString(int token)
    {
        try
        {
            var handle = MetadataTokens.Handle(token);
            return handle.Kind == HandleKind.UserString ? _md.GetUserString((UserStringHandle)handle) : null;
        }
        catch (ArgumentException) { return null; }
        catch (BadImageFormatException) { return null; }
    }

    private static bool TryGetEntityHandle(int token, out EntityHandle handle)
    {
        try { handle = MetadataTokens.EntityHandle(token); }
        catch (ArgumentException) { handle = default; }
        return !handle.IsNil;
    }

    public MethodDefinitionHandle LocalMethodDefinition(int token)
    {
        if (!TryGetEntityHandle(token, out var handle)) return default;

        try { return LocalMethodDefinition(handle); }
        catch (BadImageFormatException) { return default; }
    }

    private MethodDefinitionHandle LocalMethodDefinition(EntityHandle handle) => handle.Kind switch
    {
        HandleKind.MethodDefinition => ValidateMethodDefinition((MethodDefinitionHandle)handle),
        HandleKind.MethodSpecification => LocalMethodDefinition(_md.GetMethodSpecification((MethodSpecificationHandle)handle).Method),
        HandleKind.MemberReference => LocalMethodForReference(_md.GetMemberReference((MemberReferenceHandle)handle)),
        _ => default
    };

    private MethodDefinitionHandle ValidateMethodDefinition(MethodDefinitionHandle handle)
    {
        var row = MetadataTokens.GetRowNumber(handle);
        return row >= 1 && row <= _md.GetTableRowCount(TableIndex.MethodDef) ? handle : default;
    }

    private MethodDefinitionHandle LocalMethodForReference(MemberReference reference)
    {
        if (reference.GetKind() != MemberReferenceKind.Method) return default;

        var declaringType = LocalTypeDefinition(reference.Parent);
        if (declaringType.IsNil) return default;

        var name = _md.GetString(reference.Name);
        var signature = _md.GetBlobContent(reference.Signature);
        MethodDefinitionHandle onlyByName = default;
        var nameMatches = 0;
        foreach (var candidate in _md.GetTypeDefinition(declaringType).GetMethods())
        {
            var definition = _md.GetMethodDefinition(candidate);
            if (!_md.StringComparer.Equals(definition.Name, name)) continue;
            if (_md.GetBlobContent(definition.Signature).SequenceEqual(signature)) return candidate;
            onlyByName = candidate;
            nameMatches++;
        }

        return nameMatches == 1 ? onlyByName : default;
    }

    private TypeDefinitionHandle LocalTypeDefinition(EntityHandle parent)
    {
        if (parent.Kind == HandleKind.TypeDefinition) return (TypeDefinitionHandle)parent;
        if (parent.Kind != HandleKind.TypeSpecification) return default;

        try
        {
            var blob = _md.GetBlobReader(_md.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return default;
            blob.ReadSignatureTypeCode();
            var genericType = blob.ReadTypeHandle();
            return genericType.Kind == HandleKind.TypeDefinition ? (TypeDefinitionHandle)genericType : default;
        }
        catch (BadImageFormatException)
        {
            return default;
        }
    }

    public string TypeDefName(TypeDefinitionHandle handle) =>
        _typeDefNames.GetOrAdd(handle, h => _provider.GetTypeFromDefinition(_md, h, 0));

    private string ParentName(EntityHandle parent)
    {
        if (parent.IsNil) return string.Empty;
        switch (parent.Kind)
        {
            case HandleKind.TypeDefinition:
                return _provider.GetTypeFromDefinition(_md, (TypeDefinitionHandle)parent, 0);
            case HandleKind.TypeReference:
                return _provider.GetTypeFromReference(_md, (TypeReferenceHandle)parent, 0);
            case HandleKind.TypeSpecification:
                try { return _md.GetTypeSpecification((TypeSpecificationHandle)parent).DecodeSignature(_provider, GenericNameContext.Empty); }
                catch (BadImageFormatException) { return "<generic>"; }
            case HandleKind.MethodDefinition:
            {
                var def = _md.GetMethodDefinition((MethodDefinitionHandle)parent);
                return _provider.GetTypeFromDefinition(_md, def.GetDeclaringType(), 0);
            }
            default:
                return "<unknown>";
        }
    }
}

// Produces type names as strings while decoding metadata signatures. Only the declaring-type
// portion is needed for call resolution, so by default generic instantiations collapse to the open
// generic-type-definition name (e.g. System.Collections.Generic.List`1). With keepGenericArguments
// they render like TypeNameFormatter.FriendlyFullName (e.g. System.Collections.Generic.List<System.String>).
internal sealed class StringSignatureTypeProvider : ISignatureTypeProvider<string, MetadataTokenResolver.GenericNameContext>
{
    private readonly MetadataReader _md;
    private readonly bool _keepGenericArguments;

    public StringSignatureTypeProvider(MetadataReader md, bool keepGenericArguments = false)
    {
        _md = md;
        _keepGenericArguments = keepGenericArguments;
    }

    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
    {
        var td = reader.GetTypeDefinition(handle);
        var name = reader.GetString(td.Name);
        var declaring = td.GetDeclaringType();
        if (!declaring.IsNil)
            return $"{GetTypeFromDefinition(reader, declaring, 0)}+{name}";
        var ns = reader.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
    {
        var tr = reader.GetTypeReference(handle);
        var name = reader.GetString(tr.Name);
        var scope = tr.ResolutionScope;
        if (!scope.IsNil && scope.Kind == HandleKind.TypeReference)
            return $"{GetTypeFromReference(reader, (TypeReferenceHandle)scope, 0)}+{name}";
        var ns = reader.GetString(tr.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    public string GetTypeFromSpecification(MetadataReader reader, MetadataTokenResolver.GenericNameContext genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
    {
        if (!_keepGenericArguments || typeArguments.IsDefaultOrEmpty) return genericType;

        var parts = genericType.Split('+');
        var consumed = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var segment = parts[i];
            var tick = segment.IndexOf('`');
            if (tick <= 0 || !int.TryParse(segment.AsSpan(tick + 1), out var arity) || arity <= 0)
                continue;

            var take = Math.Min(arity, typeArguments.Length - consumed);
            if (take <= 0)
            {
                parts[i] = segment[..tick];
                continue;
            }

            parts[i] = $"{segment[..tick]}<{string.Join(", ", typeArguments.Skip(consumed).Take(take))}>";
            consumed += take;
        }

        var formatted = string.Join("+", parts);
        return consumed < typeArguments.Length
            ? $"{formatted}<{string.Join(", ", typeArguments.Skip(consumed))}>"
            : formatted;
    }

    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
    {
        PrimitiveTypeCode.Boolean => "System.Boolean",
        PrimitiveTypeCode.Byte => "System.Byte",
        PrimitiveTypeCode.SByte => "System.SByte",
        PrimitiveTypeCode.Char => "System.Char",
        PrimitiveTypeCode.Int16 => "System.Int16",
        PrimitiveTypeCode.UInt16 => "System.UInt16",
        PrimitiveTypeCode.Int32 => "System.Int32",
        PrimitiveTypeCode.UInt32 => "System.UInt32",
        PrimitiveTypeCode.Int64 => "System.Int64",
        PrimitiveTypeCode.UInt64 => "System.UInt64",
        PrimitiveTypeCode.Single => "System.Single",
        PrimitiveTypeCode.Double => "System.Double",
        PrimitiveTypeCode.IntPtr => "System.IntPtr",
        PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
        PrimitiveTypeCode.Object => "System.Object",
        PrimitiveTypeCode.String => "System.String",
        PrimitiveTypeCode.Void => "System.Void",
        PrimitiveTypeCode.TypedReference => "System.TypedReference",
        _ => "System.Object"
    };

    public string GetSZArrayType(string elementType) => $"{elementType}[]";
    public string GetArrayType(string elementType, ArrayShape shape)
    {
        if (shape.Rank > 32)
            throw new BadImageFormatException($"Invalid array rank {shape.Rank}.");
        return shape.Rank <= 1 ? $"{elementType}[]" : $"{elementType}[{new string(',', shape.Rank - 1)}]";
    }
    public string GetByReferenceType(string elementType) => $"{elementType}&";
    public string GetPointerType(string elementType) => $"{elementType}*";
    public string GetPinnedType(string elementType) => elementType;
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    public string GetGenericMethodParameter(MetadataTokenResolver.GenericNameContext genericContext, int index) =>
        !genericContext.MethodParameters.IsDefaultOrEmpty && (uint)index < (uint)genericContext.MethodParameters.Length
            ? genericContext.MethodParameters[index]
            : $"!!{index}";

    public string GetGenericTypeParameter(MetadataTokenResolver.GenericNameContext genericContext, int index) =>
        !genericContext.TypeParameters.IsDefaultOrEmpty && (uint)index < (uint)genericContext.TypeParameters.Length
            ? genericContext.TypeParameters[index]
            : $"!{index}";
    public string GetFunctionPointerType(MethodSignature<string> signature) => "System.IntPtr";
}
