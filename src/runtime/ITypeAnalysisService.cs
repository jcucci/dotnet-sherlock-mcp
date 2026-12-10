using Sherlock.MCP.Runtime.Contracts.Common;
using TypeAnalysisInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo;
using TypeAnalysisSummary = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeSummary;
using TypeAnalysisHierarchy = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeHierarchy;
using TypeAnalysisGenericTypeInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.GenericTypeInfo;
using TypeAnalysisAttributeInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.AttributeInfo;

namespace Sherlock.MCP.Runtime;

public interface ITypeAnalysisService
{
    public TypeAnalysisInfo GetTypeInfo(Type type);
    public TypeAnalysisInfo? GetTypeInfo(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null);
    public TypeAnalysisHierarchy GetTypeHierarchy(Type type);
    public TypeAnalysisHierarchy? GetTypeHierarchy(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null);
    public TypeAnalysisGenericTypeInfo GetGenericTypeInfo(Type type);
    public TypeAnalysisGenericTypeInfo? GetGenericTypeInfo(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null);
    public TypeAnalysisAttributeInfo[] GetTypeAttributes(Type type);
    public (string TypeFullName, TypeAnalysisAttributeInfo[] Attributes)? GetTypeAttributes(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null);
    public TypeAnalysisInfo[] GetNestedTypes(Type parentType);
    public (string TypeFullName, TypeAnalysisInfo[] NestedTypes)? GetNestedTypes(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null);
    public TypeAnalysisInfo[] GetTypesFromAssembly(string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null);
    public PagedResult<TypeAnalysisSummary> GetTypeSummariesPage(string assemblyPath, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null);
    public PagedResult<TypeAnalysisInfo> GetTypesPage(string assemblyPath, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null);
}

