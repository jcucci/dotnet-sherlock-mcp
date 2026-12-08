using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Sherlock.MCP.Runtime.Il;
using Sherlock.MCP.Tests.IlAnalysisFixtures;

namespace Sherlock.MCP.Tests;

public class IlInstructionReaderTests
{
    private const int SampleToken = 0x06000001;
    private static readonly byte[] SampleTokenBytes = { 0x01, 0x00, 0x00, 0x06 };

    [Fact]
    public void EmptyOrNull_YieldsNothing()
    {
        Assert.Empty(IlInstructionReader.ReadTokenInstructions(null));
        Assert.Empty(IlInstructionReader.ReadTokenInstructions(Array.Empty<byte>()));
    }

    [Fact]
    public void EightByteOperand_DoesNotDesyncFollowingCallToken()
    {
        // nop; ldc.i8 <8 bytes>; call <token>; ret
        var il = new List<byte> { 0x00, 0x21 };
        il.AddRange(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        il.Add(0x28);
        il.AddRange(SampleTokenBytes);
        il.Add(0x2A);

        var refs = IlInstructionReader.ReadTokenInstructions(il.ToArray()).ToArray();

        var single = Assert.Single(refs);
        Assert.Equal(IlRefKind.Call, single.Kind);
        Assert.Equal(SampleToken, single.Token);
    }

    [Fact]
    public void Switch_VariableOperand_DoesNotDesyncFollowingCallToken()
    {
        // switch (count=2) target0 target1; call <token>; ret
        var il = new List<byte> { 0x45 };
        il.AddRange(new byte[] { 0x02, 0x00, 0x00, 0x00 });
        il.AddRange(new byte[] { 0xAA, 0xAA, 0xAA, 0xAA });
        il.AddRange(new byte[] { 0xBB, 0xBB, 0xBB, 0xBB });
        il.Add(0x28);
        il.AddRange(SampleTokenBytes);
        il.Add(0x2A);

        var refs = IlInstructionReader.ReadTokenInstructions(il.ToArray()).ToArray();

        var single = Assert.Single(refs);
        Assert.Equal(IlRefKind.Call, single.Kind);
        Assert.Equal(SampleToken, single.Token);
    }

    [Fact]
    public void TrailingPrefixByte_StopsGracefully()
    {
        // call <token>; lone 0xFE prefix with no second byte
        var il = new List<byte> { 0x28 };
        il.AddRange(SampleTokenBytes);
        il.Add(0xFE);

        var refs = IlInstructionReader.ReadTokenInstructions(il.ToArray()).ToArray();

        var single = Assert.Single(refs);
        Assert.Equal(IlRefKind.Call, single.Kind);
    }

    [Fact]
    public void ClassifiesCallFieldAndNewObjOpcodes()
    {
        // newobj <tok>; callvirt <tok>; ldsfld <tok>; stfld <tok>; ret
        var il = new List<byte>();
        il.Add(0x73); il.AddRange(SampleTokenBytes);
        il.Add(0x6F); il.AddRange(SampleTokenBytes);
        il.Add(0x7E); il.AddRange(SampleTokenBytes);
        il.Add(0x7D); il.AddRange(SampleTokenBytes);
        il.Add(0x2A);

        var kinds = IlInstructionReader.ReadTokenInstructions(il.ToArray()).Select(r => r.Kind).ToArray();

        Assert.Equal(
            new[] { IlRefKind.NewObj, IlRefKind.CallVirt, IlRefKind.LdsFld, IlRefKind.StFld },
            kinds);
    }

    [Fact]
    public void TwoByteLdftn_IsClassified()
    {
        // ldftn (0xFE 0x06) <token>; ret
        var il = new List<byte> { 0xFE, 0x06 };
        il.AddRange(SampleTokenBytes);
        il.Add(0x2A);

        var single = Assert.Single(IlInstructionReader.ReadTokenInstructions(il.ToArray()).ToArray());
        Assert.Equal(IlRefKind.LdFtn, single.Kind);
    }

    [Fact]
    public void OperandLoads_AreOptIn()
    {
        // ldstr <string token>; ldtoken <type token>; call <token>; ret
        byte[] il = [0x72, 0x01, 0x00, 0x00, 0x70, 0xD0, 0x01, 0x00, 0x00, 0x02, 0x28, .. SampleTokenBytes, 0x2A];

        var calls = IlInstructionReader.ReadTokenInstructions(il).ToArray();
        var withOperands = IlInstructionReader.ReadTokenInstructions(il, includeOperandLoads: true).ToArray();

        Assert.Equal(IlRefKind.Call, Assert.Single(calls).Kind);
        Assert.Equal(
            [new IlTokenRef(IlRefKind.LdStr, 0x70000001), new IlTokenRef(IlRefKind.LdToken, 0x02000001), new IlTokenRef(IlRefKind.Call, SampleToken)],
            withOperands);
    }

    [Fact]
    public void ClassifiesFieldAddressOpcodes()
    {
        // ldflda <tok>; ldsflda <tok>; ret
        byte[] il = [0x7C, .. SampleTokenBytes, 0x7F, .. SampleTokenBytes, 0x2A];

        var refs = IlInstructionReader.ReadTokenInstructions(il);

        Assert.Equal(
            [new IlTokenRef(IlRefKind.LdFldA, SampleToken), new IlTokenRef(IlRefKind.LdsFldA, SampleToken)],
            refs);
    }

    [Fact]
    public void TwoByteUnknownOpcode_StopsGracefully()
    {
        // call <tok>; 0xFE 0x25 (out-of-table); call <tok>; ret
        byte[] outOfRange = [0x28, .. SampleTokenBytes, 0xFE, 0x25, 0x28, .. SampleTokenBytes, 0x2A];
        // call <tok>; 0xFE 0x08 (unassigned slot inside table); call <tok>; ret
        byte[] unassigned = [0x28, .. SampleTokenBytes, 0xFE, 0x08, 0x28, .. SampleTokenBytes, 0x2A];

        Assert.Single(IlInstructionReader.ReadTokenInstructions(outOfRange));
        Assert.Single(IlInstructionReader.ReadTokenInstructions(unassigned));
    }

    [Fact]
    public void BlobReader_MatchesByteArrayReader()
    {
        var method = typeof(IlSampleSubject).GetMethod(nameof(IlSampleSubject.DoWork))!;
        using var stream = File.OpenRead(Assembly.GetExecutingAssembly().Location);
        using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        var md = pe.GetMetadataReader();
        var def = md.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.EntityHandle(method.MetadataToken));
        var body = pe.GetMethodBody(def.RelativeVirtualAddress);

        var fromBytes = IlInstructionReader.ReadTokenInstructions(body.GetILBytes(), includeOperandLoads: true);
        var fromBlob = new List<IlTokenRef>();
        foreach (var tokenRef in IlInstructionReader.ReadTokenInstructions(body.GetILReader(), includeOperandLoads: true))
            fromBlob.Add(tokenRef);

        Assert.NotEmpty(fromBlob);
        Assert.Equal(fromBytes, fromBlob);
    }
}
