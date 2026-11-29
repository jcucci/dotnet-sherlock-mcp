using System.Collections.ObjectModel;
using System.Reflection;

namespace Sherlock.MCP.Runtime;

public static class CompilerTypeShapes
{
    private const string UnionAttribute = "System.Runtime.CompilerServices.UnionAttribute";
    private const string IsClosedTypeAttribute = "System.Runtime.CompilerServices.IsClosedTypeAttribute";
    private const string DerivedTypesArgument = "DerivedTypes";

    public static Type[]? UnionCases(Type type)
    {
        if (FindAttribute(type, UnionAttribute) == null) return null;
        return Safe(() => type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Select(constructor => constructor.GetParameters())
            .Where(parameters => parameters.Length == 1)
            .Select(parameters => parameters[0].ParameterType)
            .Distinct()
            .ToArray());
    }

    public static Type[]? ClosedDerivedTypes(Type type) =>
        FindAttribute(type, IsClosedTypeAttribute)?.NamedArguments
            .Where(argument => argument.MemberName == DerivedTypesArgument)
            .Select(argument => argument.TypedValue.Value)
            .OfType<ReadOnlyCollection<CustomAttributeTypedArgument>>()
            .SelectMany(values => values.Select(value => value.Value).OfType<Type>())
            .ToArray();

    private static CustomAttributeData? FindAttribute(Type type, string attributeName) =>
        Safe(() => type.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType.FullName == attributeName));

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
