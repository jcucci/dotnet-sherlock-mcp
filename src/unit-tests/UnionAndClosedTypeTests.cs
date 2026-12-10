using System.Text.Json;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ApiDiff;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Tests;

public class UnionAndClosedTypeTests
{
    private static readonly string AssemblyPath = CSharp15Fixtures.Emit();
    private static readonly IInspectionContextProvider Contexts = new SharedInspectionContextProvider(new RuntimeOptions());
    private static readonly TypeAnalysisService TypeAnalysis = new(Contexts);

    private static readonly ApiDiffResult Diff = new ApiDiffService(Contexts).Compare(
        CSharp15Fixtures.Emit(CSharp15Fixtures.Version1), null, CSharp15Fixtures.Emit(CSharp15Fixtures.Version2), null);

    [Fact]
    public void TypeInfo_ReportsUnionCases()
    {
        var info = TypeAnalysis.GetTypeInfo(AssemblyPath, "Acme.Shapes.Shape")!;

        Assert.Equal(["Acme.Shapes.Circle", "Acme.Shapes.Square"], info.UnionCases!);
        Assert.Null(info.ClosedDerivedTypes);
    }

    [Fact]
    public void TypeInfo_ReportsClosedDerivedTypes()
    {
        var info = TypeAnalysis.GetTypeInfo(AssemblyPath, "Acme.Shapes.Animal")!;

        Assert.Equal(["Acme.Shapes.Dog", "Acme.Shapes.Cat"], info.ClosedDerivedTypes!);
        Assert.Null(info.UnionCases);
    }

    [Fact]
    public void TypeInfo_OmitsShapesForOrdinaryTypes()
    {
        var info = TypeAnalysis.GetTypeInfo(AssemblyPath, "Acme.Shapes.Dog")!;

        Assert.Null(info.UnionCases);
        Assert.Null(info.ClosedDerivedTypes);
    }

    [Fact]
    public void TypeList_Summary_FlagsOnlyUnionsAndClosedTypes()
    {
        var result = TypeAnalysisTools.GetTypesFromAssembly(TypeAnalysis, TestMiddleware.Fresh, new RuntimeOptions(), TestHandles.Registry, assemblyPath: AssemblyPath, noCache: true);
        var types = JsonElement.Parse(result.Text()).GetProperty("data").GetProperty("types").EnumerateArray()
            .ToDictionary(t => t.GetProperty("fullName").GetString()!);

        Assert.True(types["Acme.Shapes.Shape"].GetProperty("isUnion").GetBoolean());
        Assert.True(types["Acme.Shapes.Animal"].GetProperty("isClosed").GetBoolean());
        Assert.False(types["Acme.Shapes.Dog"].TryGetProperty("isUnion", out _));
        Assert.False(types["Acme.Shapes.Dog"].TryGetProperty("isClosed", out _));
    }

    [Fact]
    public void TypeList_HidesPolyfilledCompilerTypes() =>
        Assert.DoesNotContain(TypeAnalysis.GetTypesFromAssembly(AssemblyPath), t => t.Namespace == "System.Runtime.CompilerServices");

    [Fact]
    public void Hierarchy_FillsDerivedTypesOfClosedTypeWithoutScope()
    {
        var result = TypeAnalysisTools.GetTypeHierarchy(
            TypeAnalysis, Contexts, new ReverseLookupService(Contexts), TestMiddleware.Fresh, TestHandles.Registry,
            typeName: "Acme.Shapes.Animal", assemblyPath: AssemblyPath, noCache: true).Text();
        var data = JsonElement.Parse(result).GetProperty("data");
        var derived = data.GetProperty("derivedTypes").EnumerateArray().ToArray();

        Assert.Equal(["Acme.Shapes.Dog", "Acme.Shapes.Cat"], derived.Select(d => d.GetProperty("typeFullName").GetString()));
        Assert.All(derived, d => Assert.Equal(AssemblyPath, d.GetProperty("assemblyPath").GetString()));
        Assert.Contains("not sealed", data.GetProperty("note").GetString());
    }

    [Fact]
    public void Hierarchy_WithScope_StillScansForDescendants()
    {
        var result = TypeAnalysisTools.GetTypeHierarchy(
            TypeAnalysis, Contexts, new ReverseLookupService(Contexts), TestMiddleware.Fresh, TestHandles.Registry,
            typeName: "Acme.Shapes.Animal", assemblyPath: AssemblyPath, additionalAssemblies: [AssemblyPath], noCache: true).Text();
        var data = JsonElement.Parse(result).GetProperty("data");

        Assert.Contains(data.GetProperty("derivedTypes").EnumerateArray(), d => d.GetProperty("typeFullName").GetString() == "Acme.Shapes.Lion");
        Assert.Equal(JsonValueKind.Null, data.GetProperty("note").ValueKind);
    }

    [Fact]
    public void Hierarchy_OrdinaryTypeKeepsNullDerivedTypes()
    {
        var hierarchy = TypeAnalysis.GetTypeHierarchy(AssemblyPath, "Acme.Shapes.Cat")!;

        Assert.Null(hierarchy.DerivedTypes);
        Assert.Null(hierarchy.Note);
    }

    [Fact]
    public void References_FindUnionConstructorParameters()
    {
        var result = new ReverseLookupService(Contexts).FindReferences([AssemblyPath], "Acme.Shapes.Circle", new ReverseLookupOptions());

        var hit = Assert.Single(result.Hits, h => h.DeclaringTypeFullName == "Acme.Shapes.Shape");
        Assert.Equal("constructor", hit.MemberKind);
        Assert.Equal(".ctor", hit.MemberName);
        Assert.Equal("parameter", hit.ReferenceKind);
    }

    [Fact]
    public void ApiDiff_UnionCaseAdded_IsBreaking() =>
        AssertReason(TypeChange("Acme.Shapes.Shape"), "union case Acme.Shapes.Triangle added", breaking: true);

    [Fact]
    public void ApiDiff_UnionCaseRemoved_IsBreaking() =>
        AssertReason(TypeChange("Acme.Shapes.Pet"), "union case Acme.Shapes.Triangle removed", breaking: true);

    [Fact]
    public void ApiDiff_UnionSignatureListsCases() =>
        Assert.Equal("public union Acme.Shapes.Shape(Acme.Shapes.Circle, Acme.Shapes.Square, Acme.Shapes.Triangle)", TypeChange("Acme.Shapes.Shape").RightSignature);

    [Fact]
    public void ApiDiff_DerivedTypeAddedToClosedType_IsBreaking() =>
        AssertReason(TypeChange("Acme.Shapes.Animal"), "derived type Acme.Shapes.Cat added to the closed hierarchy", breaking: true);

    [Fact]
    public void ApiDiff_BecameClosed_ReplacesAbstractAndConstructorChanges()
    {
        var change = TypeChange("Acme.Shapes.Vehicle");

        Assert.Equal("public closed class Acme.Shapes.Vehicle", change.RightSignature);
        var reason = Assert.Single(change.Reasons);
        Assert.StartsWith("became closed", reason.Description, StringComparison.Ordinal);
        Assert.True(reason.Breaking);
        Assert.DoesNotContain(Diff.Changes, c => c.Scope == ApiChangeScope.Member && c.TypeName == "Acme.Shapes.Vehicle");
    }

    [Fact]
    public void ApiDiff_NoLongerClosed_IsBreaking()
    {
        var change = TypeChange("Acme.Shapes.Token");

        var reason = Assert.Single(change.Reasons);
        Assert.StartsWith("no longer closed", reason.Description, StringComparison.Ordinal);
        Assert.True(change.Breaking);
    }

    [Fact]
    public void ApiDiff_ClosedTypeWithOpenDescendant_KeepsProtectedApi()
    {
        var removed = MemberChange("Acme.Shapes.Layer", "Paint");

        Assert.Equal(ApiChangeKind.Removed, removed.Change);
        Assert.True(removed.Breaking);
        var nested = TypeChange("Acme.Shapes.Layer+Brush");
        Assert.Equal(ApiChangeKind.Removed, nested.Change);
    }

    [Fact]
    public void ApiDiff_BecameClosedWithOpenDescendant_StillReportsProtectedRemovals()
    {
        AssertReason(TypeChange("Acme.Shapes.Mount"), "became closed", breaking: true);
        Assert.True(MemberChange("Acme.Shapes.Mount", "Saddle").Breaking);
        Assert.DoesNotContain(Diff.Changes, c => c.TypeName == "Acme.Shapes.Mount" && c.MemberKind == "constructor");
    }

    [Theory]
    [InlineData("Option")]
    [InlineData("Expr")]
    public void ApiDiff_GenericParameterRename_IsNotAShapeChange(string type) =>
        Assert.DoesNotContain(Diff.Changes, c => c.TypeName.StartsWith($"Acme.Shapes.{type}<", StringComparison.Ordinal) && c.Scope == ApiChangeScope.Type);

    [Fact]
    public void Hierarchy_TypeOverloadReportsRegisteredAssemblyPath()
    {
        using var lease = Contexts.Acquire(AssemblyPath);
        var type = lease.Context.Assembly.GetType("Acme.Shapes.Animal")!;

        var hierarchy = TypeAnalysis.GetTypeHierarchy(type);

        Assert.All(hierarchy.DerivedTypes!, d => Assert.Equal(AssemblyPath, d.AssemblyPath));
    }

    private static ApiChange MemberChange(string type, string member) =>
        Assert.Single(Diff.Changes, c => c.Scope == ApiChangeScope.Member && c.TypeName == type && c.MemberName == member);

    private static ApiChange TypeChange(string type) =>
        Assert.Single(Diff.Changes, c => c.Scope == ApiChangeScope.Type && c.TypeName == type);

    private static void AssertReason(ApiChange change, string fragment, bool breaking) =>
        Assert.Contains(change.Reasons, r => r.Description.Contains(fragment, StringComparison.Ordinal) && r.Breaking == breaking);
}
