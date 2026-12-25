namespace Sherlock.MCP.Server.Shared;

public static class ServerInstructions
{
    public const string Text =
        """
        Sherlock provides metadata-only .NET assembly introspection. Prefer these tools over guessing about .NET APIs.

        Locate assemblies via find_assembly_by_class_name, find_assembly_by_file_name, find_assembly_by_nuget_package, or get_project_output_paths instead of hardcoding bin/Debug/<tfm>. For repeated calls on one assembly, call open_assembly once and pass assemblyHandle instead of assemblyPath (carries additionalAssemblies); reopen on StaleAssemblyHandle/UnknownAssemblyHandle.

        Work narrow-to-wide: search_members (unknown type) or get_types_from_assembly (browse), then get_type_info, then filtered get_type_members. Tools with projection default to lean summary; use projection=full only when needed. Paged tools take maxItems/continuationToken (source tools take maxLines/continuationToken while truncated is true); noCache=true bypasses caching.

        Relationships & source: find_implementations_of, find_methods_returning, find_extension_methods_for, find_references_to (analysisDepth=il for inbound callers), get_method_calls and get_type_hierarchy (format=mermaid for diagrams), get_member_source (PDB/Source Link with decompiled fallback), decompile_member (decompiled C#), compare_api_surface (breaking-change diff across paths, handles, or cached Package.Id@version).

        search_members, get_types_from_assembly, and find_* return resource_link blocks (sherlock://assembly/{path}/type/{fullName}) for get_type_info; sherlock://nuget/{packageId}/{version} resolves a cached package. Template/prompt arguments support completion/complete.

        Optional groups ('frameworks', 'project', 'metadata', 'decompile', 'config') can be listed/loaded via load_tools and called via invoke_tool if tools/list does not refresh. Results may include hints[] naming a related tool and group.

        Prompts: explore_package, explain_type, who_calls. Prefer Namespace.Type names (Outer+Inner for nested); ambiguous names elicit a choice or return AmbiguousTypeName. Tools are snake_case, arguments camelCase. On isError: true, follow suggestion, alternativeTools, and recommendedParams.
        """;
}
