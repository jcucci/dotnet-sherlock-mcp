using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.MemberAnalysis;
using Sherlock.MCP.Runtime.Contracts.Search;
using Sherlock.MCP.Runtime.Inspection;

var assemblyPath = args.Length > 0
    ? Path.GetFullPath(args[0])
    : typeof(TypeAnalysisService).Assembly.Location;

Console.WriteLine($"=== Sherlock MCP Runtime Example ===");
Console.WriteLine($"Inspecting: {assemblyPath}\n");

using var contexts = new SharedInspectionContextProvider(new RuntimeOptions());
var typeAnalysis = new TypeAnalysisService(contexts);
var memberAnalysis = new MemberAnalysisService(contexts);
var search = new SearchService(contexts);

var typesPage = typeAnalysis.GetTypeSummariesPage(assemblyPath, offset: 0, pageSize: 10);
Console.WriteLine($"1. Public types (showing {typesPage.Items.Length} of {typesPage.Total}):");
foreach (var type in typesPage.Items)
    Console.WriteLine($"   - [{type.Kind}] {type.FullName}");

var sampleType = typeof(TypeAnalysisService).FullName!;
var typeInfo = typeAnalysis.GetTypeInfo(assemblyPath, sampleType);
if (typeInfo is not null)
{
    Console.WriteLine($"\n2. Type info for {typeInfo.FullName}:");
    Console.WriteLine($"   Kind: {typeInfo.Kind}, Accessibility: {typeInfo.Accessibility}, Base: {typeInfo.BaseType}");
    Console.WriteLine($"   Interfaces: {string.Join(", ", typeInfo.Interfaces)}");

    var members = memberAnalysis.GetMembersPage(
        assemblyPath,
        sampleType,
        kinds: new HashSet<MemberKind> { MemberKind.Method },
        options: new MemberFilterOptions(),
        offset: 0,
        pageSize: 5);
    Console.WriteLine($"\n3. First {members.Items.Length} of {members.Total} public methods on {typeInfo.Name}:");
    foreach (var member in members.Items)
        Console.WriteLine($"   - {member.Signature}");
}

var hits = search.SearchMembers(assemblyPath, "GetTypeInfo", new SearchOptions(), offset: 0, pageSize: 5);
Console.WriteLine($"\n4. Search hits for 'GetTypeInfo' ({hits.Total} total):");
foreach (var hit in hits.Items)
    Console.WriteLine($"   - {hit.DeclaringType}.{hit.Name}: {hit.Signature}");

Console.WriteLine("\n=== Example Complete ===");
