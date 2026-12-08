using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.Il;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;

namespace Sherlock.MCP.Tests;

public class AsyncBodyTests
{
    private const string Source = """
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using System.Threading.Tasks.Sources;

        namespace Acme.Async;

        public class Store
        {
            private int _count;

            public async Task<int> SaveAsync(int value)
            {
                await Task.Delay(1);
                _count += await Normalize(value);
                return _count;
            }

            public async ValueTask YieldAsync() => await Task.Yield();

            public IEnumerable<int> Items()
            {
                try
                {
                    yield return _count;
                }
                finally
                {
                    Reset();
                }
            }

            public async IAsyncEnumerable<int> StreamAsync()
            {
                await Task.Yield();
                yield return Normalize(_count).Result;
            }

            public void Reset() => _count = 0;

            public async Task BlockAsync()
            {
                await Task.Delay(1);
                Normalize(_count).GetAwaiter().GetResult();
            }

            public async Task<int> PollAsync(Task<int> task)
            {
                await Task.Yield();
                var awaiter = task.GetAwaiter();
                if (awaiter.IsCompleted) return awaiter.GetResult();
                return 0;
            }

            private static async Task<int> Normalize(int value)
            {
                await Task.Yield();
                return value;
            }
        }

        public class Repository
        {
            public virtual Task<int> LoadAsync() => Task.FromResult(1);
        }

        public class CachedRepository : Repository
        {
            public override async Task<int> LoadAsync() => await base.LoadAsync() + 1;
        }

        public class Signal
        {
            private ManualResetValueTaskSourceCore<int> _source;

            public async Task CompleteAsync()
            {
                await Task.Yield();
                _source.SetResult(42);
            }
        }

        public class Client
        {
            public async Task<int> RunAsync(Store store) => await store.SaveAsync(1);
        }
        """;

    private static readonly Lazy<string> Classic = new(() => Emit(runtimeAsync: false));
    private static readonly Lazy<string?> RuntimeAsync = new(() => RuntimeAsyncSupported ? Emit(runtimeAsync: true) : null);

    private static bool RuntimeAsyncSupported => Environment.Version.Major >= 11;

    private static readonly IlAnalysisService Il = new();

    [Fact]
    public void StateMachineMethod_ReportsCallsFromMoveNext()
    {
        var result = Calls(Classic.Value, "SaveAsync");

        Assert.Equal(["Acme.Async.Store.Normalize", "System.Threading.Tasks.Task.Delay"], result.Calls.Select(c => c.Target));
        Assert.Equal(["Acme.Async.Store._count"], result.FieldAccesses.Select(f => f.Target).Distinct());
        Assert.All(result.Calls, call => Assert.Equal("Task<int> SaveAsync(int value)", call.SourceMethod));
    }

    [Fact]
    public void StateMachineMethod_OmitsBuilderAndAwaiterPlumbing()
    {
        var result = Calls(Classic.Value, "YieldAsync");

        Assert.Equal(["System.Threading.Tasks.Task.Yield"], result.Calls.Select(c => c.Target));
        Assert.Empty(result.FieldAccesses);
    }

    [Fact]
    public void StateMachineMethod_KeepsExplicitSyncOverAsyncCalls()
    {
        var result = Calls(Classic.Value, "BlockAsync");

        Assert.Contains("System.Threading.Tasks.Task`1.GetAwaiter", result.Calls.Select(c => c.Target));
        Assert.Contains("System.Runtime.CompilerServices.TaskAwaiter`1.GetResult", result.Calls.Select(c => c.Target));
        Assert.DoesNotContain(result.Calls, c => c.Target.EndsWith(".get_IsCompleted", StringComparison.Ordinal));
    }

    [Fact]
    public void StateMachineMethod_KeepsExplicitAwaiterPolling()
    {
        var targets = Calls(Classic.Value, "PollAsync").Calls.Select(c => c.Target).ToArray();

        Assert.Equal(
            ["System.Runtime.CompilerServices.TaskAwaiter`1.GetResult", "System.Runtime.CompilerServices.TaskAwaiter`1.get_IsCompleted", "System.Threading.Tasks.Task.Yield", "System.Threading.Tasks.Task`1.GetAwaiter"],
            targets.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void StateMachineMethod_KeepsUserOwnedValueTaskSourceCalls()
    {
        var result = Il.GetMethodCalls(Classic.Value, "Acme.Async.Signal", "CompleteAsync", new IlAnalysisOptions(IncludeNonPublic: true))!;

        Assert.Contains("System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore`1.SetResult", result.Calls.Select(c => c.Target));
        Assert.Contains(result.FieldAccesses, f => f.Target == "Acme.Async.Signal._source" && f.Access == "address");
    }

    [Fact]
    public void InboundCallers_OmitUnwrappedBaseCallProxies()
    {
        var hits = Il.FindInboundCallers([Classic.Value], "Acme.Async.Repository", new ReverseLookupOptions(IncludeNonPublic: true)).Hits;

        Assert.Contains(hits, h => h is { CallerTypeFullName: "Acme.Async.CachedRepository", CallerMethod: "LoadAsync" });
        Assert.DoesNotContain(hits, h => h.CallerMethod.StartsWith("<>n__", StringComparison.Ordinal));
    }

    [Fact]
    public void StateMachineMethod_UnwrapsBaseCallProxies()
    {
        var targets = BaseCalls(Classic.Value);

        Assert.Equal(["Acme.Async.Repository.LoadAsync"], targets);
    }

    [Fact]
    public void RuntimeAsync_BaseCallsMatchStateMachineResults()
    {
        if (RuntimeAsync.Value is not { } runtimeAsync) return;

        Assert.Equal(BaseCalls(Classic.Value), BaseCalls(runtimeAsync));
    }

    [Fact]
    public void Iterator_IncludesFinallyBlocks()
    {
        var result = Calls(Classic.Value, "Items");

        Assert.Equal(["Acme.Async.Store.Reset"], result.Calls.Select(c => c.Target));
        Assert.Equal(["Acme.Async.Store._count"], result.FieldAccesses.Select(f => f.Target).Distinct());
    }

    [Fact]
    public void AsyncIterator_ReportsCallsFromMoveNext()
    {
        var result = Calls(Classic.Value, "StreamAsync");

        Assert.Contains("Acme.Async.Store.Normalize", result.Calls.Select(c => c.Target));
        Assert.Contains("System.Threading.Tasks.Task.Yield", result.Calls.Select(c => c.Target));
        Assert.DoesNotContain(result.Calls, c => c.Target.Contains("ManualResetValueTaskSourceCore", StringComparison.Ordinal));
        Assert.DoesNotContain(result.FieldAccesses, f => f.Target.Contains("<>v__promiseOfValueOrEnd", StringComparison.Ordinal));
    }

    [Fact]
    public void CallGraph_ExpandsStateMachineCallees()
    {
        var graph = Il.GetCallGraph(Classic.Value, "Acme.Async.Client", "RunAsync", new IlAnalysisOptions(), depth: 2, maxNodes: 50)!;

        Assert.Equal(
            ["Acme.Async.Client.RunAsync", "Acme.Async.Store.Normalize", "Acme.Async.Store.SaveAsync", "System.Threading.Tasks.Task.Delay"],
            graph.Nodes.Select(n => n.Display).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void InboundCallers_AttributeStateMachineBodiesToTheirMethod()
    {
        var hits = Il.FindInboundCallers([Classic.Value], "Acme.Async.Store", new ReverseLookupOptions()).Hits;

        Assert.Contains(hits, h => h is { CallerTypeFullName: "Acme.Async.Client", CallerMethod: "RunAsync", TargetMember: "Acme.Async.Store.SaveAsync" });
        Assert.DoesNotContain(hits, h => h.CallerTypeFullName.Contains('<'));
    }

    [Theory]
    [InlineData("System.NotSupportedException")]
    [InlineData("System.Environment")]
    [InlineData("System.Runtime.CompilerServices.AsyncTaskMethodBuilder`1")]
    public void InboundCallers_IgnoreStateMachineScaffolding(string typeName)
    {
        var hits = Il.FindInboundCallers([Classic.Value], typeName, new ReverseLookupOptions(IncludeNonPublic: true)).Hits;

        Assert.Empty(hits);
    }

    [Fact]
    public void InboundCallers_HidePrivateMethodStateMachinesWithoutNonPublic()
    {
        var hits = Il.FindInboundCallers([Classic.Value], "System.Threading.Tasks.Task", new ReverseLookupOptions()).Hits;

        Assert.DoesNotContain(hits, h => h.CallerMethod == "Normalize");
        Assert.Contains(hits, h => h.CallerMethod == "SaveAsync");
    }

    [Fact]
    public void BodyKind_IsReportedForEveryKind()
    {
        var kinds = new MemberAnalysisService()
            .GetMethods(Classic.Value, "Acme.Async.Store")
            .ToDictionary(m => m.Name, m => m.BodyKind);

        Assert.Equal("asyncStateMachine", kinds["SaveAsync"]);
        Assert.Equal("iterator", kinds["Items"]);
        Assert.Equal("asyncIterator", kinds["StreamAsync"]);
        Assert.Null(kinds["Reset"]);
    }

    [Fact]
    public void RuntimeAsync_MatchesStateMachineResults()
    {
        if (RuntimeAsync.Value is not { } runtimeAsync) return;

        foreach (var method in new[] { "SaveAsync", "YieldAsync", "BlockAsync", "PollAsync", "Items", "StreamAsync" })
        {
            var classic = Calls(Classic.Value, method);
            var runtime = Calls(runtimeAsync, method);
            Assert.Equal(classic.Calls.Select(c => c.Target), runtime.Calls.Select(c => c.Target));
            Assert.Equal(classic.FieldAccesses.Select(f => f.Target).Distinct(), runtime.FieldAccesses.Select(f => f.Target).Distinct());
        }
    }

    [Fact]
    public void RuntimeAsync_IsReportedAsBodyKind()
    {
        if (RuntimeAsync.Value is not { } runtimeAsync) return;

        var kinds = new MemberAnalysisService()
            .GetMethods(runtimeAsync, "Acme.Async.Store")
            .ToDictionary(m => m.Name, m => m.BodyKind);

        Assert.Equal("runtimeAsync", kinds["SaveAsync"]);
        Assert.Equal("runtimeAsync", kinds["YieldAsync"]);
        Assert.Equal("asyncIterator", kinds["StreamAsync"]);
    }

    [Fact]
    public void RuntimeAsync_InboundCallersMatchStateMachineResults()
    {
        if (RuntimeAsync.Value is not { } runtimeAsync) return;

        static string[] Callers(string path, string typeName) =>
            Il.FindInboundCallers([path], typeName, new ReverseLookupOptions(IncludeNonPublic: true)).Hits
                .Select(h => $"{h.CallerTypeFullName}.{h.CallerMethod}->{h.TargetMember}")
                .ToArray();

        foreach (var typeName in new[] { "Acme.Async.Store", "Acme.Async.Repository", "System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore`1", "System.Threading.Tasks.Task", "System.Threading.Tasks.Task`1", "System.Runtime.CompilerServices.TaskAwaiter`1" })
            Assert.Equal(Callers(Classic.Value, typeName), Callers(runtimeAsync, typeName));
    }

    private static string[] BaseCalls(string assemblyPath) =>
        Il.GetMethodCalls(assemblyPath, "Acme.Async.CachedRepository", "LoadAsync", new IlAnalysisOptions(IncludeNonPublic: true))!
            .Calls.Select(c => c.Target).ToArray();

    private static MethodCallsResult Calls(string assemblyPath, string method) =>
        Il.GetMethodCalls(assemblyPath, "Acme.Async.Store", method, new IlAnalysisOptions(IncludeNonPublic: true))!;

    private static string Emit(bool runtimeAsync)
    {
        var directory = TestHandles.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var assemblyPath = Path.Combine(directory, "Acme.Async.dll");
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest)
            .WithFeatures([new KeyValuePair<string, string>("runtime-async", runtimeAsync ? "on" : "off")]);

        var compilation = CSharpCompilation.Create(
            "Acme.Async",
            [CSharpSyntaxTree.ParseText(Source, parseOptions)],
            AsyncReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var peStream = File.Create(assemblyPath);
        var result = compilation.Emit(peStream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return assemblyPath;
    }

    private static IEnumerable<MetadataReference> AsyncReferences() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll" or "System.Collections.dll" or "System.Threading.Tasks.dll")
            .Select(path => MetadataReference.CreateFromFile(path));
}
