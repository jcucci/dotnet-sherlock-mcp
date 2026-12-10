using System.Text.Json;
using Microsoft.CodeAnalysis;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ApiDiff;
using Sherlock.MCP.Runtime.Contracts.MemberAnalysis;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Contracts.Search;
using Sherlock.MCP.Runtime.Decompilation;
using Sherlock.MCP.Runtime.ExtensionMembers;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.SourceLink;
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
            .Select(a => a.GetProperty("attributeType").GetString()!).ToArray();

        Assert.Equal(["System.ObsoleteAttribute"], attributes);
    }

    [Fact]
    public void XmlDocs_FindExtensionProperty()
    {
        var result = XmlDocTools.GetXmlDocsForMember(
            new XmlDocService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry, Container, "IsBlank", assemblyPath: AssemblyPath, noCache: true).Text();
        var data = JsonElement.Parse(result).GetProperty("data");

        Assert.Equal("IsBlank", data.GetProperty("member").GetString());
        Assert.Contains("empty or whitespace", data.GetProperty("docs").GetProperty("summary").GetString());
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
            .Select(a => a.GetProperty("attributeType").GetString()!).ToArray();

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

    [Fact]
    public void FindReferences_CoversExtensionBlockReceiversPropertiesIndexersAndStaticMembers()
    {
        var service = new ReverseLookupService(Contexts);

        var stringRefs = service.FindReferences([AssemblyPath], "string", new ReverseLookupOptions()).Hits;
        Assert.Contains(stringRefs, h => h.MemberKind == "property" && h.MemberName == "IsBlank" && h.ReferenceKind == "extensionReceiver");
        Assert.Contains(stringRefs, h => h.MemberKind == "property" && h.MemberName == "Blank" && h.ReferenceKind == "extensionReceiver");
        Assert.Contains(stringRefs, h => h.MemberKind == "property" && h.MemberName == "Blank" && h.ReferenceKind == "property");
        Assert.Contains(stringRefs, h => h.MemberKind == "property" && h.MemberName == "Item" && h.ReferenceKind == "extensionReceiver");
        Assert.Contains(stringRefs, h => h.MemberKind == "method" && h.MemberName == "Pair" && h.ReferenceKind == "extensionReceiver");
        Assert.Contains(stringRefs, h => h.MemberKind == "method" && h.MemberName == "Shout" && h.ReferenceKind == "return" && h.Signature.StartsWith("extension(string s)", StringComparison.Ordinal));
        Assert.DoesNotContain(stringRefs, h => h.MemberName == "Shout" && h.Signature == "string Shout(string s)");

        var listRefs = service.FindReferences([AssemblyPath], "List<>", new ReverseLookupOptions()).Hits;
        Assert.Equal(["AddTwice", "FirstOrNone", "Fold"], listRefs.Where(h => h.ReferenceKind == "extensionReceiver").Select(h => h.MemberName).Order(StringComparer.Ordinal));

        var boolRefs = service.FindReferences([AssemblyPath], "bool", new ReverseLookupOptions()).Hits;
        Assert.Contains(boolRefs, h => h.MemberKind == "property" && h.MemberName == "IsBlank" && h.ReferenceKind == "property");
        Assert.Contains(boolRefs, h => h.MemberKind == "property" && h.MemberName == "Item" && h.ReferenceKind == "parameter");

        var dateRefs = service.FindReferences([AssemblyPath], "DateTime", new ReverseLookupOptions()).Hits;
        Assert.Contains(dateRefs, h => h.DeclaringTypeFullName == "Acme.Text.RefExtensions" && h.MemberKind == "property" && h.MemberName == "Decade" && h.ReferenceKind == "extensionReceiver");

        var obsoleteRefs = service.FindReferences([AssemblyPath], "ObsoleteAttribute", new ReverseLookupOptions()).Hits;
        Assert.Contains(obsoleteRefs, h => h.MemberKind == "property" && h.MemberName == "IsBlank" && h.ReferenceKind == "attribute");
        Assert.Contains(obsoleteRefs, h => h.MemberKind == "method" && h.MemberName == "Pair" && h.ReferenceKind == "attribute");
    }

    [Fact]
    public void FindMethodsReturning_CoversExtensionBlocksWithoutDuplicatingImplementations()
    {
        var hits = new ReverseLookupService(Contexts).FindMethodsReturning([AssemblyPath], "string", new ReverseLookupOptions());

        var shout = Assert.Single(hits, h => h.MethodName == "Shout");
        Assert.Equal("extension(string s) string Shout()", shout.Signature);
        Assert.False(shout.IsStatic);

        var pair = Assert.Single(hits, h => h.MethodName == "Pair");
        Assert.Equal("extension(string) string Pair(string a, string b)", pair.Signature);
        Assert.True(pair.IsStatic);
    }

    [Fact]
    public void FindReferences_CoversExtensionBlockReceiverAndMethodGenericConstraints()
    {
        var constrainedAssembly = ExtensionBlockFixtures.Emit("""
            using System.Collections.Generic;

            namespace Acme.Constraints
            {
                public interface IMarker { }
                public interface IExtra { }

                public static class ConstrainedExtensions
                {
                    extension<T>(List<T> items) where T : IMarker
                    {
                        public int CountMarked => items.Count;
                        public void Combine<TExtra>(TExtra extra) where TExtra : IExtra { }
                    }
                }
            }
            """);

        var service = new ReverseLookupService(Contexts);

        var markerRefs = service.FindReferences([constrainedAssembly], "IMarker", new ReverseLookupOptions()).Hits;
        var countMarkedConstraint = Assert.Single(markerRefs, h => h.MemberKind == "property" && h.MemberName == "CountMarked" && h.ReferenceKind == "genericConstraint");
        Assert.Equal("extension<T>(List<T> items) where T : IMarker int CountMarked", countMarkedConstraint.Signature);
        Assert.Contains(markerRefs, h => h.MemberKind == "method" && h.MemberName == "Combine" && h.ReferenceKind == "genericConstraint");

        var extraRefs = service.FindReferences([constrainedAssembly], "IExtra", new ReverseLookupOptions()).Hits;
        var combineConstraint = Assert.Single(extraRefs, h => h.MemberKind == "method" && h.MemberName == "Combine" && h.ReferenceKind == "genericConstraint");
        Assert.Contains(" where TExtra : IExtra", combineConstraint.Signature, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtensionOperators_AndRegularOperators_AppearInMembersSearchAndReverseLookup()
    {
        var opAssembly = ExtensionBlockFixtures.Emit("""
            namespace Acme.Ops
            {
                public class Box<T>
                {
                    public T Value { get; set; }
                    public Box(T value) => Value = value;
                }

                public readonly struct Money
                {
                    public int Cents { get; }
                    public Money(int cents) => Cents = cents;

                    public static implicit operator int(Money m) => m.Cents;
                    public static explicit operator Money(int cents) => new(cents);
                    public static Money operator +(Money left, Money right) => new(left.Cents + right.Cents);
                }

                public static class BoxExtensions
                {
                    extension<T>(Box<T>)
                    {
                        public static Box<T> operator +(Box<T> left, Box<T> right) => left;
                        public static Box<T> operator -(Box<T> value) => value;
                    }

                    extension(Box<int> box)
                    {
                        public void operator +=(int delta) => box.Value += delta;
                    }
                }
            }
            """);

        var members = new MemberAnalysisService(Contexts)
            .GetMembersPage(opAssembly, "Acme.Ops.BoxExtensions", kinds: null, options: null, offset: 0, pageSize: 50)
            .Items;

        var methods = members.Where(m => m.Kind == MemberKind.Method).ToArray();
        Assert.Equal(["op_Addition", "op_AdditionAssignment", "op_UnaryNegation"], methods.Select(m => m.Name).Order(StringComparer.Ordinal));
        Assert.All(methods, m =>
        {
            Assert.NotNull(m.Receiver);
            Assert.True(m.Method!.IsOperator);
            Assert.DoesNotContain("$T", m.Signature, StringComparison.Ordinal);
        });
        Assert.Equal(
            "extension<T>(Box<T>) public static Box<T> op_Addition(Box<T> left, Box<T> right)",
            Assert.Single(methods, m => m.Name == "op_Addition").Signature);
        Assert.Equal(
            "extension(Box<int> box) public void op_AdditionAssignment(int delta)",
            Assert.Single(methods, m => m.Name == "op_AdditionAssignment").Signature);

        var search = new SearchService(Contexts);
        var opHits = search.SearchMembers(opAssembly, "op_", new SearchOptions(), offset: 0, pageSize: 50).Items;
        Assert.Contains(opHits, h => h.DeclaringType == "Acme.Ops.BoxExtensions" && h.Name == "op_Addition" && h.Signature.StartsWith("extension<T>(Box<T>)", StringComparison.Ordinal));
        Assert.Single(opHits, h => h.DeclaringType == "Acme.Ops.BoxExtensions" && h.Name == "op_Addition");
        Assert.Contains(opHits, h => h.DeclaringType == "Acme.Ops.BoxExtensions" && h.Name == "op_AdditionAssignment");
        Assert.Contains(opHits, h => h.DeclaringType == "Acme.Ops.Money" && h.Name == "op_Implicit");
        Assert.Contains(opHits, h => h.DeclaringType == "Acme.Ops.Money" && h.Name == "op_Explicit");
        Assert.Contains(opHits, h => h.DeclaringType == "Acme.Ops.Money" && h.Name == "op_Addition");

        var reverse = new ReverseLookupService(Contexts);
        var boxExtensions = reverse.FindExtensionMethodsFor([opAssembly], "Box<>", new ReverseLookupOptions());
        Assert.Contains(boxExtensions, h => h.MethodName == "op_Addition");
        Assert.Contains(boxExtensions, h => h.MethodName == "op_UnaryNegation");
        Assert.Contains(boxExtensions, h => h.MethodName == "op_AdditionAssignment");

        var moneyReturning = reverse.FindMethodsReturning([opAssembly], "Money", new ReverseLookupOptions());
        Assert.Contains(moneyReturning, h => h.DeclaringTypeFullName == "Acme.Ops.Money" && h.MethodName == "op_Explicit");
        Assert.Contains(moneyReturning, h => h.DeclaringTypeFullName == "Acme.Ops.Money" && h.MethodName == "op_Addition");

        var boxReturning = reverse.FindMethodsReturning([opAssembly], "Box<>", new ReverseLookupOptions());
        Assert.Single(boxReturning, h => h.MethodName == "op_Addition");
        Assert.StartsWith("extension<T>(Box<T>)", Assert.Single(boxReturning, h => h.MethodName == "op_Addition").Signature, StringComparison.Ordinal);

        var moneyRefs = reverse.FindReferences([opAssembly], "Money", new ReverseLookupOptions()).Hits;
        Assert.Contains(moneyRefs, h => h.MemberName == "op_Implicit" && h.ReferenceKind == "parameter");
        Assert.Contains(moneyRefs, h => h.MemberName == "op_Explicit" && h.ReferenceKind == "return");
        Assert.Contains(moneyRefs, h => h.MemberName == "op_Addition" && h.ReferenceKind == "return");
    }

    [Fact]
    public void Normalization_PreservesLiteralsAndIdentifiersWhileRewritingTypeParameters()
    {
        var litAssembly = ExtensionBlockFixtures.Emit("""
            using System.Collections.Generic;

            namespace Acme.Literals
            {
                public static class LiteralExtensions
                {
                    extension<T>(List<T> items)
                    {
                        public T Format(T value, string format = "$T0", char quote = '"', T? fallback = default) => value;
                    }
                }
            }
            """);

        var page = new MemberAnalysisService(Contexts)
            .GetMembersPage(litAssembly, "Acme.Literals.LiteralExtensions", kinds: null, options: null, offset: 0, pageSize: 50);
        var format = Assert.Single(page.Items, m => m.Name == "Format");

        Assert.Equal("T", format.Method!.ReturnTypeName);
        Assert.Contains("string format = \"$T0\"", format.Signature, StringComparison.Ordinal);
        Assert.Contains("char quote = '\"'", format.Signature, StringComparison.Ordinal);
        Assert.Contains("T fallback = null", format.Signature, StringComparison.Ordinal);
        Assert.StartsWith("extension<T>(List<T> items) public T Format(T value,", format.Signature, StringComparison.Ordinal);

        using var lease = Contexts.Acquire(litAssembly);
        var containerType = lease.Assembly.GetType("Acme.Literals.LiteralExtensions")!;
        var extMember = Assert.Single(ExtensionMemberReader.Read(containerType).Members);

        Assert.Equal("string format = \"$T0\", T value", extMember.Normalize("string format = \"$T0\", $T0 value"));
        Assert.Equal("string escaped = \"\\\\\", T value", extMember.Normalize("string escaped = \"\\\\\", $T0 value"));
        Assert.Equal("string quoted = \"\\\"$T0\\\"\", T value", extMember.Normalize("string quoted = \"\\\"$T0\\\"\", $T0 value"));
        Assert.Equal("char q = '\"', T value", extMember.Normalize("char q = '\"', $T0 value"));
        Assert.Equal("void M(Foo$T0 a, $T0Bar b, $T0_1 c, $$T0 d, Ns.$T0 e, T f)", extMember.Normalize("void M(Foo$T0 a, $T0Bar b, $T0_1 c, $$T0 d, Ns.$T0 e, $T0 f)"));
        Assert.Equal("$T99", extMember.Normalize("$T99"));
    }

    [Fact]
    public void ExtensionReceiver_FormatsUnmanagedAndAllowsRefStructConstraints()
    {
        var constrainedAssembly = ExtensionBlockFixtures.Emit("""
            using System;

            namespace Acme.SpecialConstraints
            {
                public static class SpecialConstraintExtensions
                {
                    extension<T>(Span<T> span) where T : unmanaged
                    {
                        public int ByteCount => span.Length;
                    }

                    extension<T>(T value) where T : allows ref struct
                    {
                        public bool IsPresent => true;
                    }
                }
            }
            """);

        var items = new MemberAnalysisService(Contexts)
            .GetMembersPage(constrainedAssembly, "Acme.SpecialConstraints.SpecialConstraintExtensions", kinds: null, options: null, offset: 0, pageSize: 50)
            .Items;

        var byteCount = Assert.Single(items, m => m.Name == "ByteCount");
        Assert.StartsWith("extension<T>(Span<T> span) where T : unmanaged ", byteCount.Signature, StringComparison.Ordinal);

        var isPresent = Assert.Single(items, m => m.Name == "IsPresent");
        Assert.StartsWith("extension<T>(T value) where T : allows ref struct ", isPresent.Signature, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtensionMemberReader_UnresolvableSiblingOverload_DoesNotAbortHealthyExtensionBlocks()
    {
        var depDir = TestHandles.NewStateDirectory();
        var depPath = ExtensionBlockFixtures.Emit("""
            namespace MissingDep
            {
                public class Ghost { }
            }
            """, directory: depDir, assemblyName: "MissingDep");

        var mainDir = TestHandles.NewStateDirectory();
        var mainPath = ExtensionBlockFixtures.Emit("""
            using System.Collections.Generic;
            using MissingDep;

            namespace Acme.BrokenSibling
            {
                public static class MixedExtensions
                {
                    public static Ghost Unrelated(Ghost g) => g;
                    public static Ghost Shout(Ghost g) => g;
                    public static Ghost Map<T>(Ghost g, T item) => g;

                    extension(string s)
                    {
                        public string Shout() => s.ToUpperInvariant();
                        public bool IsBlank => string.IsNullOrWhiteSpace(s);
                    }

                    extension<T>(List<T> list)
                    {
                        public int Map(T item) => list.Count;
                    }
                }
            }
            """, directory: mainDir, extraReferences: [MetadataReference.CreateFromFile(depPath)], assemblyName: "BrokenSibling");

        File.Delete(depPath);

        using var lease = Contexts.Acquire(mainPath);
        var containerType = lease.Assembly.GetType("Acme.BrokenSibling.MixedExtensions")!;
        var set = ExtensionMemberReader.Read(containerType);

        Assert.Equal(["IsBlank", "Map", "Shout"], set.Members.Select(m => m.Skeleton.Name).Order(StringComparer.Ordinal));
        Assert.All(set.Members, m => Assert.Single(m.Implementations));

        var items = new MemberAnalysisService(Contexts)
            .GetMembersPage(mainPath, "Acme.BrokenSibling.MixedExtensions", kinds: null, options: null, offset: 0, pageSize: 50)
            .Items;
        Assert.Contains(items, m => m.Name == "IsBlank" && m.Receiver == "string s");
        Assert.Contains(items, m => m.Name == "Shout" && m.Receiver == "string s");
        Assert.Contains(items, m => m.Name == "Map" && m.Receiver == "List<T> list");
    }

    [Fact]
    public async Task DecompileMember_And_GetMemberSource_SupportExtensionPropertiesAndIndexers()
    {
        var decompiledProp = DecompilationTools.DecompileMember(
            new DecompilerService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: Container, memberName: "IsBlank", assemblyPath: AssemblyPath, noCache: true).Text();
        var propData = JsonElement.Parse(decompiledProp).GetProperty("data");
        Assert.Contains("IsNullOrWhiteSpace", propData.GetProperty("source").GetString(), StringComparison.Ordinal);

        var decompiledIndexer = DecompilationTools.DecompileMember(
            new DecompilerService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: Container, memberName: "Item", parameterTypes: "int, bool", assemblyPath: AssemblyPath, noCache: true).Text();
        var indexerData = JsonElement.Parse(decompiledIndexer).GetProperty("data");
        Assert.Contains("fromEnd", indexerData.GetProperty("source").GetString(), StringComparison.Ordinal);

        var pdbAssembly = PdbFixtures.Emit(
            PdbKind.Embedded,
            embedSource: true,
            documents: new Dictionary<string, string> { ["TextExtensions.cs"] = ExtensionBlockFixtures.Types });

        using var http = new HttpClient();
        var sourceResult = await SourceTools.GetMemberSource(
            new OriginalSourceService(new SourceFetcher(new RuntimeOptions { SourceFetch = SourceFetchMode.Off }, http)),
            new DecompilerService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: Container, memberName: "IsBlank", assemblyPath: pdbAssembly.AssemblyPath, noCache: true);
        var sourceData = JsonElement.Parse(sourceResult.Text()).GetProperty("data");

        Assert.Equal(SourceOrigins.Embedded, sourceData.GetProperty("origin").GetString());
        Assert.Contains("public bool IsBlank => string.IsNullOrWhiteSpace(s);", sourceData.GetProperty("source").GetString(), StringComparison.Ordinal);
    }

    private static MemberSearchHit[] Search(string name) =>
        new SearchService(Contexts).SearchMembers(AssemblyPath, name, new SearchOptions(), offset: 0, pageSize: 50).Items.ToArray();
}
