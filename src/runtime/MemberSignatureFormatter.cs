using System.Reflection;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Runtime;

internal static class MemberSignatureFormatter
{
    public static string FormatMethod(MethodBase method)
    {
        string ret;
        try { ret = method is MethodInfo mi ? TypeNameFormatter.FriendlyName(mi.ReturnType) : "void"; }
        catch { ret = "?"; }

        return $"{ret} {method.Name}({FormatParameters(SafeParameters(method))})";
    }

    public static string FormatConstructor(ConstructorInfo ctor, bool includeStaticModifier = false)
    {
        var prefix = includeStaticModifier && ctor.IsStatic ? "static " : string.Empty;
        return $"{prefix}{SimpleConstructorName(ctor)}({FormatParameters(SafeParameters(ctor))})";
    }

    public static string FormatConstructor(Type declaringType, ParameterInfo[] parameters) =>
        $"{TypeNameFormatter.FriendlyName(declaringType)}({FormatParameters(parameters)})";

    public static string FormatProperty(PropertyInfo property)
    {
        var type = SafeFriendlyName(() => property.PropertyType);
        var indexParameters = SafeIndexParameters(property);
        return indexParameters.Length == 0
            ? $"{type} {property.Name}"
            : $"{type} this[{FormatParameters(indexParameters)}]";
    }

    public static string FormatField(FieldInfo field) =>
        $"{SafeFriendlyName(() => field.FieldType)} {field.Name}";

    public static string FormatEvent(EventInfo evt) =>
        $"event {SafeFriendlyName(() => evt.EventHandlerType)} {evt.Name}";

    public static string FormatExtension(ExtensionMember extension) =>
        extension.Qualify(extension.Skeleton is MethodInfo method
            ? FormatMethod(method)
            : FormatProperty((PropertyInfo)extension.Skeleton));

    public static string FormatType(Type type)
    {
        var keyword = type.IsInterface ? "interface"
            : type.IsEnum ? "enum"
            : IsDelegate(type) ? "delegate"
            : type.IsValueType ? "struct"
            : "class";
        return $"{keyword} {TypeNameFormatter.FriendlyFullName(type)}";
    }

    public static string FormatParameters(ParameterInfo[] parameters)
    {
        if (parameters.Length == 0) return string.Empty;
        return string.Join(", ", parameters.Select(p => $"{SafeFriendlyName(() => p.ParameterType)} {p.Name}"));
    }

    private static ParameterInfo[] SafeParameters(MethodBase method)
    {
        try { return method.GetParameters(); }
        catch { return []; }
    }

    private static ParameterInfo[] SafeIndexParameters(PropertyInfo property)
    {
        try { return property.GetIndexParameters(); }
        catch { return []; }
    }

    private static string SimpleConstructorName(ConstructorInfo ctor)
    {
        var name = ctor.DeclaringType?.Name ?? ctor.Name;
        var tick = name.IndexOf('`');
        return tick > 0 ? name[..tick] : name;
    }

    private static string SafeFriendlyName(Func<Type?> getter)
    {
        try { return getter() is { } type ? TypeNameFormatter.FriendlyName(type) : "?"; }
        catch { return "?"; }
    }

    private static bool IsDelegate(Type type)
    {
        try
        {
            var baseFullName = type.BaseType?.FullName;
            return baseFullName == "System.MulticastDelegate"
                || (baseFullName == "System.Delegate" && type.FullName != "System.MulticastDelegate");
        }
        catch
        {
            return false;
        }
    }
}
