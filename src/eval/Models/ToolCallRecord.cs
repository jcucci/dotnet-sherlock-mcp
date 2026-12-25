namespace Sherlock.MCP.Eval.Models;

public sealed record ToolCallRecord(
    int Sequence,
    string ToolName,
    string ArgumentsSummary,
    bool WasMcpTool,
    bool IsError,
    bool IsRetry,
    int ResponseChars,
    int ResponseCl100kTokens,
    int ResponseO200kTokens,
    double ElapsedMs);
