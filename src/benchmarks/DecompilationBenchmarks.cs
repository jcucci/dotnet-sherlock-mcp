using BenchmarkDotNet.Attributes;
using Sherlock.MCP.Runtime.Decompilation;

namespace Sherlock.MCP.Benchmarks;

public class DecompilationBenchmarks : WarmBenchmark
{
    private string _assemblyPath = string.Empty;
    private int _memberToken;

    [Params(BenchmarkCorpus.Small, BenchmarkCorpus.NuGet)]
    public string Corpus { get; set; } = BenchmarkCorpus.Small;

    protected override void Prime()
    {
        (_assemblyPath, _memberToken) = ResolveTarget(Graph, Corpus);
        IReadOnlyList<string> primed = Graph.Decompiler.DecompileMembers(_assemblyPath, [_memberToken]);
        if (primed.Count == 0 || string.IsNullOrWhiteSpace(primed[0]))
            throw new InvalidOperationException($"Decompilation failed for {Corpus}");
    }

    [Benchmark]
    public IReadOnlyList<string> CachedTypeSystem() =>
        Graph.Decompiler.DecompileMembers(_assemblyPath, [_memberToken]);

    internal static (string AssemblyPath, int MemberToken) ResolveTarget(ServiceGraph graph, string corpus)
    {
        string assemblyPath = BenchmarkCorpus.PathFor(corpus);
        (string typeName, string memberName, string? parameterTypes) = corpus switch
        {
            BenchmarkCorpus.Small => ("Sherlock.MCP.Runtime.MemberAnalysisService", "GetMethodsPage", null),
            BenchmarkCorpus.NuGet => ("ICSharpCode.Decompiler.CSharp.CSharpDecompiler", "DecompileTypeAsString", "ICSharpCode.Decompiler.TypeSystem.FullTypeName"),
            _ => throw new ArgumentOutOfRangeException(nameof(corpus), corpus, "No decompilation target for corpus entry")
        };

        using var lease = graph.Contexts.Acquire(assemblyPath);
        Type type = lease.Assembly.GetType(typeName)
            ?? throw new InvalidOperationException($"Type '{typeName}' not found in '{assemblyPath}'.");
        var members = DecompilationTargets.SelectMembers(type, memberName, parameterTypes, StringComparison.Ordinal, includeNonPublic: true);
        if (members.Count == 0)
            throw new InvalidOperationException($"Member '{typeName}.{memberName}' not found in '{assemblyPath}'.");

        return (assemblyPath, members[0].MetadataToken);
    }
}

[InvocationCount(1)]
public class DecompilationColdBenchmarks : ColdBenchmark
{
    private string _assemblyPath = string.Empty;
    private int _memberToken;

    [Params(BenchmarkCorpus.Small, BenchmarkCorpus.NuGet)]
    public string Corpus { get; set; } = BenchmarkCorpus.Small;

    [GlobalSetup]
    public void ResolveOnce()
    {
        using ServiceGraph temp = ServiceGraph.Create();
        (_assemblyPath, _memberToken) = DecompilationBenchmarks.ResolveTarget(temp, Corpus);
    }

    [Benchmark]
    public IReadOnlyList<string> UncachedTypeSystem() =>
        Graph.Decompiler.DecompileMembers(_assemblyPath, [_memberToken]);
}
