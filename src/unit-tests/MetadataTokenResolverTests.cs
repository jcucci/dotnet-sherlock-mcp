using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sherlock.MCP.Runtime.Il;

namespace Sherlock.MCP.Tests;

public class MetadataTokenResolverTests
{
    private const string SignatureSource = """
        namespace Acme.Signatures;

        public class Outer<T>
        {
            public class Inner<U> { }
            public class PlainInner { }
        }

        public class PlainOuter
        {
            public class Inner<T, U> { }
        }

        public class Probe
        {
            public void TakeArrays(int[] sz, int[,] rect2, string[,,] rect3) { }

            public void TakeNestedGenerics(
                Outer<int>.Inner<string> both,
                Outer<int>.PlainInner outerOnly,
                PlainOuter.Inner<int, string> innerOnly) { }

            public object[] TypeTokens() =>
            [
                typeof(int[,]),
                typeof(string[,,]),
                typeof(Outer<int>.Inner<string>),
                typeof(Outer<int>.PlainInner),
                typeof(PlainOuter.Inner<int, string>)
            ];
        }
        """;

    private static readonly Lazy<string> SignatureAssembly = new(EmitSignatureAssembly);

    [Theory]
    [InlineData(0x060FFFFF)] // Out-of-range MethodDefinition
    [InlineData(0x040FFFFF)] // Out-of-range FieldDefinition
    [InlineData(0x0A0FFFFF)] // Out-of-range MemberReference
    [InlineData(0x2B0FFFFF)] // Out-of-range MethodSpecification
    [InlineData(0x010FFFFF)] // Out-of-range TypeReference
    [InlineData(0x020FFFFF)] // Out-of-range TypeDefinition
    [InlineData(0x1B0FFFFF)] // Out-of-range TypeSpecification
    [InlineData(0x700FFFFF)] // Out-of-range UserString
    [InlineData(0x7F000001)] // Invalid table id
    [InlineData(0)]          // Nil token
    public void Resolve_MalformedOrOutOfRangeToken_ReturnsNullOrEmptyWithoutThrowing(int token)
    {
        using var stream = File.OpenRead(Assembly.GetExecutingAssembly().Location);
        using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        var resolver = new MetadataTokenResolver(pe.GetMetadataReader());

        Assert.Null(resolver.Resolve(token));
        Assert.Empty(resolver.ResolveMethodGenericArguments(token));
        Assert.Empty(resolver.ResolveMethodParameterTypes(token));
        Assert.Null(resolver.ResolveTypeToken(token));
        Assert.Null(resolver.ResolveUserString(token));
        Assert.True(resolver.LocalMethodDefinition(token).IsNil);
    }

    [Fact]
    public void SignatureProvider_FormatsMultiDimensionalArraysWithRank()
    {
        using var stream = File.OpenRead(SignatureAssembly.Value);
        using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        var md = pe.GetMetadataReader();
        var resolver = new MetadataTokenResolver(md);
        var methodToken = FindMethodToken(md, "Probe", "TakeArrays");

        var parameters = resolver.ResolveMethodParameterTypes(methodToken);

        Assert.Equal(["System.Int32[]", "System.Int32[,]", "System.String[,,]"], parameters.ToArray());
    }

    [Fact]
    public void SignatureProvider_RejectsExcessiveArrayRank()
    {
        using var stream = File.OpenRead(SignatureAssembly.Value);
        using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        var provider = new StringSignatureTypeProvider(pe.GetMetadataReader(), keepGenericArguments: true);

        Assert.Equal($"System.Int32[{new string(',', 31)}]", provider.GetArrayType("System.Int32", new ArrayShape(32, [], [])));
        Assert.Throws<BadImageFormatException>(() => provider.GetArrayType("System.Int32", new ArrayShape(33, [], [])));
        Assert.Throws<BadImageFormatException>(() => provider.GetArrayType("System.Int32", new ArrayShape(int.MaxValue, [], [])));
    }

    [Fact]
    public void SignatureProvider_FormatsNestedGenericInstantiations()
    {
        using var stream = File.OpenRead(SignatureAssembly.Value);
        using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        var md = pe.GetMetadataReader();
        var resolver = new MetadataTokenResolver(md);
        var methodToken = FindMethodToken(md, "Probe", "TakeNestedGenerics");

        var parameters = resolver.ResolveMethodParameterTypes(methodToken);

        Assert.Equal(
            [
                "Acme.Signatures.Outer<System.Int32>+Inner<System.String>",
                "Acme.Signatures.Outer<System.Int32>+PlainInner",
                "Acme.Signatures.PlainOuter+Inner<System.Int32, System.String>"
            ],
            parameters.ToArray());
    }

    [Fact]
    public void ResolveTypeToken_FormatsArraysAndNestedGenerics()
    {
        using var stream = File.OpenRead(SignatureAssembly.Value);
        using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        var md = pe.GetMetadataReader();
        var resolver = new MetadataTokenResolver(md);
        var methodHandle = FindMethodHandle(md, "Probe", "TypeTokens");
        var il = pe.GetMethodBody(md.GetMethodDefinition(methodHandle).RelativeVirtualAddress).GetILReader();

        var resolvedTypes = new List<string>();
        foreach (var tokenRef in IlInstructionReader.ReadTokenInstructions(il, includeOperandLoads: true))
        {
            if (tokenRef.Kind == IlRefKind.LdToken && resolver.ResolveTypeToken(tokenRef.Token) is { } name)
                resolvedTypes.Add(name);
        }

        Assert.Equal(
            [
                "System.Int32[,]",
                "System.String[,,]",
                "Acme.Signatures.Outer<System.Int32>+Inner<System.String>",
                "Acme.Signatures.Outer<System.Int32>+PlainInner",
                "Acme.Signatures.PlainOuter+Inner<System.Int32, System.String>"
            ],
            resolvedTypes);
    }

    private static int FindMethodToken(MetadataReader md, string typeName, string methodName) =>
        System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(FindMethodHandle(md, typeName, methodName));

    private static MethodDefinitionHandle FindMethodHandle(MetadataReader md, string typeName, string methodName)
    {
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var typeDef = md.GetTypeDefinition(typeHandle);
            if (md.GetString(typeDef.Name) != typeName) continue;
            foreach (var methodHandle in typeDef.GetMethods())
            {
                if (md.GetString(md.GetMethodDefinition(methodHandle).Name) == methodName)
                    return methodHandle;
            }
        }
        throw new InvalidOperationException($"{typeName}.{methodName} not found");
    }

    private static string EmitSignatureAssembly()
    {
        var dir = TestHandles.NewStateDirectory();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "Acme.Signatures.dll");
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll")
            .Select(p => MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            "Acme.Signatures",
            [CSharpSyntaxTree.ParseText(SignatureSource)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = File.Create(path);
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        return path;
    }
}
