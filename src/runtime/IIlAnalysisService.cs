using Sherlock.MCP.Runtime.Contracts.Il;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;

namespace Sherlock.MCP.Runtime;

public interface IIlAnalysisService
{
    MethodCallsResult? GetMethodCalls(
        string assemblyPath, string typeName, string methodName, IlAnalysisOptions options,
        IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default);

    CallGraph? GetCallGraph(
        string assemblyPath, string typeName, string methodName, IlAnalysisOptions options, int depth, int maxNodes,
        IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default);

    InboundCallersResult FindInboundCallers(
        string[] assemblyPaths, string typeName, ReverseLookupOptions options,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default);
}
