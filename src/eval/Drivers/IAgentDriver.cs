using Sherlock.MCP.Eval.Analysis;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Models;
using Sherlock.MCP.Footprint;

namespace Sherlock.MCP.Eval.Drivers;

public sealed record EvalDriverOptions(
    string ServerDllPath,
    string Model,
    ModelPricing Pricing,
    FootprintReferenceData Footprint,
    TokenCounter TokenCounter,
    string? ApiBaseUrl = null,
    int MaxTurns = 20,
    TimeSpan? TaskTimeout = null,
    string? RawLogsDirectory = null)
{
    public TimeSpan EffectiveTimeout => TaskTimeout ?? TimeSpan.FromMinutes(4);

    public (int Cl100k, int O200k) UpfrontSchemaFor(EvalArm arm) => arm switch
    {
        EvalArm.Baseline => (0, 0),
        EvalArm.SherlockCore => (Footprint.CoreUpfrontCl100k, Footprint.CoreUpfrontO200k),
        EvalArm.SherlockFull => (Footprint.FullUpfrontCl100k, Footprint.FullUpfrontO200k),
        _ => (0, 0)
    };
}

public interface IAgentDriver
{
    string Name { get; }

    bool IsLiveLlm { get; }

    string BaselineToolsetNote { get; }

    Task<EvalRunResult> RunAsync(
        EvalTaskDefinition task,
        EvalWorkspace workspace,
        EvalArm arm,
        int runIndex,
        EvalDriverOptions options,
        CancellationToken cancellationToken);
}
