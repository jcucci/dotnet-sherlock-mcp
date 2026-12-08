namespace Sherlock.MCP.Runtime;

public static class TypeNameMatcher
{
    public static CompiledTypeNameMatcher Compile(string? userSuppliedName, bool caseSensitive = false) =>
        CompiledTypeNameMatcher.Compile(userSuppliedName, caseSensitive);

    public static bool Matches(Type? candidate, string? userSuppliedName, bool caseSensitive = false) =>
        Compile(userSuppliedName, caseSensitive).Matches(candidate);
}
