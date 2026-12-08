using System.Reflection;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Tests.ReverseLookupFixtures;

namespace Sherlock.MCP.Tests;

public class ReverseLookupServiceTests
{
    private readonly IReverseLookupService _svc = new ReverseLookupService();
    private readonly string _testAssemblyPath = Assembly.GetExecutingAssembly().Location;
    private readonly ReverseLookupOptions _defaultOptions = new();

    [Fact]
    public void FindImplementations_FindsInterfaceImplementers()
    {
        var hits = _svc.FindImplementations(
            [_testAssemblyPath],
            "ISampleEventReader",
            _defaultOptions);

        Assert.Contains(hits, h => h.TypeFullName == typeof(ConcreteReader).FullName);
        Assert.Contains(hits, h => h.TypeFullName == typeof(TypedReader).FullName);
        Assert.All(hits.Where(h => h.TypeFullName == typeof(ConcreteReader).FullName),
            h => Assert.Equal("interface", h.Kind));
    }

    [Fact]
    public void FindImplementations_TransitiveThroughBaseClass()
    {
        var hits = _svc.FindImplementations(
            [_testAssemblyPath],
            "ISampleEventReader",
            _defaultOptions);

        Assert.Contains(hits, h => h.TypeFullName == typeof(FakeEventReader).FullName);
    }

    [Fact]
    public void FindImplementations_FindsBaseTypeDescendants()
    {
        var hits = _svc.FindImplementations(
            [_testAssemblyPath],
            "ConcreteReader",
            _defaultOptions);

        Assert.Contains(hits, h => h.TypeFullName == typeof(FakeEventReader).FullName && h.Kind == "baseType");
    }

    [Fact]
    public void FindImplementations_OpenGenericInterface_MatchesClosedForm()
    {
        var hits = _svc.FindImplementations(
            [_testAssemblyPath],
            "ISampleEventReader<>",
            _defaultOptions);

        Assert.Contains(hits, h => h.TypeFullName == typeof(TypedReader).FullName);
    }

    [Fact]
    public void FindMethodsReturning_ClosedGeneric_MatchesClosedReturn()
    {
        var hits = _svc.FindMethodsReturning(
            [_testAssemblyPath],
            "Snapshot",
            _defaultOptions);

        Assert.Contains(hits, h => h.MethodName == nameof(SnapshotFactory.CreateIntSnapshot));
        Assert.Contains(hits, h => h.MethodName == nameof(SnapshotFactory.CreateEventSnapshot));
    }

    [Fact]
    public void FindMethodsReturning_OpenGeneric_MatchesClosedReturn()
    {
        var hits = _svc.FindMethodsReturning(
            [_testAssemblyPath],
            "Snapshot<>",
            _defaultOptions);

        Assert.Contains(hits, h => h.MethodName == nameof(SnapshotFactory.CreateIntSnapshot));
    }

    [Fact]
    public void FindMethodsReturning_BuiltInAlias_MatchesPrimitiveReturn()
    {
        var hits = _svc.FindMethodsReturning(
            [_testAssemblyPath],
            "int",
            _defaultOptions);

        Assert.Contains(hits, h => h.MethodName == nameof(SnapshotFactory.GetCount));
    }

    [Fact]
    public void FindMethodsReturning_IncludesSignatureAndFriendlyName()
    {
        var hits = _svc.FindMethodsReturning(
            [_testAssemblyPath],
            "Snapshot",
            _defaultOptions);

        var hit = hits.First(h => h.MethodName == nameof(SnapshotFactory.CreateIntSnapshot));
        Assert.Contains("Snapshot", hit.Signature);
        Assert.Contains("CreateIntSnapshot", hit.Signature);
        Assert.Contains("Snapshot", hit.ReturnTypeFriendlyName);
    }

    [Fact]
    public void FindExtensionMethodsFor_ConcreteType_FindsExtension()
    {
        var hits = _svc.FindExtensionMethodsFor(
            [_testAssemblyPath],
            "string",
            _defaultOptions);

        Assert.Contains(hits, h => h.MethodName == nameof(SampleExtensions.Shout)
            && h.DeclaringTypeFullName == typeof(SampleExtensions).FullName);
    }

    [Fact]
    public void FindExtensionMethodsFor_OpenGenericInterface_MatchesExtension()
    {
        var hits = _svc.FindExtensionMethodsFor(
            [_testAssemblyPath],
            "IEnumerable<>",
            _defaultOptions);

        Assert.Contains(hits, h => h.MethodName == nameof(SampleExtensions.CountAll));
    }

    [Fact]
    public void FindExtensionMethodsFor_OpenGenericCustomInterface_MatchesExtension()
    {
        var hits = _svc.FindExtensionMethodsFor(
            [_testAssemblyPath],
            "ISampleEventReader<>",
            _defaultOptions);

        Assert.Contains(hits, h => h.MethodName == nameof(SampleExtensions.FirstOrNull));
    }

    [Fact]
    public void FindExtensionMethodsFor_NonExtendedType_ReturnsNoHits()
    {
        var hits = _svc.FindExtensionMethodsFor(
            [_testAssemblyPath],
            "EventStore",
            _defaultOptions);

        Assert.Empty(hits);
    }

    [Fact]
    public void FindExtensionMethodsFor_PopulatesSignatureAndExtendedType()
    {
        var hits = _svc.FindExtensionMethodsFor(
            [_testAssemblyPath],
            "string",
            _defaultOptions);

        var hit = hits.First(h => h.MethodName == nameof(SampleExtensions.Shout));
        Assert.Contains("Shout", hit.Signature);
        Assert.Contains("string", hit.ExtendedTypeFriendlyName);
    }

    [Fact]
    public void FindReferences_EmitsAllReferenceKinds()
    {
        var result = _svc.FindReferences(
            [_testAssemblyPath],
            "RecordedEvent",
            _defaultOptions);

        var declaring = typeof(EventStore).FullName!;
        var hits = result.Hits.Where(h => h.DeclaringTypeFullName == declaring).ToArray();

        Assert.Contains(hits, h => h.ReferenceKind == "field" && h.MemberName == nameof(EventStore.LastEvent));
        Assert.Contains(hits, h => h.ReferenceKind == "property" && h.MemberName == nameof(EventStore.All));
        Assert.Contains(hits, h => h.ReferenceKind == "property" && h.MemberName == nameof(EventStore.CurrentSnapshot));
        Assert.Contains(hits, h => h.ReferenceKind == "parameter" && h.MemberName == nameof(EventStore.Append));
        Assert.Contains(hits, h => h.ReferenceKind == "return" && h.MemberName == nameof(EventStore.GetAt));
        Assert.Contains(hits, h => h.ReferenceKind == "event" && h.MemberName == nameof(EventStore.OnAppended));
    }

    [Fact]
    public void FindReferences_IncludesInterfaceAndBaseTypeHits()
    {
        var result = _svc.FindReferences(
            [_testAssemblyPath],
            "ISampleEventReader",
            _defaultOptions);

        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == typeof(ConcreteReader).FullName && h.ReferenceKind == "interface");
    }

    [Fact]
    public void FindReferences_RecursesThroughGenericArguments()
    {
        var result = _svc.FindReferences(
            [_testAssemblyPath],
            "RecordedEvent",
            _defaultOptions);

        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == typeof(EventStore).FullName
            && h.ReferenceKind == "property"
            && h.MemberName == nameof(EventStore.All));
        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == typeof(EventStore).FullName
            && h.ReferenceKind == "property"
            && h.MemberName == nameof(EventStore.CurrentSnapshot));
        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == typeof(EventStore).FullName
            && h.ReferenceKind == "event"
            && h.MemberName == nameof(EventStore.OnAppended));
    }

    [Fact]
    public void FindReferences_HonorsHardCap()
    {
        var opts = new ReverseLookupOptions(HardCap: 2);
        var result = _svc.FindReferences(
            [_testAssemblyPath],
            "RecordedEvent",
            opts);

        Assert.True(result.Hits.Length <= 2);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void FindReferences_DedupeKeyIsStable()
    {
        var result = _svc.FindReferences(
            [_testAssemblyPath],
            "RecordedEvent",
            _defaultOptions);

        var keys = result.Hits.Select(h => h.DedupeKey).ToArray();
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact]
    public void MissingAssemblyPath_IsSkippedSilently()
    {
        var hits = _svc.FindImplementations(
            ["/tmp/does-not-exist.dll"],
            "IDisposable",
            _defaultOptions);

        Assert.Empty(hits);
    }

    [Fact]
    public void FindReferences_FindsGenericBaseTypeAndInterfaceArguments()
    {
        var result = _svc.FindReferences([_testAssemblyPath], "RecordedEvent", _defaultOptions);

        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == typeof(RecordedEventSnapshotBase).FullName
            && h.ReferenceKind == "baseType");
        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == typeof(TypedReader).FullName
            && h.ReferenceKind == "interface");
    }

    [Fact]
    public void FindReferences_FindsGenericTypeAndMethodConstraints()
    {
        var result = _svc.FindReferences([_testAssemblyPath], "RecordedEvent", _defaultOptions);

        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == "Sherlock.MCP.Tests.ReverseLookupFixtures.ConstrainedEventHolder<T>"
            && h.MemberKind == "type"
            && h.ReferenceKind == "genericConstraint");
        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == "Sherlock.MCP.Tests.ReverseLookupFixtures.GenericInterfaceConstrainedHolder<T>"
            && h.MemberKind == "type"
            && h.ReferenceKind == "genericConstraint");
        Assert.Contains(result.Hits, h =>
            h.DeclaringTypeFullName == "Sherlock.MCP.Tests.ReverseLookupFixtures.GenericInterfaceConstrainedHolder<T>"
            && h.MemberKind == "method"
            && h.MemberName == nameof(GenericInterfaceConstrainedHolder<TypedReader>.Process)
            && h.ReferenceKind == "genericConstraint");
    }

    [Fact]
    public void FindReferences_FindsIndexerParametersWithDistinctDedupeKeys()
    {
        var result = _svc.FindReferences([_testAssemblyPath], "RecordedEvent", _defaultOptions);
        var indexerHits = result.Hits
            .Where(h => h.DeclaringTypeFullName == typeof(IndexedAndAttributedStore).FullName
                && h.MemberKind == "property"
                && h.ReferenceKind == "parameter")
            .ToArray();

        Assert.Equal(2, indexerHits.Length);
        Assert.Equal(2, indexerHits.Select(h => h.DedupeKey).Distinct().Count());
    }

    [Fact]
    public void FindReferences_FindsCustomAttributesOnTypesMethodsAndParameters()
    {
        var direct = _svc.FindReferences([_testAssemblyPath], "ReferenceMarkerAttribute", _defaultOptions);
        var storeName = typeof(IndexedAndAttributedStore).FullName;

        Assert.Single(direct.Hits, h => h.DeclaringTypeFullName == storeName && h.MemberKind == "type" && h.ReferenceKind == "attribute");
        Assert.Contains(direct.Hits, h => h.DeclaringTypeFullName == storeName && h.MemberKind == "method" && h.MemberName == nameof(IndexedAndAttributedStore.Tag) && h.ReferenceKind == "attribute");
        Assert.Equal(2, direct.Hits.Count(h => h.DeclaringTypeFullName == storeName && h.MemberKind == "method" && h.ReferenceKind == "attribute"));
        Assert.Equal(direct.Hits.Length, direct.Hits.Select(h => h.DedupeKey).Distinct().Count());

        var genericArg = _svc.FindReferences([_testAssemblyPath], "RecordedEvent", _defaultOptions);
        Assert.Contains(genericArg.Hits, h => h.DeclaringTypeFullName == storeName && h.MemberKind == "type" && h.ReferenceKind == "attribute");
    }

    [Fact]
    public void FindReferences_HardCap_StopsAcquiringContextsForRemainingAssemblies()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sherlock-cap-stop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var count = Environment.ProcessorCount + 8;
            var paths = new string[count];
            for (var i = 0; i < count; i++)
            {
                paths[i] = Path.Combine(tempDir, $"copy_{i}.dll");
                File.Copy(_testAssemblyPath, paths[i]);
            }

            var counting = new CountingContextProvider(new SharedInspectionContextProvider(new RuntimeOptions()));
            var svc = new ReverseLookupService(counting);

            var result = svc.FindReferences(paths, "RecordedEvent", new ReverseLookupOptions(HardCap: 1));

            Assert.True(result.Truncated);
            Assert.Single(result.Hits);
            Assert.True(counting.AcquireCount < paths.Length,
                $"Expected early stop before acquiring all {paths.Length} assemblies, but acquired {counting.AcquireCount}.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class CountingContextProvider(IInspectionContextProvider inner) : IInspectionContextProvider
    {
        private int _acquireCount;

        public int AcquireCount => Volatile.Read(ref _acquireCount);

        public InspectionContextLease Acquire(string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null)
        {
            Interlocked.Increment(ref _acquireCount);
            return inner.Acquire(assemblyPath, additionalSearchDirectories);
        }
    }
}
