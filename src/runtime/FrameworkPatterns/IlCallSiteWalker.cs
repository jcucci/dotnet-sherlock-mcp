using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using Sherlock.MCP.Runtime.Il;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime.FrameworkPatterns;

// Walks method bodies in an assembly with lightweight evaluation-stack and local-slot tracking,
// capturing only the requested operand kinds and allocating CallSite only for calls accepted by targetFilter.
internal static class IlCallSiteWalker
{
    [Flags]
    internal enum OperandCapture
    {
        None = 0,
        Strings = 1,
        Types = 2,
        Functions = 4,
        Integers = 8,
        NewObj = 16
    }

    internal enum EvalKind : byte
    {
        Unknown = 0,
        RawToken,
        TypeToken,
        StringToken,
        FunctionToken,
        Int32,
        ArrayRef,
        DescriptorHit
    }

    internal readonly record struct EvalValue(EvalKind Kind, int Value)
    {
        public static readonly EvalValue Unknown;
    }

    internal sealed class CallSite
    {
        private readonly EvalValue[] _arguments;
        private readonly List<ArraySlot>? _arrays;
        private readonly int _arrayCount;

        internal CallSite(
            string callerType,
            string callerMethod,
            ResolvedMember target,
            int token,
            bool isNewObj,
            MetadataTokenResolver.GenericNameContext genericContext,
            EvalValue[] arguments,
            List<ArraySlot>? arrays,
            int arrayCount)
        {
            CallerType = callerType;
            CallerMethod = callerMethod;
            Target = target;
            Token = token;
            IsNewObj = isNewObj;
            GenericContext = genericContext;
            _arguments = arguments;
            _arrays = arrays;
            _arrayCount = arrayCount;
        }

        internal string CallerType { get; }

        internal string CallerMethod { get; }

        internal ResolvedMember Target { get; }

        internal int Token { get; }

        internal bool IsNewObj { get; }

        internal MetadataTokenResolver.GenericNameContext GenericContext { get; }

        internal int ArgumentCount => _arguments.Length;

        internal string? ResolveString(MetadataReaderLease metadata, int index)
        {
            if ((uint)index >= (uint)_arguments.Length) return null;
            var arg = _arguments[index];
            return arg.Kind == EvalKind.StringToken ? metadata.Resolver.ResolveUserString(arg.Value) : null;
        }

        internal string[] ResolveStringArray(MetadataReaderLease metadata, int index)
        {
            if ((uint)index >= (uint)_arguments.Length || _arrays is null) return [];
            var arg = _arguments[index];
            if (arg.Kind != EvalKind.ArrayRef || (uint)arg.Value >= (uint)_arrayCount) return [];

            var slot = _arrays[arg.Value];
            if (slot.ElementKind != EvalKind.StringToken || slot.Items is null || slot.Items.Count == 0) return [];

            var results = new List<string>(slot.Items.Count);
            foreach (var token in slot.Items)
            {
                if (metadata.Resolver.ResolveUserString(token) is { } literal)
                    results.Add(literal);
            }
            return results.ToArray();
        }

        internal string? ResolveType(MetadataReaderLease metadata, int index)
        {
            if ((uint)index >= (uint)_arguments.Length) return null;
            var arg = _arguments[index];
            return arg.Kind == EvalKind.TypeToken ? metadata.Resolver.ResolveTypeToken(arg.Value, GenericContext) : null;
        }

        internal (ResolvedMember Member, bool IsLocal)? ResolveFunction(MetadataReaderLease metadata, int index)
        {
            if ((uint)index >= (uint)_arguments.Length) return null;
            var arg = _arguments[index];
            if (arg.Kind != EvalKind.FunctionToken) return null;
            if (metadata.Resolver.Resolve(arg.Value) is not { } member) return null;
            return (member, metadata.Resolver.IsLocalMember(arg.Value));
        }

        internal int? ResolveInt(int index)
        {
            if ((uint)index >= (uint)_arguments.Length) return null;
            var arg = _arguments[index];
            return arg.Kind == EvalKind.Int32 ? arg.Value : null;
        }

        internal int[] DescriptorIndices(int index)
        {
            if ((uint)index >= (uint)_arguments.Length) return [];
            var arg = _arguments[index];
            if (arg.Kind == EvalKind.DescriptorHit) return [arg.Value];
            if (arg.Kind != EvalKind.ArrayRef || _arrays is null || (uint)arg.Value >= (uint)_arrayCount) return [];

            var slot = _arrays[arg.Value];
            return slot.ElementKind == EvalKind.DescriptorHit && slot.Items is { Count: > 0 }
                ? slot.Items.ToArray()
                : [];
        }
    }

    internal sealed class ArraySlot
    {
        public EvalKind ElementKind { get; private set; }
        public List<int>? Items { get; private set; }

        public void Reset()
        {
            ElementKind = EvalKind.Unknown;
            Items?.Clear();
        }

        public void Add(EvalKind kind, int value)
        {
            if (ElementKind == EvalKind.Unknown)
                ElementKind = kind;
            if (ElementKind != kind) return;
            Items ??= [];
            Items.Add(value);
        }
    }

    private const string GetTypeFromHandle = "System.Type.GetTypeFromHandle";
    private const sbyte UnknownOpcode = -1;
    private const sbyte SwitchOperand = -2;
    private const sbyte VarStack = -1;
    private const sbyte PopAll = -2;
    private const int SingleByteTableSize = 256;
    private const int TwoByteTableSize = 32;
    private const int MaxTrackedLocals = 64;

    private static readonly sbyte[] SingleByteWidths;
    private static readonly sbyte[] TwoByteWidths;
    private static readonly sbyte[] SingleBytePop;
    private static readonly sbyte[] TwoBytePop;
    private static readonly sbyte[] SingleBytePush;
    private static readonly sbyte[] TwoBytePush;

    static IlCallSiteWalker()
    {
        SingleByteWidths = new sbyte[SingleByteTableSize];
        TwoByteWidths = new sbyte[TwoByteTableSize];
        SingleBytePop = new sbyte[SingleByteTableSize];
        TwoBytePop = new sbyte[TwoByteTableSize];
        SingleBytePush = new sbyte[SingleByteTableSize];
        TwoBytePush = new sbyte[TwoByteTableSize];

        Array.Fill(SingleByteWidths, UnknownOpcode);
        Array.Fill(TwoByteWidths, UnknownOpcode);

        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op) continue;

            var value = (ushort)op.Value;
            var width = WidthOf(op.OperandType);
            var pop = PopCount(op.StackBehaviourPop);
            var push = PushCount(op.StackBehaviourPush);

            if (value < SingleByteTableSize)
            {
                SingleByteWidths[value] = width;
                SingleBytePop[value] = pop;
                SingleBytePush[value] = push;
            }
            else if ((value >> 8) == 0xFE && (value & 0xFF) < TwoByteTableSize)
            {
                var second = value & 0xFF;
                TwoByteWidths[second] = width;
                TwoBytePop[second] = pop;
                TwoBytePush[second] = push;
            }
        }
    }

    internal static void Walk(
        MetadataReaderLease metadata,
        OperandCapture capture,
        Func<ResolvedMember, bool> targetFilter,
        Func<CallSite, EvalValue> onCall,
        CancellationToken cancellationToken)
    {
        var md = metadata.Reader;
        var state = new WalkState();

        foreach (var typeHandle in md.TypeDefinitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var methodHandle in md.GetTypeDefinition(typeHandle).GetMethods())
                WalkMethod(metadata, typeHandle, methodHandle, capture, targetFilter, onCall, state);
        }
    }

    internal static (string TypeName, string MethodName) UserFacingCaller(string callerType, string callerMethod)
    {
        var segments = callerType.Split('+');
        var visible = segments.TakeWhile(s => !s.StartsWith('<')).ToArray();
        var typeName = visible.Length > 0 ? string.Join("+", visible) : callerType;
        var stateMachineOwner = segments.Skip(visible.Length).Select(StateMachineOwner).FirstOrDefault(owner => owner is not null);
        var rawMethod = stateMachineOwner ?? callerMethod;
        return (typeName, CompilerGeneratedMethodName(rawMethod) ?? rawMethod);
    }

    private static string? StateMachineOwner(string typeSegment)
    {
        if (!typeSegment.StartsWith('<')) return null;

        var dMarker = typeSegment.LastIndexOf(">d__", StringComparison.Ordinal);
        if (dMarker > 1) return typeSegment[1..dMarker];

        var stripped = typeSegment;
        var tick = stripped.LastIndexOf('`');
        if (tick > 2) stripped = stripped[..tick];
        if (stripped.Length > 3 && stripped.EndsWith(">d", StringComparison.Ordinal))
        {
            var inner = stripped[1..^2];
            if (HasMoreCloseAngles(inner))
                return stripped[..^2];
            return inner;
        }

        return null;
    }

    private static bool HasMoreCloseAngles(string text)
    {
        var opens = 0;
        var closes = 0;
        foreach (var ch in text)
        {
            if (ch == '<') opens++;
            else if (ch == '>') closes++;
        }
        return closes > opens;
    }

    internal static string? CompilerGeneratedMethodName(string methodName)
    {
        if (!methodName.StartsWith('<')) return null;
        var close = methodName.LastIndexOf('>');
        if (close < 2 || close + 2 >= methodName.Length) return null;

        var marker = methodName[close + 1];
        if (methodName[close + 2] != '_' || (marker != 'b' && marker != 'g')) return null;

        var rawEnclosing = methodName[1..close];
        var enclosing = CompilerGeneratedMethodName(rawEnclosing) ?? rawEnclosing;

        if (marker == 'g')
        {
            var localStart = close + 3;
            if (localStart < methodName.Length && methodName[localStart] == '_') localStart++;
            var pipe = methodName.IndexOf('|', localStart);
            var localName = pipe >= 0 ? methodName[localStart..pipe] : methodName[localStart..];
            return string.IsNullOrEmpty(localName) ? $"{enclosing} (local)" : $"{enclosing}.{localName}";
        }

        return enclosing.EndsWith(" (lambda)", StringComparison.Ordinal) ? enclosing : $"{enclosing} (lambda)";
    }

    internal static ImmutableArray<string> GenericArguments(
        MetadataReaderLease metadata, int token, MetadataTokenResolver.GenericNameContext genericContext = default) =>
        metadata.Resolver.ResolveMethodGenericArguments(token, genericContext);

    internal static ImmutableArray<string> ParameterTypes(MetadataReaderLease metadata, int token) =>
        metadata.Resolver.ResolveMethodParameterTypes(token);

    private static void WalkMethod(
        MetadataReaderLease metadata,
        TypeDefinitionHandle typeHandle,
        MethodDefinitionHandle methodHandle,
        OperandCapture capture,
        Func<ResolvedMember, bool> targetFilter,
        Func<CallSite, EvalValue> onCall,
        WalkState state)
    {
        var md = metadata.Reader;
        var methodDef = md.GetMethodDefinition(methodHandle);
        if (methodDef.RelativeVirtualAddress == 0) return;

        BlobReader il;
        try { il = metadata.PEReader.GetMethodBody(methodDef.RelativeVirtualAddress).GetILReader(); }
        catch (BadImageFormatException) { return; }

        state.Reset();
        var captureStrings = (capture & OperandCapture.Strings) != 0;
        var captureTypes = (capture & OperandCapture.Types) != 0;
        var captureFunctions = (capture & OperandCapture.Functions) != 0;
        var captureIntegers = (capture & OperandCapture.Integers) != 0;
        var captureNewObj = (capture & OperandCapture.NewObj) != 0;
        var trackArrays = captureStrings || captureNewObj;

        (string TypeName, string MethodName)? resolvedCaller = null;
        MetadataTokenResolver.GenericNameContext? resolvedGenericContext = null;

        var unreachable = false;
        while (il.RemainingBytes > 0)
        {
            var offset = il.Offset;
            if (state.TryGetBranchStack(offset, out var saved))
            {
                if (unreachable)
                    state.RestoreStack(saved);
                else
                    state.MergeStack(saved);
            }
            unreachable = false;

            var first = il.ReadByte();
            if (first == 0xFE)
            {
                if (il.RemainingBytes == 0) return;
                var second = il.ReadByte();
                if (second >= TwoByteTableSize) return;
                var width = TwoByteWidths[second];
                if (width == UnknownOpcode || width > il.RemainingBytes) return;

                switch (second)
                {
                    case 0x06: // ldftn
                    {
                        var token = il.ReadInt32();
                        state.Push(captureFunctions ? new EvalValue(EvalKind.FunctionToken, token) : EvalValue.Unknown);
                        continue;
                    }
                    case 0x07: // ldvirtftn
                    {
                        var token = il.ReadInt32();
                        state.Pop();
                        state.Push(captureFunctions ? new EvalValue(EvalKind.FunctionToken, token) : EvalValue.Unknown);
                        continue;
                    }
                    case 0x0C: // ldloc
                        state.Push(state.GetLocal(il.ReadUInt16()));
                        continue;
                    case 0x0D: // ldloca
                        state.SetLocal(il.ReadUInt16(), EvalValue.Unknown);
                        state.Push(EvalValue.Unknown);
                        continue;
                    case 0x0E: // stloc
                        state.SetLocal(il.ReadUInt16(), state.Pop());
                        continue;
                    case 0x1A: // rethrow
                        state.ClearStack();
                        unreachable = true;
                        continue;
                    default:
                        il.Offset += width;
                        ApplyGenericStackEffect(state, TwoBytePop[second], TwoBytePush[second]);
                        continue;
                }
            }

            var opWidth = SingleByteWidths[first];
            if (opWidth == UnknownOpcode) return;

            if (opWidth == SwitchOperand)
            {
                if (il.RemainingBytes < 4) return;
                var count = il.ReadInt32();
                var bytes = (long)count * 4;
                if (count < 0 || bytes > il.RemainingBytes) return;

                state.Pop();
                var nextOffset = il.Offset + (int)bytes;
                for (var i = 0; i < count; i++)
                {
                    var targetOffset = nextOffset + il.ReadInt32();
                    if (targetOffset > nextOffset)
                        state.SaveBranchStack(targetOffset);
                }
                continue;
            }

            if (opWidth > il.RemainingBytes) return;

            switch (first)
            {
                case 0x06: state.Push(state.GetLocal(0)); continue;
                case 0x07: state.Push(state.GetLocal(1)); continue;
                case 0x08: state.Push(state.GetLocal(2)); continue;
                case 0x09: state.Push(state.GetLocal(3)); continue;
                case 0x0A: state.SetLocal(0, state.Pop()); continue;
                case 0x0B: state.SetLocal(1, state.Pop()); continue;
                case 0x0C: state.SetLocal(2, state.Pop()); continue;
                case 0x0D: state.SetLocal(3, state.Pop()); continue;
                case 0x11: state.Push(state.GetLocal(il.ReadByte())); continue;
                case 0x12:
                    state.SetLocal(il.ReadByte(), EvalValue.Unknown);
                    state.Push(EvalValue.Unknown);
                    continue;
                case 0x13: state.SetLocal(il.ReadByte(), state.Pop()); continue;

                case 0x15: // ldc.i4.m1
                    state.Push(captureIntegers ? new EvalValue(EvalKind.Int32, -1) : EvalValue.Unknown);
                    continue;
                case >= 0x16 and <= 0x1E: // ldc.i4.0 .. ldc.i4.8
                    state.Push(captureIntegers ? new EvalValue(EvalKind.Int32, first - 0x16) : EvalValue.Unknown);
                    continue;
                case 0x1F: // ldc.i4.s
                {
                    var value = il.ReadSByte();
                    state.Push(captureIntegers ? new EvalValue(EvalKind.Int32, value) : EvalValue.Unknown);
                    continue;
                }
                case 0x20: // ldc.i4
                {
                    var value = il.ReadInt32();
                    state.Push(captureIntegers ? new EvalValue(EvalKind.Int32, value) : EvalValue.Unknown);
                    continue;
                }

                case 0x25: // dup
                    state.Dup();
                    continue;
                case 0x26: // pop
                    state.Pop();
                    continue;

                case 0x2A: // ret
                case 0x7A: // throw
                case 0xDC: // endfinally
                    state.ClearStack();
                    unreachable = true;
                    continue;

                case 0x2B: // br.s
                case 0xDE: // leave.s
                {
                    var delta = il.ReadSByte();
                    var targetOffset = il.Offset + delta;
                    if (first == 0xDE) state.ClearStack();
                    if (targetOffset > il.Offset) state.SaveBranchStack(targetOffset);
                    state.ClearStack();
                    unreachable = true;
                    continue;
                }
                case 0x38: // br
                case 0xDD: // leave
                {
                    var delta = il.ReadInt32();
                    var targetOffset = il.Offset + delta;
                    if (first == 0xDD) state.ClearStack();
                    if (targetOffset > il.Offset) state.SaveBranchStack(targetOffset);
                    state.ClearStack();
                    unreachable = true;
                    continue;
                }
                case >= 0x2C and <= 0x37: // short conditional branches
                {
                    var delta = il.ReadSByte();
                    ApplyGenericStackEffect(state, SingleBytePop[first], 0);
                    var targetOffset = il.Offset + delta;
                    if (targetOffset > il.Offset) state.SaveBranchStack(targetOffset);
                    continue;
                }
                case >= 0x39 and <= 0x44: // long conditional branches
                {
                    var delta = il.ReadInt32();
                    ApplyGenericStackEffect(state, SingleBytePop[first], 0);
                    var targetOffset = il.Offset + delta;
                    if (targetOffset > il.Offset) state.SaveBranchStack(targetOffset);
                    continue;
                }

                case 0x72: // ldstr
                {
                    var token = il.ReadInt32();
                    state.Push(captureStrings ? new EvalValue(EvalKind.StringToken, token) : EvalValue.Unknown);
                    continue;
                }
                case 0xD0: // ldtoken
                {
                    var token = il.ReadInt32();
                    state.Push(captureTypes ? new EvalValue(EvalKind.RawToken, token) : EvalValue.Unknown);
                    continue;
                }
                case 0x8D: // newarr
                    il.Offset += 4;
                    state.Pop();
                    state.Push(trackArrays ? state.AllocateArray() : EvalValue.Unknown);
                    continue;
                case 0xA2: // stelem.ref
                {
                    var value = state.Pop();
                    state.Pop(); // index
                    var array = state.Pop();
                    if (trackArrays && array.Kind == EvalKind.ArrayRef &&
                        value.Kind is EvalKind.StringToken or EvalKind.DescriptorHit)
                        state.AddArrayElement(array.Value, value.Kind, value.Value);
                    continue;
                }

                case 0x29: // calli
                    il.Offset += 4;
                    state.ClearStack();
                    state.Push(EvalValue.Unknown);
                    continue;

                case 0x28: // call
                case 0x6F: // callvirt
                case 0x73: // newobj
                {
                    var token = il.ReadInt32();
                    var isNewObj = first == 0x73;
                    HandleCall(
                        metadata, typeHandle, methodHandle, token, isNewObj,
                        captureTypes, captureFunctions, captureNewObj, trackArrays,
                        targetFilter, onCall, state,
                        ref resolvedCaller, ref resolvedGenericContext);
                    continue;
                }

                default:
                    il.Offset += opWidth;
                    ApplyGenericStackEffect(state, SingleBytePop[first], SingleBytePush[first]);
                    continue;
            }
        }
    }

    private static void HandleCall(
        MetadataReaderLease metadata,
        TypeDefinitionHandle typeHandle,
        MethodDefinitionHandle methodHandle,
        int token,
        bool isNewObj,
        bool captureTypes,
        bool captureFunctions,
        bool captureNewObj,
        bool trackArrays,
        Func<ResolvedMember, bool> targetFilter,
        Func<CallSite, EvalValue> onCall,
        WalkState state,
        ref (string TypeName, string MethodName)? resolvedCaller,
        ref MetadataTokenResolver.GenericNameContext? resolvedGenericContext)
    {
        var effect = metadata.Resolver.ResolveMethodStackEffect(token);
        if (!effect.IsValid)
        {
            state.ClearStack();
            return;
        }

        var popCount = isNewObj ? effect.ParameterCount : effect.CallPopCount;
        var hasThis = !isNewObj && effect.IsInstance;
        var argStart = state.StackCount - effect.ParameterCount;
        var receiver = hasThis && argStart > 0 ? state.PeekAt(argStart - 1) : EvalValue.Unknown;

        var target = metadata.Resolver.Resolve(token);
        if (target is null)
        {
            state.PopMany(popCount);
            if (isNewObj || effect.HasReturn) state.Push(EvalValue.Unknown);
            return;
        }

        var resolved = target.Value;

        if (!isNewObj && resolved.Display == GetTypeFromHandle)
        {
            var raw = effect.ParameterCount == 1 ? state.Pop() : EvalValue.Unknown;
            if (effect.ParameterCount != 1) state.PopMany(popCount);
            state.Push(captureTypes && raw.Kind == EvalKind.RawToken
                ? new EvalValue(EvalKind.TypeToken, raw.Value)
                : EvalValue.Unknown);
            return;
        }

        if (isNewObj)
        {
            if (captureFunctions && effect.ParameterCount == 2)
            {
                var fnArg = state.PeekAt(state.StackCount - 1);
                if (fnArg.Kind == EvalKind.FunctionToken)
                {
                    state.PopMany(2);
                    state.Push(fnArg);
                    return;
                }
            }

            if (trackArrays && effect.ParameterCount == 0 && IsCollectionType(resolved.DeclaringType))
            {
                state.Push(state.AllocateArray());
                return;
            }

            if (trackArrays && effect.ParameterCount == 1)
            {
                var onlyArg = state.PeekAt(state.StackCount - 1);
                if (onlyArg.Kind == EvalKind.ArrayRef && resolved.DeclaringType.Contains("ReadOnlyArray", StringComparison.Ordinal))
                {
                    state.Pop();
                    state.Push(onlyArg);
                    return;
                }
                if (onlyArg.Kind is EvalKind.StringToken or EvalKind.DescriptorHit &&
                    resolved.DeclaringType.Contains("ReadOnlySingleElementList", StringComparison.Ordinal))
                {
                    state.Pop();
                    var singleArray = state.AllocateArray();
                    state.AddArrayElement(singleArray.Value, onlyArg.Kind, onlyArg.Value);
                    state.Push(singleArray);
                    return;
                }
            }
        }
        else if (trackArrays && hasThis && receiver.Kind == EvalKind.ArrayRef &&
                 resolved.MemberName == "Add" && effect.ParameterCount == 1)
        {
            var item = state.PeekAt(state.StackCount - 1);
            if (item.Kind is EvalKind.StringToken or EvalKind.DescriptorHit)
                state.AddArrayElement(receiver.Value, item.Kind, item.Value);
            state.PopMany(popCount);
            if (effect.HasReturn) state.Push(EvalValue.Unknown);
            return;
        }

        if ((!isNewObj || captureNewObj) && targetFilter(resolved))
        {
            var args = state.PopArguments(effect.ParameterCount, hasThis);
            resolvedCaller ??= ResolveCaller(metadata, typeHandle, methodHandle);
            resolvedGenericContext ??= MetadataTokenResolver.GenericNameContext.From(metadata.Reader, typeHandle, methodHandle);

            var site = new CallSite(
                resolvedCaller.Value.TypeName,
                resolvedCaller.Value.MethodName,
                resolved,
                token,
                isNewObj,
                resolvedGenericContext.Value,
                args,
                state.Arrays,
                state.ArrayCount);

            var pushed = onCall(site);
            if (isNewObj || effect.HasReturn) state.Push(pushed);
            return;
        }

        state.PopMany(popCount);
        if (isNewObj || effect.HasReturn) state.Push(EvalValue.Unknown);
    }

    private static (string TypeName, string MethodName) ResolveCaller(
        MetadataReaderLease metadata, TypeDefinitionHandle typeHandle, MethodDefinitionHandle methodHandle)
    {
        var md = metadata.Reader;
        if (metadata.StateMachines.TryGetOwner(typeHandle, out var ownerMethodHandle))
        {
            var ownerDef = md.GetMethodDefinition(ownerMethodHandle);
            var ownerType = metadata.Resolver.TypeDefName(ownerDef.GetDeclaringType());
            var ownerMethod = md.GetString(ownerDef.Name);
            return UserFacingCaller(ownerType, ownerMethod);
        }

        var callerType = metadata.Resolver.TypeDefName(typeHandle);
        var callerMethod = md.GetString(md.GetMethodDefinition(methodHandle).Name);
        return UserFacingCaller(callerType, callerMethod);
    }

    private static bool IsCollectionType(string declaringType) =>
        declaringType is "System.Collections.Generic.List`1" or "System.Collections.Generic.HashSet`1";

    private static void ApplyGenericStackEffect(WalkState state, sbyte pop, sbyte push)
    {
        if (pop == PopAll)
        {
            state.ClearStack();
            return;
        }

        if (pop > 0) state.PopMany(pop);
        if (push > 0)
        {
            for (var i = 0; i < push; i++)
                state.Push(EvalValue.Unknown);
        }
    }

    private static sbyte WidthOf(OperandType operandType) => operandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget => 1,
        OperandType.ShortInlineI => 1,
        OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.ShortInlineR => 4,
        OperandType.InlineBrTarget => 4,
        OperandType.InlineField => 4,
        OperandType.InlineI => 4,
        OperandType.InlineMethod => 4,
        OperandType.InlineSig => 4,
        OperandType.InlineString => 4,
        OperandType.InlineTok => 4,
        OperandType.InlineType => 4,
        OperandType.InlineI8 => 8,
        OperandType.InlineR => 8,
        OperandType.InlineSwitch => SwitchOperand,
        _ => 0
    };

    private static sbyte PopCount(StackBehaviour pop) => pop switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or
            StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or
            StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or
            StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or
            StackBehaviour.Popref_popi_popref or StackBehaviour.Popref_popi_pop1 => 3,
        StackBehaviour.Varpop => VarStack,
        _ => PopAll
    };

    private static sbyte PushCount(StackBehaviour push) => push switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or
            StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
        StackBehaviour.Push1_push1 => 2,
        StackBehaviour.Varpush => VarStack,
        _ => 0
    };

    private sealed class WalkState
    {
        private readonly List<EvalValue> _stack = new(16);
        private readonly EvalValue[] _locals = new EvalValue[MaxTrackedLocals];
        private int _highestLocal = -1;
        private List<ArraySlot>? _arrays;
        private int _arrayCount;
        private Dictionary<int, EvalValue[]>? _branchStacks;

        public int StackCount => _stack.Count;

        public List<ArraySlot>? Arrays => _arrays;

        public int ArrayCount => _arrayCount;

        public void Reset()
        {
            _stack.Clear();
            if (_highestLocal >= 0)
            {
                Array.Clear(_locals, 0, _highestLocal + 1);
                _highestLocal = -1;
            }
            _arrayCount = 0;
            _branchStacks?.Clear();
        }

        public void Push(EvalValue value) => _stack.Add(value);

        public EvalValue Pop()
        {
            if (_stack.Count == 0) return EvalValue.Unknown;
            var last = _stack.Count - 1;
            var value = _stack[last];
            _stack.RemoveAt(last);
            return value;
        }

        public void PopMany(int count)
        {
            if (count <= 0) return;
            if (count >= _stack.Count) _stack.Clear();
            else _stack.RemoveRange(_stack.Count - count, count);
        }

        public EvalValue PeekAt(int index) =>
            (uint)index < (uint)_stack.Count ? _stack[index] : EvalValue.Unknown;

        public EvalValue[] PopArguments(int parameterCount, bool hasThis)
        {
            var args = parameterCount > 0 ? new EvalValue[parameterCount] : [];
            for (var i = parameterCount - 1; i >= 0; i--)
                args[i] = Pop();
            if (hasThis) Pop();
            return args;
        }

        public void Dup() => _stack.Add(_stack.Count > 0 ? _stack[^1] : EvalValue.Unknown);

        public void ClearStack() => _stack.Clear();

        public EvalValue GetLocal(int index) =>
            (uint)index < MaxTrackedLocals ? _locals[index] : EvalValue.Unknown;

        public void SetLocal(int index, EvalValue value)
        {
            if ((uint)index >= MaxTrackedLocals) return;
            _locals[index] = value;
            if (index > _highestLocal) _highestLocal = index;
        }

        public EvalValue AllocateArray()
        {
            _arrays ??= [];
            var id = _arrayCount++;
            if (id < _arrays.Count)
                _arrays[id].Reset();
            else
                _arrays.Add(new ArraySlot());
            return new EvalValue(EvalKind.ArrayRef, id);
        }

        public void AddArrayElement(int arrayId, EvalKind kind, int value)
        {
            if (_arrays is not null && (uint)arrayId < (uint)_arrayCount)
                _arrays[arrayId].Add(kind, value);
        }

        public void SaveBranchStack(int targetOffset)
        {
            _branchStacks ??= [];
            if (!_branchStacks.TryGetValue(targetOffset, out var existing))
            {
                _branchStacks[targetOffset] = _stack.Count == 0 ? [] : _stack.ToArray();
                return;
            }

            if (existing.Length != _stack.Count) return;
            for (var i = 0; i < existing.Length; i++)
            {
                if (existing[i].Kind == EvalKind.Unknown && _stack[i].Kind != EvalKind.Unknown)
                    existing[i] = _stack[i];
            }
        }

        public bool TryGetBranchStack(int offset, out EvalValue[] saved)
        {
            if (_branchStacks is not null && _branchStacks.TryGetValue(offset, out saved!))
                return true;
            saved = [];
            return false;
        }

        public void RestoreStack(EvalValue[] saved)
        {
            _stack.Clear();
            _stack.AddRange(saved);
        }

        public void MergeStack(EvalValue[] saved)
        {
            if (saved.Length != _stack.Count) return;
            for (var i = 0; i < saved.Length; i++)
            {
                if (_stack[i].Kind == EvalKind.Unknown && saved[i].Kind != EvalKind.Unknown)
                    _stack[i] = saved[i];
            }
        }
    }
}
