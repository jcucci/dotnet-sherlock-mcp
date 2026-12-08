namespace Sherlock.MCP.Runtime.Il;

// String-level type-name matcher for resolved metadata names (e.g. "System.Console",
// "System.Collections.Generic.List`1", "Outer+Nested"). Delegates to CompiledTypeNameMatcher
// so reflection and IL metadata matching stay consistent.
internal static class MetadataTypeNameMatcher
{
    public static CompiledTypeNameMatcher Compile(string? userSuppliedName, bool caseSensitive) =>
        CompiledTypeNameMatcher.Compile(userSuppliedName, caseSensitive);

    public static bool Matches(string metadataDeclaringType, string userSuppliedName, bool caseSensitive) =>
        Compile(userSuppliedName, caseSensitive).Matches(metadataDeclaringType);
}
