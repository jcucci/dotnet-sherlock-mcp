using System.Collections.ObjectModel;
using System.Reflection;

namespace Sherlock.MCP.Runtime;

public static class CompilerTypeShapes
{
    private const string UnionAttribute = "System.Runtime.CompilerServices.UnionAttribute";
    private const string IsClosedTypeAttribute = "System.Runtime.CompilerServices.IsClosedTypeAttribute";
    private const string DerivedTypesArgument = "DerivedTypes";

    public static Type[]? UnionCases(Type type) =>
        UnionCases(type, AttributeUtils.GetCustomAttributesDataSafe(type));

    internal static Type[]? UnionCases(Type type, IReadOnlyList<CustomAttributeData> attributes)
    {
        if (AttributeUtils.FindAttribute(attributes, UnionAttribute) == null) return null;
        return Safe(() => type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Select(constructor => constructor.GetParameters())
            .Where(parameters => parameters.Length == 1)
            .Select(parameters => parameters[0].ParameterType)
            .Distinct()
            .ToArray());
    }

    public static Type[]? ClosedDerivedTypes(Type type) =>
        ClosedDerivedTypes(AttributeUtils.GetCustomAttributesDataSafe(type));

    internal static Type[]? ClosedDerivedTypes(IReadOnlyList<CustomAttributeData> attributes)
    {
        var attribute = AttributeUtils.FindAttribute(attributes, IsClosedTypeAttribute);
        if (attribute == null) return null;

        return Safe(() => attribute.NamedArguments
            .Where(argument => argument.MemberName == DerivedTypesArgument)
            .Select(argument => argument.TypedValue.Value)
            .OfType<ReadOnlyCollection<CustomAttributeTypedArgument>>()
            .SelectMany(values => values.Select(value => value.Value).OfType<Type>())
            .Distinct()
            .ToArray());
    }

    internal static bool HasUnionAttribute(IReadOnlyList<CustomAttributeData> attributes) =>
        AttributeUtils.FindAttribute(attributes, UnionAttribute) != null;

    internal static bool HasClosedAttribute(IReadOnlyList<CustomAttributeData> attributes) =>
        AttributeUtils.FindAttribute(attributes, IsClosedTypeAttribute) != null;

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException)
        {
            return null;
        }
    }
}
