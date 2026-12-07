using System.Reflection;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Runtime.ApiDiff;

internal static class ApiVisibility
{
    public const int None = 0;
    public const int Protected = 1;
    public const int Public = 2;

    public static string Name(int visibility) => visibility == Public ? "public" : "protected";
}

internal enum ApiExtensionKind
{
    None,
    Instance,
    Static
}

internal sealed record ApiGenericVariance(string Name, string Variance);

internal sealed record ApiTypeSurface(
    string Key,
    string DisplayName,
    string Kind,
    int Visibility,
    bool IsSealed,
    bool IsAbstract,
    bool IsStatic,
    bool IsExtensible,
    bool ExposesProtected,
    bool HasPublicConstructor,
    bool HasRequiredMembers,
    bool IsRefStruct,
    bool IsReadOnlyStruct,
    string? EnumUnderlyingType,
    string? EnumUnderlyingTypeDisplay,
    IReadOnlyList<ApiTypeReference>? UnionCases,
    IReadOnlyList<ApiTypeReference>? ClosedDerivedTypes,
    IReadOnlyList<string>? BaseTypes,
    IReadOnlyList<string>? Interfaces,
    IReadOnlyDictionary<string, string> Constraints,
    IReadOnlyDictionary<string, string> AllowByRefLike,
    IReadOnlyDictionary<int, ApiGenericVariance> GenericVariances,
    string Signature,
    IReadOnlyDictionary<string, ApiMemberSurface>? Members,
    Lazy<IReadOnlyDictionary<string, ApiInheritedMember>?> LazyInheritedMembers)
{
    public bool IsClosed => ClosedDerivedTypes != null;

    public IReadOnlyDictionary<string, ApiInheritedMember>? InheritedMembers => LazyInheritedMembers.Value;
}

internal sealed record ApiTypeReference(string Identity, string Display);

internal sealed record ApiInheritedMember(
    string Kind,
    int Visibility,
    string? ValueType,
    bool IsStatic,
    bool IsVirtual,
    bool IsAbstract,
    bool IsOverride,
    bool IsReadOnly,
    bool IsConst,
    bool IsRequired,
    int GetterVisibility,
    int SetterVisibility,
    bool IsInitOnly,
    IReadOnlyList<ApiParameter> Parameters,
    IReadOnlyDictionary<string, string>? Constraints,
    IReadOnlyDictionary<string, string>? AllowByRefLike);

internal sealed record ApiMemberSurface(
    string Identity,
    string Kind,
    string Name,
    MemberInfo Source,
    ExtensionMember? Extension,
    int Visibility,
    string? ValueType,
    bool IsStatic,
    bool IsVirtual,
    bool IsAbstract,
    bool IsOverride,
    bool IsSealed,
    bool IsReadOnly,
    bool IsConst,
    bool IsRequired,
    bool SetsRequiredMembers,
    string? ConstantValue,
    int GetterVisibility,
    int SetterVisibility,
    bool IsInitOnly,
    ApiExtensionKind ExtensionKind,
    string? ExtensionReceiver,
    string? ReceiverModifier,
    IReadOnlyList<ApiParameter> Parameters,
    IReadOnlyDictionary<string, string>? Constraints = null,
    IReadOnlyDictionary<string, string>? AllowByRefLike = null)
{
    public string FormatSignature() => ApiSignatureFormatter.FormatMember(this);

    public string? FormatValueTypeDisplay() => ApiSignatureFormatter.FormatValueType(this);

    public string FormatExtensionReceiverDisplay() => ApiSignatureFormatter.FormatExtensionReceiver(this);
}

internal sealed record ApiParameter(string Name, string Modifier, bool IsParams, bool IsOptional, string? DefaultValue);
