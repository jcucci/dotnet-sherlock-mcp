using System.Reflection;
using System.Runtime.CompilerServices;
using Sherlock.MCP.Runtime.Contracts.TypeAnalysis;

namespace Sherlock.MCP.Runtime;

public static class AttributeUtils
{
    private sealed record AttributeUsageEntry(bool AllowMultiple, AttributeTargets ValidOn);

    private static readonly ConditionalWeakTable<Type, AttributeUsageEntry> UsageCache = new();

    public static AttributeInfo[] FromMember(MemberInfo member) =>
        ConvertAll(GetCustomAttributesDataSafe(member));

    public static AttributeInfo[] FromParameter(ParameterInfo parameter) =>
        ConvertAll(GetCustomAttributesDataSafe(parameter));

    public static AttributeInfo[] FromAssembly(Assembly assembly) =>
        ConvertAll(GetCustomAttributesDataSafe(assembly));

    public static AttributeInfo[] ConvertAll(IEnumerable<CustomAttributeData> attributes)
    {
        var results = new List<AttributeInfo>();
        foreach (var attribute in attributes)
        {
            try
            {
                results.Add(Convert(attribute));
            }
            catch
            {
            }
        }
        return results.ToArray();
    }

    internal static IReadOnlyList<CustomAttributeData> GetCustomAttributesDataSafe(MemberInfo member)
    {
        try
        {
            var data = member.GetCustomAttributesData();
            return data as IReadOnlyList<CustomAttributeData> ?? data.ToArray();
        }
        catch
        {
            return Array.Empty<CustomAttributeData>();
        }
    }

    internal static IReadOnlyList<CustomAttributeData> GetCustomAttributesDataSafe(ParameterInfo parameter)
    {
        try
        {
            var data = parameter.GetCustomAttributesData();
            return data as IReadOnlyList<CustomAttributeData> ?? data.ToArray();
        }
        catch
        {
            return Array.Empty<CustomAttributeData>();
        }
    }

    internal static IReadOnlyList<CustomAttributeData> GetCustomAttributesDataSafe(Assembly assembly)
    {
        try
        {
            var data = assembly.GetCustomAttributesData();
            return data as IReadOnlyList<CustomAttributeData> ?? data.ToArray();
        }
        catch
        {
            return Array.Empty<CustomAttributeData>();
        }
    }

    internal static bool HasAttribute(MemberInfo member, string fullName) =>
        FindAttribute(GetCustomAttributesDataSafe(member), fullName) != null;

    internal static bool HasAnyAttribute(IReadOnlyList<CustomAttributeData> attributes, params ReadOnlySpan<string> fullNames)
    {
        foreach (var attribute in attributes)
        {
            try
            {
                var name = attribute.AttributeType.FullName;
                if (name == null) continue;
                foreach (var target in fullNames)
                    if (name == target) return true;
            }
            catch
            {
            }
        }
        return false;
    }

    internal static bool HasAttributeMatch(MemberInfo member, string filter, StringComparison comparison)
    {
        foreach (var attribute in GetCustomAttributesDataSafe(member))
        {
            try
            {
                var name = attribute.AttributeType.FullName ?? attribute.AttributeType.Name;
                if (name.Contains(filter, comparison)) return true;
            }
            catch
            {
            }
        }
        return false;
    }

    internal static CustomAttributeData? FindAttribute(IReadOnlyList<CustomAttributeData> attributes, string fullName)
    {
        foreach (var attribute in attributes)
        {
            try
            {
                if (attribute.AttributeType.FullName == fullName)
                    return attribute;
            }
            catch
            {
            }
        }
        return null;
    }

    public static AttributeInfo Convert(CustomAttributeData attributeData)
    {
        var constructorArgs = attributeData.ConstructorArguments
            .Select(arg => ProjectValue(arg.Value))
            .ToArray();

        var namedArgs = attributeData.NamedArguments
            .ToDictionary(
                arg => arg.MemberName,
                arg => ProjectValue(arg.TypedValue.Value)
            );

        var attributeType = attributeData.AttributeType;
        var (allowMultiple, validOn) = ReadAttributeUsage(attributeType);

        return new AttributeInfo(
            AttributeType: attributeType.FullName ?? attributeType.Name,
            ConstructorArguments: constructorArgs,
            NamedArguments: namedArgs,
            AllowMultiple: allowMultiple,
            ValidOn: validOn
        );
    }

    private static object? ProjectValue(object? raw) => raw switch
    {
        null => null,
        Type t => new TypeRef(t.FullName ?? t.Name, t.Assembly.GetName().Name),
        IReadOnlyCollection<CustomAttributeTypedArgument> elems
            => elems.Select(e => ProjectValue(e.Value)).ToArray(),
        _ => raw
    };

    private static (bool AllowMultiple, AttributeTargets ValidOn) ReadAttributeUsage(Type attributeType)
    {
        var entry = UsageCache.GetValue(attributeType, static type => ComputeAttributeUsage(type));
        return (entry.AllowMultiple, entry.ValidOn);
    }

    private static AttributeUsageEntry ComputeAttributeUsage(Type attributeType)
    {
        var current = attributeType;
        for (var depth = 0; current != null && depth < 64; depth++, current = SafeBaseType(current))
        {
            if (current.FullName is "System.Attribute" or "System.Object")
                break;

            var usage = FindAttribute(GetCustomAttributesDataSafe(current), "System.AttributeUsageAttribute");
            if (usage == null) continue;

            try
            {
                var validOn = AttributeTargets.All;
                if (usage.ConstructorArguments.Count > 0)
                {
                    var value = usage.ConstructorArguments[0].Value;
                    if (value is AttributeTargets targets)
                    {
                        validOn = targets;
                    }
                    else if (value is byte or sbyte or short or ushort or int or uint or long or ulong)
                    {
                        validOn = (AttributeTargets)System.Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                var allowMultiple = false;
                foreach (var named in usage.NamedArguments)
                {
                    if (named.MemberName == "AllowMultiple" && named.TypedValue.Value is bool b)
                    {
                        allowMultiple = b;
                        break;
                    }
                }

                return new AttributeUsageEntry(allowMultiple, validOn);
            }
            catch
            {
                return new AttributeUsageEntry(false, AttributeTargets.All);
            }
        }

        return new AttributeUsageEntry(false, AttributeTargets.All);
    }

    private static Type? SafeBaseType(Type type)
    {
        try { return type.BaseType; }
        catch { return null; }
    }
}
