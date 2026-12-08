using Sherlock.MCP.Runtime.ProjectEvaluation;
using Sherlock.MCP.Runtime.SourceLink;

namespace Sherlock.MCP.Runtime;

public sealed record RuntimeOptionsSnapshot(
    int DefaultMaxItems,
    int CacheTtlSeconds,
    int MaxLoadedAssemblies,
    int MaxCachedResponses,
    long MaxCachedBytes,
    int MaxAssemblyHandles,
    SourceFetchMode SourceFetch,
    string[] SourceFetchHosts,
    ProjectEvaluationMode ProjectEvaluation);
