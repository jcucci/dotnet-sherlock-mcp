using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Sherlock.MCP.Runtime.Il;

internal enum IlRefKind
{
    None,
    Call,
    CallVirt,
    NewObj,
    LdFtn,
    LdVirtFtn,
    LdFld,
    LdsFld,
    StFld,
    StsFld,
    LdStr,
    LdToken,
    LdFldA,
    LdsFldA
}

internal readonly record struct IlTokenRef(IlRefKind Kind, int Token);

// Walks raw IL bytes and yields the metadata-token operands of call/field instructions.
// The operand-size tables are derived from System.Reflection.Emit.OpCodes so every opcode width is
// transcription-free: a wrong width would silently desync the instruction pointer.
internal static class IlInstructionReader
{
    private const sbyte UnknownOpcode = -1;
    private const sbyte SwitchOperand = -2;
    private const int SingleByteTableSize = 256;
    private const int TwoByteTableSize = 32;

    private static readonly sbyte[] SingleByteWidths;
    private static readonly sbyte[] TwoByteWidths;

    static IlInstructionReader()
    {
        SingleByteWidths = new sbyte[SingleByteTableSize];
        TwoByteWidths = new sbyte[TwoByteTableSize];
        Array.Fill(SingleByteWidths, UnknownOpcode);
        Array.Fill(TwoByteWidths, UnknownOpcode);

        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op) continue;

            var value = (ushort)op.Value;
            var width = WidthOf(op.OperandType);
            if (value < SingleByteTableSize)
                SingleByteWidths[value] = width;
            else if ((value >> 8) == 0xFE && (value & 0xFF) < TwoByteTableSize)
                TwoByteWidths[value & 0xFF] = width;
        }
    }

    internal static IlTokenEnumerator ReadTokenInstructions(BlobReader reader, bool includeOperandLoads = false) =>
        new(reader, includeOperandLoads);

    internal static IlTokenRef[] ReadTokenInstructions(byte[]? il, bool includeOperandLoads = false)
    {
        if (il is null || il.Length == 0) return [];

        var results = new List<IlTokenRef>();
        var ip = 0;
        var len = il.Length;

        while (ip < len)
        {
            var first = il[ip++];
            sbyte width;
            IlRefKind kind;

            if (first == 0xFE)
            {
                if (ip >= len) break;
                var second = il[ip++];
                if (second >= TwoByteTableSize) break;
                width = TwoByteWidths[second];
                if (width == UnknownOpcode) break;
                kind = ClassifyTwoByte(second);
            }
            else
            {
                width = SingleByteWidths[first];
                if (width == UnknownOpcode) break;
                if (width == SwitchOperand)
                {
                    if (ip + 4 > len) break;
                    var count = ReadInt32(il, ip);
                    var next = (long)ip + 4 + ((long)count * 4);
                    if (count < 0 || next > len) break;
                    ip = (int)next;
                    continue;
                }
                kind = ClassifySingleByte(first, includeOperandLoads);
            }

            if (ip + width > len) break;

            if (kind != IlRefKind.None)
                results.Add(new IlTokenRef(kind, ReadInt32(il, ip)));

            ip += width;
        }

        return results.ToArray();
    }

    internal struct IlTokenEnumerator
    {
        private BlobReader _reader;
        private readonly bool _includeOperandLoads;
        private IlTokenRef _current;

        internal IlTokenEnumerator(BlobReader reader, bool includeOperandLoads)
        {
            _reader = reader;
            _includeOperandLoads = includeOperandLoads;
            _current = default;
        }

        public readonly IlTokenRef Current => _current;

        public readonly IlTokenEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            while (_reader.RemainingBytes > 0)
            {
                var first = _reader.ReadByte();
                sbyte width;
                IlRefKind kind;

                if (first == 0xFE)
                {
                    if (_reader.RemainingBytes == 0) return false;
                    var second = _reader.ReadByte();
                    if (second >= TwoByteTableSize) return false;
                    width = TwoByteWidths[second];
                    if (width == UnknownOpcode) return false;
                    kind = ClassifyTwoByte(second);
                }
                else
                {
                    width = SingleByteWidths[first];
                    if (width == UnknownOpcode) return false;
                    if (width == SwitchOperand)
                    {
                        if (_reader.RemainingBytes < 4) return false;
                        var count = _reader.ReadInt32();
                        var skip = (long)count * 4;
                        if (count < 0 || skip > _reader.RemainingBytes) return false;
                        _reader.Offset += (int)skip;
                        continue;
                    }
                    kind = ClassifySingleByte(first, _includeOperandLoads);
                }

                if (width > _reader.RemainingBytes) return false;

                if (kind != IlRefKind.None)
                {
                    _current = new IlTokenRef(kind, _reader.ReadInt32());
                    return true;
                }

                _reader.Offset += width;
            }

            return false;
        }
    }

    private static IlRefKind ClassifySingleByte(byte opcode, bool includeOperandLoads) => opcode switch
    {
        0x28 => IlRefKind.Call,
        0x6F => IlRefKind.CallVirt,
        0x72 when includeOperandLoads => IlRefKind.LdStr,
        0x73 => IlRefKind.NewObj,
        0x7B => IlRefKind.LdFld,
        0x7C => IlRefKind.LdFldA,
        0x7D => IlRefKind.StFld,
        0x7E => IlRefKind.LdsFld,
        0x7F => IlRefKind.LdsFldA,
        0x80 => IlRefKind.StsFld,
        0xD0 when includeOperandLoads => IlRefKind.LdToken,
        _ => IlRefKind.None
    };

    private static IlRefKind ClassifyTwoByte(byte second) => second switch
    {
        0x06 => IlRefKind.LdFtn,
        0x07 => IlRefKind.LdVirtFtn,
        _ => IlRefKind.None
    };

    private static int ReadInt32(byte[] il, int offset) =>
        il[offset] | (il[offset + 1] << 8) | (il[offset + 2] << 16) | (il[offset + 3] << 24);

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
}
