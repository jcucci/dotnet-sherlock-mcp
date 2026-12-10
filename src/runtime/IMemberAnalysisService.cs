using System.Reflection;

using Sherlock.MCP.Runtime.Contracts.Common;
using Sherlock.MCP.Runtime.Contracts.MemberAnalysis;

namespace Sherlock.MCP.Runtime;

public interface IMemberAnalysisService
{
    public MemberInfo[] GetAllMembers(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null);
    public MethodDetails[] GetMethods(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null);
    public PropertyDetails[] GetProperties(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null);
    public FieldDetails[] GetFields(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null);
    public EventDetails[] GetEvents(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null);
    public ConstructorDetails[] GetConstructors(string assemblyPath, string typeName, MemberFilterOptions? options = null, IReadOnlyList<string>? additionalSearchDirectories = null);
    public PagedResult<MethodDetails> GetMethodsPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null);
    public PagedResult<PropertyDetails> GetPropertiesPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null);
    public PagedResult<FieldDetails> GetFieldsPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null);
    public PagedResult<EventDetails> GetEventsPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null);
    public PagedResult<ConstructorDetails> GetConstructorsPage(string assemblyPath, string typeName, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null);
    public TypeMembersPage GetMembersPage(string assemblyPath, string typeName, IReadOnlySet<MemberKind>? kinds, MemberFilterOptions? options, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null);
}

