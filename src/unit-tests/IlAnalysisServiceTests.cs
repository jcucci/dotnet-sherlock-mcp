using System.Reflection;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.Il;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Tests.IlAnalysisFixtures;

namespace Sherlock.MCP.Tests;

public class IlAnalysisServiceTests
{
    private readonly IIlAnalysisService _svc = new IlAnalysisService();
    private readonly string _testAssemblyPath = Assembly.GetExecutingAssembly().Location;
    private readonly IlAnalysisOptions _options = new();

    private static readonly string SubjectFullName = typeof(IlSampleSubject).FullName!;
    private const string ListFullName = "System.Collections.Generic.List`1";

    [Fact]
    public void GetMethodCalls_Summary_IncludesLocalBclAndGenericTargets()
    {
        var result = _svc.GetMethodCalls(_testAssemblyPath, "IlSampleSubject", "DoWork", _options);

        Assert.NotNull(result);
        var targets = result!.Calls.Select(c => c.Target).ToArray();

        Assert.Contains("System.Console.WriteLine", targets);
        Assert.Contains($"{SubjectFullName}.Helper", targets);
        Assert.Contains($"{SubjectFullName}.Compute", targets);
        Assert.Contains($"{ListFullName}..ctor", targets);
        Assert.Contains($"{ListFullName}.Add", targets);
    }

    [Fact]
    public void GetMethodCalls_TracksFieldReadAndWrite()
    {
        var result = _svc.GetMethodCalls(_testAssemblyPath, "IlSampleSubject", "DoWork", _options);

        Assert.NotNull(result);
        var counterField = $"{SubjectFullName}._counter";
        var labelField = $"{SubjectFullName}._label";

        Assert.Contains(result!.FieldAccesses, f => f.Target == counterField && f.Access == "read");
        Assert.Contains(result.FieldAccesses, f => f.Target == counterField && f.Access == "write");
        Assert.Contains(result.FieldAccesses, f => f.Target == labelField && f.Access == "write");
    }

    [Fact]
    public void GetMethodCalls_NewObj_HasNewObjKind()
    {
        var result = _svc.GetMethodCalls(_testAssemblyPath, "IlSampleSubject", "DoWork", _options);

        Assert.NotNull(result);
        Assert.Contains(result!.Calls, c => c.Target == $"{ListFullName}..ctor" && c.Kind == "newobj");
    }

    [Fact]
    public void GetMethodCalls_AggregatesAllOverloads()
    {
        var result = _svc.GetMethodCalls(_testAssemblyPath, "IlSampleSubject", "Helper", _options);

        Assert.NotNull(result);
        Assert.Equal(2, result!.MatchedOverloads);
        Assert.False(result.AnyBodyless);
    }

    [Fact]
    public void GetMethodCalls_AbstractMethod_ReportsBodyless()
    {
        var result = _svc.GetMethodCalls(_testAssemblyPath, "Bodyless", "Nothing", _options);

        Assert.NotNull(result);
        Assert.Equal(1, result!.MatchedOverloads);
        Assert.True(result.AnyBodyless);
        Assert.Empty(result.Calls);
    }

    [Fact]
    public void GetMethodCalls_StaticConstructor_AnalyzesTypeInitializerBody()
    {
        var result = _svc.GetMethodCalls(_testAssemblyPath, "StaticCtorSubject", ".cctor", new IlAnalysisOptions(IncludeNonPublic: true));

        Assert.NotNull(result);
        Assert.Equal(1, result!.MatchedOverloads);
        Assert.False(result.AnyBodyless);
        Assert.Contains(result.Calls, c => c.Target == $"{typeof(StaticCtorSubject).FullName}.CreateShared");
    }

    [Fact]
    public void GetMethodCalls_UnknownMethod_ReturnsNull()
    {
        Assert.Null(_svc.GetMethodCalls(_testAssemblyPath, "IlSampleSubject", "NoSuchMethod", _options));
        Assert.Null(_svc.GetMethodCalls(_testAssemblyPath, "NoSuchType", "DoWork", _options));
    }

    [Fact]
    public void FindInboundCallers_FindsCallerOfExternalType()
    {
        var hits = _svc.FindInboundCallers([_testAssemblyPath], "Console", new ReverseLookupOptions()).Hits;

        Assert.Contains(hits, h =>
            h.CallerTypeFullName == SubjectFullName &&
            h.CallerMethod == "DoWork" &&
            h.ReferenceKind == "ilCall");
    }

    [Fact]
    public void FindInboundCallers_DeduplicatesRepeatedCallsToSameTarget()
    {
        // DoWork calls Console.WriteLine twice; the inbound hit must appear only once.
        var hits = _svc.FindInboundCallers([_testAssemblyPath], "Console", new ReverseLookupOptions()).Hits;

        var writeLineFromDoWork = hits.Count(h =>
            h.CallerTypeFullName == SubjectFullName &&
            h.CallerMethod == "DoWork" &&
            h.TargetMember == "System.Console.WriteLine" &&
            h.ReferenceKind == "ilCall");

        Assert.Equal(1, writeLineFromDoWork);
    }

    [Fact]
    public void FindInboundCallers_FindsCallerOfLocalType()
    {
        var hits = _svc.FindInboundCallers([_testAssemblyPath], "IlSampleSubject", new ReverseLookupOptions()).Hits;

        Assert.Contains(hits, h =>
            h.CallerTypeFullName == SubjectFullName &&
            h.CallerMethod == "DoWork" &&
            h.TargetMember == $"{SubjectFullName}.Compute");
    }

    [Fact]
    public void GetMethodCalls_TracksInstanceAndStaticFieldAddressAccesses()
    {
        var subjectFullName = typeof(FieldAddressSubject).FullName!;
        var result = _svc.GetMethodCalls(_testAssemblyPath, subjectFullName, nameof(FieldAddressSubject.TouchFieldsByAddress), _options);

        Assert.NotNull(result);
        Assert.Contains(result!.FieldAccesses, f => f.Target == $"{subjectFullName}._instanceGuid" && f.Access == "address");
        Assert.Contains(result.FieldAccesses, f => f.Target == $"{subjectFullName}._staticGuid" && f.Access == "address");
        Assert.Contains(result.FieldAccesses, f => f.Target == $"{subjectFullName}._refCounter" && f.Access == "address");
        Assert.Contains(result.FieldAccesses, f => f.Target == $"{subjectFullName}._staticRefCounter" && f.Access == "address");
        Assert.Contains(result.FieldAccesses, f => f.Target == $"{subjectFullName}._outValue" && f.Access == "address");
    }

    [Fact]
    public void FindInboundCallers_FindsFieldAddressAccesses()
    {
        var subjectFullName = typeof(FieldAddressSubject).FullName!;
        var result = _svc.FindInboundCallers([_testAssemblyPath], subjectFullName, new ReverseLookupOptions());

        Assert.Contains(result.Hits, h =>
            h.CallerTypeFullName == subjectFullName &&
            h.CallerMethod == nameof(FieldAddressSubject.TouchFieldsByAddress) &&
            h.ReferenceKind == "ilFieldAddress" &&
            h.TargetMember == $"{subjectFullName}._instanceGuid");
        Assert.Contains(result.Hits, h =>
            h.CallerTypeFullName == subjectFullName &&
            h.CallerMethod == nameof(FieldAddressSubject.TouchFieldsByAddress) &&
            h.ReferenceKind == "ilFieldAddress" &&
            h.TargetMember == $"{subjectFullName}._staticGuid");
        Assert.Contains(result.Hits, h =>
            h.CallerTypeFullName == subjectFullName &&
            h.CallerMethod == nameof(FieldAddressSubject.TouchFieldsByAddress) &&
            h.ReferenceKind == "ilFieldAddress" &&
            h.TargetMember == $"{subjectFullName}._refCounter");
        Assert.Contains(result.Hits, h =>
            h.CallerTypeFullName == subjectFullName &&
            h.CallerMethod == nameof(FieldAddressSubject.TouchFieldsByAddress) &&
            h.ReferenceKind == "ilFieldAddress" &&
            h.TargetMember == $"{subjectFullName}._staticRefCounter");
    }

    [Fact]
    public void GetMethodCalls_StaticConstructor_HiddenWhenIncludeNonPublicFalse()
    {
        Assert.Null(_svc.GetMethodCalls(_testAssemblyPath, "StaticCtorSubject", ".cctor", new IlAnalysisOptions(IncludeNonPublic: false)));
        Assert.Null(_svc.GetMethodCalls(_testAssemblyPath, "StaticCtorSubject", "cctor", new IlAnalysisOptions(IncludeNonPublic: false)));
    }

    [Theory]
    [InlineData(".CTOR", false, true)]
    [InlineData("CTOR", false, true)]
    [InlineData(".CTOR", true, false)]
    [InlineData("CTOR", true, false)]
    [InlineData(".ctor", true, true)]
    [InlineData(".CCTOR", false, true)]
    [InlineData("CCTOR", false, true)]
    [InlineData(".CCTOR", true, false)]
    [InlineData("CCTOR", true, false)]
    [InlineData(".cctor", true, true)]
    public void GetMethodCalls_ConstructorNames_RespectCaseSensitivity(string methodName, bool caseSensitive, bool expectedFound)
    {
        var subjectFullName = typeof(FieldAddressSubject).FullName!;
        var options = new IlAnalysisOptions(CaseSensitive: caseSensitive, IncludeNonPublic: true);

        var result = _svc.GetMethodCalls(_testAssemblyPath, subjectFullName, methodName, options);

        Assert.Equal(expectedFound, result is not null);
    }

    [Fact]
    public void FindInboundCallers_HardCap_ReportsTruncatedAccurately()
    {
        var full = _svc.FindInboundCallers([_testAssemblyPath], "Console", new ReverseLookupOptions(HardCap: 10_000));
        Assert.False(full.Truncated);
        Assert.True(full.Hits.Length >= 2);

        var exact = _svc.FindInboundCallers([_testAssemblyPath], "Console", new ReverseLookupOptions(HardCap: full.Hits.Length));
        Assert.False(exact.Truncated);
        Assert.Equal(full.Hits.Length, exact.Hits.Length);

        var capped = _svc.FindInboundCallers([_testAssemblyPath], "Console", new ReverseLookupOptions(HardCap: full.Hits.Length - 1));
        Assert.True(capped.Truncated);
        Assert.Equal(full.Hits.Length - 1, capped.Hits.Length);
    }

    [Fact]
    public void FindInboundCallers_HardCap_IsDeterministicAcrossParallelMultiAssemblyScans()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sherlock-hardcap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new string[6];
            for (var i = 0; i < paths.Length; i++)
            {
                paths[i] = Path.Combine(tempDir, $"asm_{i}.dll");
                File.Copy(_testAssemblyPath, paths[i]);
            }

            // Pass paths in scrambled order to also verify input-order independence.
            string[] scrambled = [paths[4], paths[1], paths[5], paths[0], paths[3], paths[2]];
            var singleAssemblyCount = _svc.FindInboundCallers([paths[0]], "Console", new ReverseLookupOptions(HardCap: 10_000)).Hits.Length;
            Assert.True(singleAssemblyCount >= 2);

            // Cover both single-assembly truncation (cap=5) and cross-assembly boundary merging (cap=singleAssemblyCount+2).
            foreach (var cap in new[] { Math.Min(5, singleAssemblyCount - 1), singleAssemblyCount + 2 })
            {
                var options = new ReverseLookupOptions(HardCap: cap);
                var baseline = _svc.FindInboundCallers(paths, "Console", options);
                Assert.True(baseline.Truncated);
                Assert.Equal(cap, baseline.Hits.Length);

                var runs = new InboundCallersResult[8];
                Parallel.For(0, runs.Length, i =>
                    runs[i] = _svc.FindInboundCallers(i % 2 == 0 ? paths : scrambled, "Console", options));

                Assert.All(runs, run =>
                {
                    Assert.True(run.Truncated);
                    Assert.Equal(baseline.Hits, run.Hits);
                });
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("List<int>")]
    [InlineData("List<string>")]
    public void FindInboundCallers_AngleBracketGenericName_FindsIlCallers(string typeName)
    {
        var hits = _svc.FindInboundCallers([_testAssemblyPath], typeName, new ReverseLookupOptions()).Hits;

        Assert.Contains(hits, h =>
            h.CallerTypeFullName == SubjectFullName &&
            h.CallerMethod == nameof(IlSampleSubject.DoWork) &&
            h.TargetMember == $"{ListFullName}.Add");
    }

    [Fact]
    public void FindInboundCallers_MultiArgGenericAndNullableShorthand_FindsIlCallers()
    {
        var subject = typeof(GenericAndNullableIlSubject).FullName!;

        var dictHits = _svc.FindInboundCallers([_testAssemblyPath], "Dictionary<string, int>", new ReverseLookupOptions()).Hits;
        Assert.Contains(dictHits, h =>
            h.CallerTypeFullName == subject &&
            h.CallerMethod == nameof(GenericAndNullableIlSubject.UseDictionaryAndNullable));

        var nullableHits = _svc.FindInboundCallers([_testAssemblyPath], "int?", new ReverseLookupOptions()).Hits;
        Assert.Contains(nullableHits, h =>
            h.CallerTypeFullName == subject &&
            h.CallerMethod == nameof(GenericAndNullableIlSubject.UseDictionaryAndNullable) &&
            h.TargetMember.StartsWith("System.Nullable`1.", StringComparison.Ordinal));
        Assert.DoesNotContain(nullableHits, h => h.TargetMember.StartsWith("System.Int32.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("LocalCache")]
    [InlineData("LocalCache<TValue>")]
    [InlineData("LocalCache<>")]
    public void GetMethodCalls_ResolvesSimpleGenericTypeNames(string typeName)
    {
        var result = _svc.GetMethodCalls(_testAssemblyPath, typeName, nameof(LocalCache<int>.Put), _options);

        Assert.NotNull(result);
        Assert.Equal(2, result!.MatchedOverloads);
    }
}
