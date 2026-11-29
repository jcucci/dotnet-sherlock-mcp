using System.Text.Json;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ApiDiff;
using Sherlock.MCP.Runtime.Contracts.MemberAnalysis;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Contracts.Search;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Tests;

public class ExtensionBlockTests
{
    private const string Container = "Acme.Text.TextExtensions";

    private static readonly string AssemblyPath = ExtensionBlockFixtures.Emit();
    private static readonly IInspectionContextProvider Contexts = new SharedInspectionContextProvider(new RuntimeOptions());

    private static readonly ApiDiffResult Diff = new ApiDiffService(Contexts).Compare(
        ExtensionBlockFixtures.Emit(ExtensionBlockFixtures.Version1), null, ExtensionBlockFixtures.Emit(ExtensionBlockFixtures.Version2), null);

    private static readonly TypeMembersPage Members =
        new MemberAnalysisService(Contexts).GetMembersPage(AssemblyPath, Container, kinds: null, options: null, offset: 0, pageSize: 100);

    [Fact]
    public void TypeList_HidesSkeletonTypes()
    {
        var types = new TypeAnalysisService(Contexts).GetTypesFromAssembly(AssemblyPath);

        Assert.Equal(["Acme.Text.RefExtensions", Container], types.Select(t => t.FullName).Order(StringComparer.Ordinal));
        Assert.All(types, t => Assert.Empty(t.NestedTypes));
    }

    [Fact]
    public void Members_ListExtensionPropertiesAndIndexersAsProperties()
    {
        var properties = Members.Items.Where(m => m.Kind == MemberKind.Property).ToArray();

        Assert.Equal(["Blank", "FirstOrNone", "IsBlank", "Item"], properties.Select(p => p.Name).Order(StringComparer.Ordinal));
        var isBlank = Assert.Single(properties, p => p.Name == "IsBlank");
        Assert.Equal("string s", isBlank.Receiver);
        Assert.StartsWith("extension(string s) ", isBlank.Signature, StringComparison.Ordinal);
        Assert.True(Assert.Single(properties, p => p.Name == "Item").Property!.IsIndexer);
        Assert.True(Assert.Single(properties, p => p.Name == "Blank").Property!.IsStatic);
    }

    [Fact]
    public void Members_HideImplementationMethods() =>
        Assert.DoesNotContain(Members.Items, m => m.Name.StartsWith("get_", StringComparison.Ordinal));

    [Fact]
    public void Members_KeepClassicOverloadNextToBlockMember()
    {
        var shouts = Members.Items.Where(m => m.Name == "Shout").ToArray();

        Assert.Equal(2, shouts.Length);
        Assert.Contains(shouts, m => m.Receiver == null && m.Signature.Contains("Shout(int value)", StringComparison.Ordinal));
        Assert.Contains(shouts, m => m.Receiver == "string s");
    }

    [Fact]
    public void Members_GroupExtensionMembersAfterOrdinaryOnesByReceiver()
    {
        var methods = Members.Items.Where(m => m.Kind == MemberKind.Method).Select(m => (m.Receiver, m.Name)).ToArray();

        Assert.Equal(
            [(null, "Classic"), (null, "Shout"), ("string s", "Shout"), ("string", "Pair"), ("List<T> list", "AddTwice"), ("List<T> list", "Fold")],
            methods);
    }

    [Fact]
    public void Members_UseSourceTypeParameterNames()
    {
        var fold = Assert.Single(Members.Items, m => m.Name == "Fold");

        Assert.Equal("extension<T>(List<T> list) where T : class public TResult Fold<TResult>(TResult seed, Func<TResult, T, TResult> step)", fold.Signature);
        Assert.Equal("T", Assert.Single(Members.Items, m => m.Name == "FirstOrNone").Property!.TypeName.TrimEnd('?'));
        Assert.DoesNotContain(Members.Items, m => m.Signature.Contains('$'));
    }

    [Fact]
    public void Members_FullProjection_CarriesReceiverAndBodyKind()
    {
        var result = MemberAnalysisTools.GetTypeMembers(
            new MemberAnalysisService(Contexts), Contexts, TestMiddleware.Fresh, new RuntimeOptions(), TestHandles.Registry,
            Container, assemblyPath: AssemblyPath, nameContains: "AddTwice", projection: "full", noCache: true);
        var member = Assert.Single(JsonElement.Parse(result.Text()).GetProperty("data").GetProperty("members").EnumerateArray());

        Assert.Equal("List<T> list", member.GetProperty("receiver").GetString());
        Assert.True(member.GetProperty("isExtensionMethod").GetBoolean());
    }

    [Fact]
    public void Search_ReportsEachExtensionMemberOnce()
    {
        var hits = Search("Blank");

        Assert.Equal([("property", "Blank"), ("property", "IsBlank")], hits.Select(h => (h.MemberKind, h.Name)).Order());
        Assert.All(hits, h => Assert.Equal(Container, h.DeclaringType));
        Assert.Equal("extension(string s) bool IsBlank", Assert.Single(hits, h => h.Name == "IsBlank").Signature);
    }

    [Fact]
    public void Search_KeepsClassicOverload() =>
        Assert.Equal(2, Search("Shout").Length);

    [Fact]
    public void ExtensionLookup_IncludesPropertiesIndexersAndStaticMembers()
    {
        var hits = new ReverseLookupService(Contexts).FindExtensionMethodsFor([AssemblyPath], "System.String", new ReverseLookupOptions());

        Assert.Equal(
            [("Blank", "property"), ("Classic", "method"), ("IsBlank", "property"), ("Item", "property"), ("Pair", "method"), ("Shout", "method")],
            hits.Select(h => (h.MethodName, h.MemberKind)).Order());
        Assert.Equal("extension(string s) char this[int index, bool fromEnd]", Assert.Single(hits, h => h.MethodName == "Item").Signature);
    }

    [Fact]
    public void ExtensionLookup_MatchesGenericReceivers()
    {
        var hits = new ReverseLookupService(Contexts).FindExtensionMethodsFor([AssemblyPath], "List<>", new ReverseLookupOptions());

        Assert.Equal(["AddTwice", "FirstOrNone", "Fold"], hits.Select(h => h.MethodName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ApiDiff_ClassicMethodMovedIntoBlock_IsNotAChange() =>
        Assert.DoesNotContain(Diff.Changes, c => c.MemberName == "Count");

    [Fact]
    public void ApiDiff_ExtensionPropertyRemoved_IsBreaking()
    {
        var change = Assert.Single(Diff.Changes, c => c.MemberName == "IsBlank");

        Assert.Equal(ApiChangeKind.Removed, change.Change);
        Assert.Equal("property", change.MemberKind);
        Assert.True(change.Breaking);
        Assert.Equal("extension(string s) public bool IsBlank { get; }", change.LeftSignature);
    }

    [Fact]
    public void ApiDiff_ExtensionPropertyTypeChanged_IsBreaking()
    {
        var change = Assert.Single(Diff.Changes, c => c.MemberName == "Width");

        Assert.Equal(ApiChangeKind.Changed, change.Change);
        Assert.Contains(change.Reasons, r => r.Description == "property type changed from int to long" && r.Breaking);
    }

    [Fact]
    public void ApiDiff_ExtensionPropertyAdded_IsNotBreaking() =>
        Assert.False(Assert.Single(Diff.Changes, c => c.MemberName == "IsEmpty").Breaking);

    [Fact]
    public void ApiDiff_NeverReportsAccessorImplementations() =>
        Assert.DoesNotContain(Diff.Changes, c => c.MemberName?.StartsWith("get_", StringComparison.Ordinal) == true);

    [Fact]
    public void Search_AndExtensionLookup_AgreeOnIndexerKind() =>
        Assert.Equal("property", Assert.Single(Search("Item")).MemberKind);

    [Fact]
    public void Members_FullProjection_DropsExtensionMarkerAttribute()
    {
        var isBlank = Assert.Single(Members.Items, m => m.Name == "IsBlank").Property!;

        Assert.Contains(isBlank.CustomAttributes, a => a.AttributeType == "System.ObsoleteAttribute");
        Assert.DoesNotContain(isBlank.CustomAttributes, a => a.AttributeType.EndsWith("ExtensionMarkerAttribute", StringComparison.Ordinal));
    }

    [Fact]
    public void Members_IncludeInstanceFalse_KeepsStaticBlockMembersOnly()
    {
        var page = new MemberAnalysisService(Contexts).GetMembersPage(
            AssemblyPath, Container, kinds: null, options: new MemberFilterOptions { IncludeInstance = false }, offset: 0, pageSize: 100);

        Assert.Equal(["Blank", "Classic", "Pair", "Shout"], page.Items.Select(m => m.Name).Order(StringComparer.Ordinal));
        Assert.Null(Assert.Single(page.Items, m => m.Name == "Shout").Receiver);
    }

    [Fact]
    public void Members_InheritedMembersAreNotMistakenForExtensionMembers()
    {
        var page = new MemberAnalysisService(Contexts).GetMembersPage(
            AssemblyPath, Container, kinds: null, options: new MemberFilterOptions { IncludeDeclaredOnly = false }, offset: 0, pageSize: 100);

        var toString = Assert.Single(page.Items, m => m.Name == "ToString");
        Assert.Null(toString.Receiver);
        Assert.Equal(Members.Items.Count(m => m.Receiver != null), page.Items.Count(m => m.Receiver != null));
    }

    [Fact]
    public void MemberAttributes_FindExtensionProperty()
    {
        var result = MemberAnalysisTools.GetMemberAttributes(
            Contexts, TestMiddleware.Fresh, TestHandles.Registry, Container, "property", "IsBlank", assemblyPath: AssemblyPath, noCache: true);
        var attributes = JsonElement.Parse(result).GetProperty("data").GetProperty("attributes").EnumerateArray()
            .Select(a => a.GetProperty("AttributeType").GetString()!).ToArray();

        Assert.Equal(["System.ObsoleteAttribute"], attributes);
    }

    [Fact]
    public void XmlDocs_FindExtensionProperty()
    {
        var result = XmlDocTools.GetXmlDocsForMember(
            new XmlDocService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry, Container, "IsBlank", assemblyPath: AssemblyPath, noCache: true);
        var data = JsonElement.Parse(result).GetProperty("data");

        Assert.Equal("IsBlank", data.GetProperty("member").GetString());
        Assert.Contains("empty or whitespace", data.GetProperty("docs").GetProperty("Summary").GetString());
    }

    [Fact]
    public void AnalyzeAssembly_HidesSkeletonTypes()
    {
        var result = ReflectionTools.AnalyzeAssembly(Contexts, TestMiddleware.Fresh, new RuntimeOptions(), TestHandles.Registry, assemblyPath: AssemblyPath, noCache: true);

        Assert.DoesNotContain("<G>$", result, StringComparison.Ordinal);
        Assert.DoesNotContain("<M>$", result, StringComparison.Ordinal);
    }

    [Fact]
    public void ApiDiff_ReceiverConstraintAdded_IsBreaking()
    {
        var change = Assert.Single(Diff.Changes, c => c.MemberName == "Size");

        Assert.Contains(change.Reasons, r => r.Description == "extension receiver constraint added: T : class" && r.Breaking);
        Assert.Equal("extension<T>(List<T> list) where T : class public int Size { get; }", change.RightSignature);
    }

    [Fact]
    public void Members_FormatByRefReceiversAsDeclared()
    {
        var members = new MemberAnalysisService(Contexts).GetMembersPage(AssemblyPath, "Acme.Text.RefExtensions", kinds: null, options: null, offset: 0, pageSize: 10).Items;

        Assert.Equal("extension(ref int value) public void Bump()", Assert.Single(members, m => m.Name == "Bump").Signature);
        Assert.Equal("in DateTime when", Assert.Single(members, m => m.Name == "Decade").Receiver);
    }

    [Fact]
    public void ExtensionLookup_ByRefReceiver_ReportsElementType()
    {
        var hit = Assert.Single(new ReverseLookupService(Contexts).FindExtensionMethodsFor([AssemblyPath], "System.Int32", new ReverseLookupOptions()), h => h.MethodName == "Bump");

        Assert.Equal("int", hit.ExtendedTypeFriendlyName);
    }

    [Fact]
    public void MemberAttributes_FindAttributesOnExtensionBlockMethods()
    {
        var result = MemberAnalysisTools.GetMemberAttributes(
            Contexts, TestMiddleware.Fresh, TestHandles.Registry, Container, "method", "Pair", assemblyPath: AssemblyPath, noCache: true);
        var attributes = JsonElement.Parse(result).GetProperty("data").GetProperty("attributes").EnumerateArray()
            .Select(a => a.GetProperty("AttributeType").GetString()!).ToArray();

        Assert.Equal(["System.ObsoleteAttribute"], attributes);
    }

    [Fact]
    public void ApiDiff_ConstrainedClassicMethodMovedIntoConstrainedBlock_IsNotAChange() =>
        Assert.DoesNotContain(Diff.Changes, c => c.MemberName == "Total");

    [Fact]
    public void ApiDiff_GenericMethodConstraintAdded_IsBreaking()
    {
        var change = Assert.Single(Diff.Changes, c => c.MemberName == "Pick");

        Assert.Contains(change.Reasons, r => r.Description == "generic constraint added: T : struct" && r.Breaking);
    }

    private static MemberSearchHit[] Search(string name) =>
        new SearchService(Contexts).SearchMembers(AssemblyPath, name, new SearchOptions(), offset: 0, pageSize: 50).Items.ToArray();
}
