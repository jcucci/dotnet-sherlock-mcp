namespace Sherlock.MCP.Runtime.Contracts.ProjectAnalysis;

public record ProjectOutputPaths(string[] Paths, ProjectEvaluationInfo Evaluation, string? AssemblyName = null);
