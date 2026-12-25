namespace Sherlock.MCP.Eval.Models;

public sealed record EvalTaskDefinition(
    string Id,
    string Title,
    EvalCategory Category,
    string Description,
    string PromptTemplate,
    string ExpectedJsonFormat,
    bool HasSourceOnDisk,
    string? RequiredOnDemandGroup,
    IReadOnlyList<string> TargetSherlockTools,
    IReadOnlyList<GradingAssertion> Assertions,
    string ReferenceAnswerJson,
    string HonestExpectation);
