using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ApiDiff;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Completions;
using Sherlock.MCP.Runtime.Contracts.MemberAnalysis;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Contracts.Search;
using Sherlock.MCP.Runtime.Decompilation;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Tests;

public class MetadataFidelityRegressionTests
{
    private static readonly string FixturesAssemblyPath = FidelityFixture.Shared.AssemblyPath;
    private static readonly string ClosedShapesAssemblyPath = FidelityFixture.Shared.ClosedShapesAssemblyPath;
    private static readonly string IsolatedConsumerPath = FidelityFixture.Shared.IsolatedConsumerPath;
    private static readonly string BrokenClosedAssemblyPath = FidelityFixture.Shared.BrokenClosedAssemblyPath;
    private static readonly IInspectionContextProvider Contexts = new SharedInspectionContextProvider(new RuntimeOptions());
    private static readonly MemberAnalysisService MemberAnalysis = new(Contexts);
    private static readonly TypeAnalysisService TypeAnalysis = new(Contexts);

    [Fact]
    public void InterfaceImpl_IsNotSealed_AndSealedOverride_IsSealed()
    {
        var implMethods = MemberAnalysis.GetMethods(FixturesAssemblyPath, "Fidelity.PlainImpl");
        var plainMethod = Assert.Single(implMethods, m => m.Name == "Work");
        Assert.False(plainMethod.IsSealed);
        Assert.False(plainMethod.IsOverride);
        Assert.False(plainMethod.IsVirtual);
        Assert.Equal("public void Work()", plainMethod.Signature);

        var virtualMethod = Assert.Single(implMethods, m => m.Name == "VirtualWork");
        Assert.False(virtualMethod.IsSealed);
        Assert.False(virtualMethod.IsOverride);
        Assert.True(virtualMethod.IsVirtual);
        Assert.Equal("public virtual void VirtualWork()", virtualMethod.Signature);

        var implProps = MemberAnalysis.GetProperties(FixturesAssemblyPath, "Fidelity.PlainImpl");
        var plainProp = Assert.Single(implProps, p => p.Name == "Code");
        Assert.False(plainProp.IsSealed);
        Assert.False(plainProp.IsOverride);
        Assert.Equal("public int Code { get; set; }", plainProp.Signature);

        var implEvents = MemberAnalysis.GetEvents(FixturesAssemblyPath, "Fidelity.PlainImpl");
        var plainEvent = Assert.Single(implEvents, e => e.Name == "Changed");
        Assert.False(plainEvent.IsSealed);
        Assert.False(plainEvent.IsOverride);
        Assert.Equal("public event EventHandler Changed", plainEvent.Signature);

        var sealedMethods = MemberAnalysis.GetMethods(FixturesAssemblyPath, "Fidelity.SealedDerived");
        var sealedOverride = Assert.Single(sealedMethods, m => m.Name == "VirtualWork");
        Assert.True(sealedOverride.IsSealed);
        Assert.True(sealedOverride.IsOverride);
        Assert.False(sealedOverride.IsVirtual);
        Assert.Equal("public sealed override void VirtualWork()", sealedOverride.Signature);

        var plainOverride = Assert.Single(sealedMethods, m => m.Name == "OpenWork");
        Assert.False(plainOverride.IsSealed);
        Assert.True(plainOverride.IsOverride);
        Assert.True(plainOverride.IsVirtual);
        Assert.Equal("public override void OpenWork()", plainOverride.Signature);

        var sealedProps = MemberAnalysis.GetProperties(FixturesAssemblyPath, "Fidelity.SealedDerived");
        var sealedProp = Assert.Single(sealedProps, p => p.Name == "Label");
        Assert.True(sealedProp.IsSealed);
        Assert.True(sealedProp.IsOverride);
        Assert.Equal("public sealed override string Label { get; set; }", sealedProp.Signature);

        var sealedEvents = MemberAnalysis.GetEvents(FixturesAssemblyPath, "Fidelity.SealedDerived");
        var sealedEvent = Assert.Single(sealedEvents, e => e.Name == "Updated");
        Assert.True(sealedEvent.IsSealed);
        Assert.True(sealedEvent.IsOverride);
        Assert.Equal("public sealed override event EventHandler Updated", sealedEvent.Signature);
    }

    [Fact]
    public void ByRefParameters_ClassifyInRefOut_WithoutTrailingAmpersand()
    {
        var method = Assert.Single(
            MemberAnalysis.GetMethods(FixturesAssemblyPath, "Fidelity.SignatureShapes"),
            m => m.Name == "ByRefParams");

        Assert.Equal(3, method.Parameters.Length);

        var inParam = method.Parameters[0];
        Assert.True(inParam.IsIn);
        Assert.False(inParam.IsRef);
        Assert.False(inParam.IsOut);
        Assert.Equal("int", inParam.TypeName);

        var refParam = method.Parameters[1];
        Assert.False(refParam.IsIn);
        Assert.True(refParam.IsRef);
        Assert.False(refParam.IsOut);
        Assert.Equal("int", refParam.TypeName);

        var outParam = method.Parameters[2];
        Assert.False(outParam.IsIn);
        Assert.False(outParam.IsRef);
        Assert.True(outParam.IsOut);
        Assert.Equal("string", outParam.TypeName);

        Assert.Equal("public void ByRefParams(in int a, ref int b, out string c)", method.Signature);
    }

    [Fact]
    public void ApiDiff_DetectsInToRefParameterModifierChange()
    {
        var left = FidelityFixture.EmitInline("ApiDiffInLeft", "namespace Demo { public class S { public void M(in int x) { } } }");
        var right = FidelityFixture.EmitInline("ApiDiffInRight", "namespace Demo { public class S { public void M(ref int x) { } } }");

        var diff = new ApiDiffService(Contexts).Compare(left, null, right, null);

        var change = Assert.Single(diff.Changes, c => c.MemberName == "M");
        Assert.True(change.Breaking);
        Assert.Contains(change.Reasons, r => r.Description.Contains("'in'", StringComparison.Ordinal) && r.Description.Contains("'ref'", StringComparison.Ordinal));
    }

    [Fact]
    public void ParamsCollections_AreDetectedAsParams()
    {
        var methods = MemberAnalysis.GetMethods(FixturesAssemblyPath, "Fidelity.SignatureShapes");

        var spanParams = Assert.Single(methods, m => m.Name == "ParamsSpan");
        Assert.True(spanParams.Parameters[0].IsParams);
        Assert.Equal("public void ParamsSpan(params ReadOnlySpan<int> items)", spanParams.Signature);

        var listParams = Assert.Single(methods, m => m.Name == "ParamsList");
        Assert.True(listParams.Parameters[0].IsParams);
        Assert.Equal("public void ParamsList(params List<string> items)", listParams.Signature);
    }

    [Fact]
    public void PropertyAccessModifier_UsesMostAccessibleAccessor_AndRendersInit()
    {
        var props = MemberAnalysis.GetProperties(FixturesAssemblyPath, "Fidelity.SignatureShapes",
            new MemberFilterOptions { IncludePublic = true, IncludeNonPublic = true });

        var privateGetPublicSet = Assert.Single(props, p => p.Name == "PrivateGetPublicSet");
        Assert.Equal("public", privateGetPublicSet.AccessModifier);
        Assert.Equal("private", privateGetPublicSet.GetterAccessModifier);
        Assert.Equal("public", privateGetPublicSet.SetterAccessModifier);
        Assert.Equal("public int PrivateGetPublicSet { get; set; }", privateGetPublicSet.Signature);

        var privateGetProtectedSet = Assert.Single(props, p => p.Name == "PrivateGetProtectedSet");
        Assert.Equal("protected", privateGetProtectedSet.AccessModifier);
        Assert.Equal("private", privateGetProtectedSet.GetterAccessModifier);
        Assert.Equal("protected", privateGetProtectedSet.SetterAccessModifier);

        var initOnly = Assert.Single(props, p => p.Name == "InitOnly");
        Assert.Equal("public string InitOnly { get; init; }", initOnly.Signature);
    }

    [Fact]
    public void EnumDefaults_UnderMetadataLoadContext_RenderNamedLiterals()
    {
        var method = Assert.Single(
            MemberAnalysis.GetMethods(FixturesAssemblyPath, "Fidelity.SignatureShapes"),
            m => m.Name == "EnumDefaults");

        Assert.Equal("SampleMode.Fast", method.Parameters[0].DefaultValue);
        Assert.Equal("SampleMode.Slow", method.Parameters[1].DefaultValue);
        Assert.Equal("SampleFlags.Read | SampleFlags.Write", method.Parameters[2].DefaultValue);
        Assert.Equal("(SampleMode)99", method.Parameters[3].DefaultValue);
        Assert.Contains("mode = SampleMode.Fast", method.Signature);
        Assert.Contains("flags = SampleFlags.Read | SampleFlags.Write", method.Signature);
    }

    [Fact]
    public void ConstructorSignature_StripsGenericArity()
    {
        var ctors = MemberAnalysis.GetConstructors(FixturesAssemblyPath, "Fidelity.GenericBox`2");
        var ctor = Assert.Single(ctors);

        Assert.Equal("public GenericBox(T first, U second)", ctor.Signature);
        Assert.DoesNotContain('`', ctor.Signature);
    }

    [Fact]
    public void MemberSorting_UsesOrdinalComparer()
    {
        var methods = MemberAnalysis.GetMethods(FixturesAssemblyPath, "Fidelity.OrdinalOrder",
            new MemberFilterOptions { IncludeDeclaredOnly = true, SortBy = "name", SortOrder = "asc" });

        Assert.Equal(["Alpha", "_Beta", "alpha"], methods.Select(m => m.Name).ToArray());
    }

    [Fact]
    public void GetParameterAttributes_DoesNotFallBackToConstructorOnUnknownMethod()
    {
        var unknown = MemberAnalysisTools.GetParameterAttributes(
            Contexts, TestMiddleware.Fresh, TestHandles.Registry,
            "Fidelity.AttrTarget", "DoesNotExist", parameterIndex: 0,
            assemblyPath: FixturesAssemblyPath, noCache: true);
        Assert.Equal("MemberNotFound", JsonElement.Parse(unknown).GetProperty("code").GetString());

        foreach (var ctorName in new[] { ".ctor", "ctor", "AttrTarget" })
        {
            var ctorResult = MemberAnalysisTools.GetParameterAttributes(
                Contexts, TestMiddleware.Fresh, TestHandles.Registry,
                "Fidelity.AttrTarget", ctorName, parameterIndex: 0,
                assemblyPath: FixturesAssemblyPath, noCache: true);
            var data = JsonElement.Parse(ctorResult).GetProperty("data");
            Assert.Contains(
                data.GetProperty("attributes").EnumerateArray(),
                a => a.GetProperty("attributeType").GetString() == "Fidelity.DerivedCustomAttribute");
        }
    }

    [Fact]
    public void GetMemberAttributes_ValidatesKind_ChecksConstructorName_AndNormalizesCacheKey()
    {
        var invalidKind = MemberAnalysisTools.GetMemberAttributes(
            Contexts, TestMiddleware.Fresh, TestHandles.Registry,
            "Fidelity.AttrTarget", "bogus", "Run",
            assemblyPath: FixturesAssemblyPath, noCache: true);
        Assert.Equal("InvalidArgument", JsonElement.Parse(invalidKind).GetProperty("code").GetString());

        var nullKind = MemberAnalysisTools.GetMemberAttributes(
            Contexts, TestMiddleware.Fresh, TestHandles.Registry,
            "Fidelity.AttrTarget", null!, "Run",
            assemblyPath: FixturesAssemblyPath, noCache: true);
        Assert.Equal("InvalidArgument", JsonElement.Parse(nullKind).GetProperty("code").GetString());

        var badCtorName = MemberAnalysisTools.GetMemberAttributes(
            Contexts, TestMiddleware.Fresh, TestHandles.Registry,
            "Fidelity.AttrTarget", "constructor", "NotAConstructor",
            assemblyPath: FixturesAssemblyPath, noCache: true);
        Assert.Equal("MemberNotFound", JsonElement.Parse(badCtorName).GetProperty("code").GetString());

        var validCtor = MemberAnalysisTools.GetMemberAttributes(
            Contexts, TestMiddleware.Fresh, TestHandles.Registry,
            "Fidelity.AttrTarget", "constructor", ".ctor",
            assemblyPath: FixturesAssemblyPath, noCache: true);
        Assert.Equal("member.attributes", JsonElement.Parse(validCtor).GetProperty("kind").GetString());

        var cache = new CountingCache();
        var middleware = new ToolMiddleware(cache, new NoopTelemetry(), new RuntimeOptions());
        MemberAnalysisTools.GetMemberAttributes(Contexts, middleware, TestHandles.Registry, "Fidelity.AttrTarget", "Method", "Run", assemblyPath: FixturesAssemblyPath);
        MemberAnalysisTools.GetMemberAttributes(Contexts, middleware, TestHandles.Registry, "Fidelity.AttrTarget", "  method  ", "Run", assemblyPath: FixturesAssemblyPath);
        Assert.Equal(1, cache.Sets);
        Assert.Equal(1, cache.Hits);
    }

    [Fact]
    public void PublicNestedTypeInsideInternalOuter_IsNotVisibleAcrossServices()
    {
        const string leakedName = "PublicInsideInternal";

        Assert.DoesNotContain(TypeAnalysis.GetTypesFromAssembly(FixturesAssemblyPath), t => t.Name == leakedName);
        Assert.DoesNotContain(TypeAnalysis.GetTypeSummariesPage(FixturesAssemblyPath, 0, 200).Items, t => t.FullName.Contains(leakedName, StringComparison.Ordinal));

        var search = new SearchService(Contexts).SearchMembers(FixturesAssemblyPath, leakedName, new SearchOptions { IncludeNonPublic = false }, 0, 50);
        Assert.Empty(search.Items);

        var impls = new ReverseLookupService(Contexts).FindImplementations([FixturesAssemblyPath], "Fidelity.ISampleContract", new ReverseLookupOptions { IncludeNonPublic = false });
        Assert.DoesNotContain(impls, h => h.TypeFullName.Contains(leakedName, StringComparison.Ordinal));

        var completions = new CompletionService(Contexts, new XmlDocService(), new RecentAssemblyRegistry()).CompleteTypeName(FixturesAssemblyPath, leakedName);
        Assert.DoesNotContain(completions.Values, v => v.Contains(leakedName, StringComparison.Ordinal));

        var callers = new IlAnalysisService(Contexts, (IMetadataReaderProvider)Contexts).FindInboundCallers(
            [FixturesAssemblyPath], "Fidelity.CallTarget", new ReverseLookupOptions { IncludeNonPublic = false }).Hits;
        Assert.DoesNotContain(callers, h => h.CallerTypeFullName.Contains(leakedName, StringComparison.Ordinal));
    }

    [Fact]
    public void NestedTypes_ExcludePrivateInTypeList_AndExcludeCompilerGeneratedEverywhere()
    {
        var listedHost = Assert.Single(TypeAnalysis.GetTypesFromAssembly(FixturesAssemblyPath), t => t.Name == "HostWithNested");
        Assert.Equal(["VisibleNested"], listedHost.NestedTypes.Select(n => n.Name).ToArray());

        var typeInfo = TypeAnalysis.GetTypeInfo(FixturesAssemblyPath, "Fidelity.HostWithNested")!;
        Assert.DoesNotContain(typeInfo.NestedTypes, n => n.Name.Contains('<'));
        Assert.Contains(typeInfo.NestedTypes, n => n.Name == "VisibleNested");

        var nestedLookup = TypeAnalysis.GetNestedTypes(FixturesAssemblyPath, "Fidelity.HostWithNested")!.Value;
        Assert.DoesNotContain(nestedLookup.NestedTypes, n => n.Name.Contains('<'));
        Assert.Contains(nestedLookup.NestedTypes, n => n.Name == "PrivateNested");
    }

    [Fact]
    public void GetTypeSummariesPage_PagesWithoutFullProjection()
    {
        var all = TypeAnalysis.GetTypeSummariesPage(FixturesAssemblyPath, 0, 200);
        var slice = TypeAnalysis.GetTypeSummariesPage(FixturesAssemblyPath, 2, 3);

        Assert.Equal(all.Total, slice.Total);
        Assert.Equal(all.Items.Skip(2).Take(3).Select(t => t.FullName), slice.Items.Select(t => t.FullName));
        var closedSummaries = TypeAnalysis.GetTypeSummariesPage(ClosedShapesAssemblyPath, 0, 50);
        var closedIface = Assert.Single(closedSummaries.Items, t => t.FullName == "Fidelity.IClosedContract");
        Assert.True(closedIface.IsClosed);
    }

    [Fact]
    public void AttributeUtils_ReadsInheritedAttributeUsage()
    {
        var method = Assert.Single(
            MemberAnalysis.GetMethods(FixturesAssemblyPath, "Fidelity.AttrTarget"),
            m => m.Name == "Run");

        var attr = Assert.Single(method.CustomAttributes, a => a.AttributeType == "Fidelity.DerivedCustomAttribute");
        Assert.True(attr.AllowMultiple);
        Assert.Equal(AttributeTargets.Method | AttributeTargets.Parameter, attr.ValidOn);
    }

    [Fact]
    public void ClosedInterfaceHierarchy_ReportsInterfaceKind_AndDeduplicatesDerivedTypes()
    {
        var hierarchy = TypeAnalysis.GetTypeHierarchy(ClosedShapesAssemblyPath, "Fidelity.IClosedContract")!;

        Assert.NotNull(hierarchy.DerivedTypes);
        Assert.Equal(["Fidelity.ClosedContractImpl"], hierarchy.DerivedTypes.Select(d => d.TypeFullName).ToArray());
        Assert.All(hierarchy.DerivedTypes, d => Assert.Equal("interface", d.Kind));
    }

    [Fact]
    public void UnresolvableMetadata_IsGuardedPerItemWithoutCrashing()
    {
        using var lease = Contexts.Acquire(IsolatedConsumerPath);
        var consumerType = lease.Assembly.GetType("Consumer.BrokenAttributesType")!;

        var typeAttrs = TypeAnalysis.GetTypeAttributes(consumerType);
        Assert.Contains(typeAttrs, a => a.AttributeType == "System.ObsoleteAttribute");

        var methods = MemberAnalysis.GetMethods(IsolatedConsumerPath, "Consumer.BrokenAttributesType");
        var method = Assert.Single(methods, m => m.Name == "CallWithBrokenAttr");
        Assert.Contains(method.CustomAttributes, a => a.AttributeType == "System.ObsoleteAttribute");
        Assert.True(method.Parameters[0].IsParams);

        var events = MemberAnalysis.GetEvents(IsolatedConsumerPath, "Consumer.BrokenAttributesType");
        var brokenEvent = Assert.Single(events, e => e.Name == "BrokenEvent");
        Assert.Equal("?", brokenEvent.EventHandlerTypeName);
        Assert.Equal("public event ? BrokenEvent", brokenEvent.Signature);

        var fields = MemberAnalysis.GetFields(IsolatedConsumerPath, "Consumer.BrokenAttributesType");
        var brokenField = Assert.Single(fields, f => f.Name == "BrokenField");
        Assert.Equal("?", brokenField.TypeName);

        var brokenDerived = lease.Assembly.GetType("Consumer.BrokenDerivedType")!;
        var suggestions = NameSuggestions.ForMembers(brokenDerived, "LocalMethd", "method");
        Assert.Contains("LocalMethod", suggestions);

        var brokenReturn = consumerType.GetMethod("ReturnsGenericOfMissing")!;
        var formatted = DecompilationTargets.FormatSignature(brokenReturn);
        Assert.Equal("? ReturnsGenericOfMissing()", formatted);

        using var brokenClosedLease = Contexts.Acquire(BrokenClosedAssemblyPath);
        var brokenClosed = brokenClosedLease.Assembly.GetType("Consumer.BrokenClosedType")!;
        Assert.Null(CompilerTypeShapes.ClosedDerivedTypes(brokenClosed));
    }

    private sealed class CountingCache : IToolResponseCache
    {
        private readonly Dictionary<string, object> _store = new(StringComparer.Ordinal);
        public int Hits { get; private set; }
        public int Sets { get; private set; }

        public bool TryGet(string key, out string? payload) => TryGet<string>(key, out payload);

        public void Set(string key, string payload, TimeSpan ttl) => Set(key, payload, payload.Length * sizeof(char), ttl);

        public bool TryGet<T>(string key, out T? value) where T : class
        {
            if (_store.TryGetValue(key, out var stored) && stored is T typed)
            {
                Hits++;
                value = typed;
                return true;
            }
            value = null;
            return false;
        }

        public void Set<T>(string key, T value, int estimatedBytes, TimeSpan ttl) where T : class
        {
            Sets++;
            _store[key] = value;
        }
    }

    private sealed class FidelityFixture
    {
        private static readonly Lazy<FidelityFixture> Instance = new(() => new FidelityFixture());

        public static FidelityFixture Shared => Instance.Value;

        public string Root { get; }

        public string AssemblyPath { get; }

        public string ClosedShapesAssemblyPath { get; }

        public string IsolatedConsumerPath { get; }

        public string BrokenClosedAssemblyPath { get; }

        private FidelityFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "sherlock-fidelity", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { Directory.Delete(Root, recursive: true); } catch { }
            };

            AssemblyPath = EmitAssembly(Path.Combine(Root, "Fidelity.dll"), "Fidelity", MainSource, []);
            ClosedShapesAssemblyPath = EmitClosedShapesAssembly(Path.Combine(Root, "ClosedShapes.dll"));

            var missingDepDir = Path.Combine(Root, "missing-dep");
            Directory.CreateDirectory(missingDepDir);
            var missingDepPath = EmitAssembly(Path.Combine(missingDepDir, "MissingDep.dll"), "MissingDep", MissingDepSource, []);

            var consumerDir = Path.Combine(Root, "consumer");
            Directory.CreateDirectory(consumerDir);
            IsolatedConsumerPath = EmitAssembly(
                Path.Combine(consumerDir, "Consumer.dll"),
                "Consumer",
                ConsumerSource,
                [MetadataReference.CreateFromFile(missingDepPath)]);
            BrokenClosedAssemblyPath = EmitBrokenClosedAssembly(Path.Combine(consumerDir, "BrokenClosed.dll"), missingDepPath);

            // Remove the dependency so MLC cannot resolve any type from MissingDep.
            Directory.Delete(missingDepDir, recursive: true);
        }

        private static string EmitClosedShapesAssembly(string outputPath)
        {
            var assembly = new PersistedAssemblyBuilder(new AssemblyName("ClosedShapes"), typeof(object).Assembly);
            var module = assembly.DefineDynamicModule("ClosedShapes");

            var (attrCtor, derivedTypesProp) = DefineIsClosedTypeAttribute(module);

            var iface = module.DefineType("Fidelity.IClosedContract", TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
            var impl = module.DefineType("Fidelity.ClosedContractImpl", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class, typeof(object), [iface]);
            impl.DefineDefaultConstructor(MethodAttributes.Public);

            iface.SetCustomAttribute(new CustomAttributeBuilder(
                attrCtor,
                [],
                [derivedTypesProp],
                [new Type[] { impl, impl }]));

            iface.CreateType();
            impl.CreateType();
            assembly.Save(outputPath);
            return outputPath;
        }

        private static string EmitBrokenClosedAssembly(string outputPath, string missingDepPath)
        {
            var alc = new System.Runtime.Loader.AssemblyLoadContext("missing-dep-temp", isCollectible: true);
            try
            {
                using var stream = File.OpenRead(missingDepPath);
                var missingDep = alc.LoadFromStream(stream);
                var missingArg = missingDep.GetType("MissingDep.MissingArg")!;

                var assembly = new PersistedAssemblyBuilder(new AssemblyName("BrokenClosed"), typeof(object).Assembly);
                var module = assembly.DefineDynamicModule("BrokenClosed");

                var (attrCtor, derivedTypesProp) = DefineIsClosedTypeAttribute(module);

                var brokenClosed = module.DefineType("Consumer.BrokenClosedType", TypeAttributes.Public | TypeAttributes.Class, typeof(object));
                brokenClosed.DefineDefaultConstructor(MethodAttributes.Public);
                brokenClosed.SetCustomAttribute(new CustomAttributeBuilder(
                    attrCtor,
                    [],
                    [derivedTypesProp],
                    [new Type[] { missingArg }]));

                brokenClosed.CreateType();
                assembly.Save(outputPath);
                return outputPath;
            }
            finally
            {
                alc.Unload();
            }
        }

        private static (ConstructorInfo Ctor, PropertyInfo DerivedTypes) DefineIsClosedTypeAttribute(ModuleBuilder module, Assembly? coreLib = null)
        {
            coreLib ??= typeof(object).Assembly;
            var attributeBase = coreLib.GetType("System.Attribute")!;
            var typeArrayType = coreLib.GetType("System.Type")!.MakeArrayType();

            var attrType = module.DefineType(
                "System.Runtime.CompilerServices.IsClosedTypeAttribute",
                TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Class,
                attributeBase);
            var ctor = attrType.DefineDefaultConstructor(MethodAttributes.Public);
            var field = attrType.DefineField("_derivedTypes", typeArrayType, FieldAttributes.Private);
            var prop = attrType.DefineProperty("DerivedTypes", PropertyAttributes.None, typeArrayType, null);

            var getter = attrType.DefineMethod("get_DerivedTypes", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeArrayType, Type.EmptyTypes);
            var getIl = getter.GetILGenerator();
            getIl.Emit(OpCodes.Ldarg_0);
            getIl.Emit(OpCodes.Ldfld, field);
            getIl.Emit(OpCodes.Ret);

            var setter = attrType.DefineMethod("set_DerivedTypes", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, coreLib.GetType("System.Void")!, [typeArrayType]);
            var setIl = setter.GetILGenerator();
            setIl.Emit(OpCodes.Ldarg_0);
            setIl.Emit(OpCodes.Ldarg_1);
            setIl.Emit(OpCodes.Stfld, field);
            setIl.Emit(OpCodes.Ret);

            prop.SetGetMethod(getter);
            prop.SetSetMethod(setter);
            attrType.CreateType();
            return (ctor, prop);
        }

        public static string EmitInline(string assemblyName, string source)
        {
            var dir = Path.Combine(Shared.Root, assemblyName);
            Directory.CreateDirectory(dir);
            return EmitAssembly(Path.Combine(dir, $"{assemblyName}.dll"), assemblyName, source, []);
        }

        private static string EmitAssembly(string outputPath, string assemblyName, string source, MetadataReference[] extraRefs)
        {
            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
            var refs = PdbFixtures.PlatformReferences().Concat(extraRefs).ToArray();
            var compilation = CSharpCompilation.Create(
                assemblyName,
                [tree],
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

            var result = compilation.Emit(outputPath);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return outputPath;
        }

        private const string MainSource = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;

            namespace Fidelity
            {
                public interface ISampleContract
                {
                    void Work();
                    void VirtualWork();
                    int Code { get; set; }
                    event EventHandler? Changed;
                }

                public class PlainImpl : ISampleContract
                {
                    public void Work() { }
                    public virtual void VirtualWork() { }
                    public virtual void OpenWork() { }
                    public int Code { get; set; }
                    public virtual string Label { get; set; } = "";
                    public event EventHandler? Changed;
                    public virtual event EventHandler? Updated;
                }

                public class SealedDerived : PlainImpl
                {
                    public sealed override void VirtualWork() { }
                    public override void OpenWork() { }
                    public sealed override string Label { get; set; } = "";
                    public sealed override event EventHandler? Updated;
                }

                public enum SampleMode { Slow = 1, Fast = 2 }

                [Flags]
                public enum SampleFlags { None = 0, Read = 1, Write = 2, Execute = 4 }

                public class SignatureShapes
                {
                    public void ByRefParams(in int a, ref int b, out string c) { b = a; c = ""; }
                    public void ParamsSpan(params ReadOnlySpan<int> items) { }
                    public void ParamsList(params List<string> items) { }
                    public int PrivateGetPublicSet { private get; set; }
                    protected int PrivateGetProtectedSet { private get; set; }
                    public string InitOnly { get; init; } = "";
                    public void EnumDefaults(
                        SampleMode mode = SampleMode.Fast,
                        SampleMode? maybeMode = SampleMode.Slow,
                        SampleFlags flags = SampleFlags.Read | SampleFlags.Write,
                        SampleMode unmapped = (SampleMode)99) { }
                }

                public class GenericBox<T, U>
                {
                    public GenericBox(T first, U second) { }
                }

                public class OrdinalOrder
                {
                    public void alpha() { }
                    public void _Beta() { }
                    public void Alpha() { }
                }

                [AttributeUsage(AttributeTargets.Method | AttributeTargets.Parameter, AllowMultiple = true)]
                public class BaseCustomAttribute : Attribute { }

                public class DerivedCustomAttribute : BaseCustomAttribute { }

                public class AttrTarget
                {
                    public AttrTarget([DerivedCustom] int x) { }

                    [DerivedCustom]
                    public void Run() { }
                }

                public static class CallTarget
                {
                    public static void Ping() { }
                }

                internal class HiddenOuter
                {
                    public class PublicInsideInternal : ISampleContract
                    {
                        public void Work() => CallTarget.Ping();
                        public void VirtualWork() { }
                        public int Code { get; set; }
                        public event EventHandler? Changed;
                    }
                }

                public class HostWithNested
                {
                    public class VisibleNested { }
                    private class PrivateNested { }

                    public async Task<int> AsyncWork()
                    {
                        await Task.Yield();
                        return 1;
                    }
                }
            }
            """;

        private const string MissingDepSource = """
            using System;

            namespace MissingDep
            {
                [AttributeUsage(AttributeTargets.All)]
                public sealed class MissingAttribute : Attribute { }

                public class MissingBase { }
                public class MissingArg { }
                public delegate void MissingDelegate(object sender);
            }
            """;

        private const string ConsumerSource = """
            using System;
            using System.Collections.Generic;
            using MissingDep;

            namespace Consumer
            {
                [Missing]
                [Obsolete("keep")]
                public class BrokenAttributesType
                {
                    public MissingArg? BrokenField;
                    public event MissingDelegate? BrokenEvent;

                    [Missing]
                    [Obsolete("keep-method")]
                    public void CallWithBrokenAttr([Missing] params int[] values) { }

                    public List<MissingArg> ReturnsGenericOfMissing() => new();
                }

                public class BrokenDerivedType : MissingBase
                {
                    public void LocalMethod() { }
                }
            }
            """;
    }
}
