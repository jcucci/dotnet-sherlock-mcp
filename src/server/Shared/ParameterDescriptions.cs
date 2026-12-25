namespace Sherlock.MCP.Server.Shared;

public static class ParameterDescriptions
{
    public const string AssemblyPath = "Assembly file path";

    public const string AssemblyHandle = "Handle from open_assembly";

    public const string AdditionalSearchAssemblies = "Extra assembly paths to search";

    public const string AdditionalDependencyAssemblies = "Extra assembly paths for type resolution";

    public const string Projection = "summary (default, lean) or full";

    public const string NoCache = "Bypass cache";

    public const string CaseSensitive = "Case-sensitive matching";

    public const string IncludeNonPublicMembers = "Include non-public members";

    public const string IncludeNonPublicTypes = "Include non-public types";

    public const string IncludeNonPublicTypesAndMembers = "Include non-public types/members";

    public const string MaxItems = "Max items per page";

    public const string MaxItems25 = "Max items per page (default 25)";

    public const string MaxItems100 = "Max items per page (default 100)";

    public const string Skip = "Items to skip";

    public const string ContinuationToken = "Paging continuation token";

    public const string MaxLines = "Max lines per page (1-5000)";

    public const string TypeName = "Type name (prefer Namespace.Type)";

    public const string DeclaringTypeName = "Declaring type (prefer Namespace.Type)";

    public const string ParameterTypes = "CSV parameter types for one overload (e.g. string,int; empty for parameterless)";
}
