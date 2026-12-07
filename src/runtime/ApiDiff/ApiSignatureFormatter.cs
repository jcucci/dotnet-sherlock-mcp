using System.Reflection;
using System.Text;

namespace Sherlock.MCP.Runtime.ApiDiff;

internal static class ApiSignatureFormatter
{
    public static string FormatMember(ApiMemberSurface member)
    {
        if (member.Extension?.Skeleton is MethodInfo methodSkeleton)
            return member.Extension.Qualify(FormatMethod(methodSkeleton));
        if (member.Extension?.Skeleton is PropertyInfo propertySkeleton)
            return member.Extension.Qualify(FormatProperty(propertySkeleton, member.IsRequired));

        return member.Source switch
        {
            ConstructorInfo constructor => FormatConstructor(constructor),
            MethodInfo method => FormatMethod(method),
            PropertyInfo property => FormatProperty(property, member.IsRequired),
            FieldInfo field => FormatField(field, member.IsConst, member.IsRequired),
            EventInfo eventInfo => FormatEvent(eventInfo),
            _ => member.Name
        };
    }

    public static string? FormatValueType(ApiMemberSurface member)
    {
        var display = member.Source switch
        {
            MethodInfo method => SafeFriendlyTypeName(() => method.ReturnType),
            PropertyInfo property => SafeFriendlyTypeName(() => property.PropertyType),
            FieldInfo field => SafeFriendlyTypeName(() => field.FieldType),
            EventInfo eventInfo => SafeFriendlyTypeName(() => eventInfo.EventHandlerType),
            _ => null
        };
        if (display == null) return null;
        return member.Extension != null ? member.Extension.Normalize(display) : display;
    }

    public static string FormatExtensionReceiver(ApiMemberSurface member) =>
        member.Extension != null
            ? SafeFriendlyTypeName(() => member.Extension.Receiver.DisplayType)
            : member.ExtensionReceiver ?? string.Empty;

    private static string FormatConstructor(ConstructorInfo constructor)
    {
        var sb = new StringBuilder();
        sb.Append(AccessModifier(constructor));
        sb.Append(' ');
        if (constructor.IsStatic) sb.Append("static ");
        var typeName = constructor.DeclaringType?.Name ?? "Constructor";
        var tick = typeName.IndexOf('`');
        if (tick > 0) typeName = typeName[..tick];
        sb.Append(typeName);
        sb.Append('(');
        AppendParameters(sb, SafeParameters(() => constructor.GetParameters()));
        sb.Append(')');
        return sb.ToString();
    }

    private static string FormatMethod(MethodInfo method)
    {
        var sb = new StringBuilder();
        var onInterface = method.DeclaringType?.IsInterface == true;
        var suppressPublic = onInterface && method.IsPublic;
        var suppressImplicitAbstractVirtual = onInterface && !method.IsStatic;
        if (!suppressPublic)
        {
            sb.Append(AccessModifier(method));
            sb.Append(' ');
        }
        if (method.IsStatic) sb.Append("static ");
        AppendInheritanceModifiers(sb, method, suppressImplicitAbstractVirtual);
        sb.Append(SafeFriendlyTypeName(() => method.ReturnType));
        sb.Append(' ');
        sb.Append(method.Name);
        if (method.IsGenericMethodDefinition)
        {
            var genericNames = SafeGenericNames(method);
            if (genericNames.Length > 0)
            {
                sb.Append('<');
                sb.Append(string.Join(", ", genericNames));
                sb.Append('>');
            }
        }
        sb.Append('(');
        AppendParameters(sb, SafeParameters(() => method.GetParameters()));
        sb.Append(')');
        return sb.ToString();
    }

    private static string FormatProperty(PropertyInfo property, bool isRequired)
    {
        var sb = new StringBuilder();
        var onInterface = property.DeclaringType?.IsInterface == true;
        var getMethod = property.GetGetMethod(true);
        var setMethod = property.GetSetMethod(true);
        var primary = SelectMostAccessible(getMethod, setMethod);
        if (primary != null)
        {
            var suppressPublic = onInterface && primary.IsPublic;
            var suppressImplicitAbstractVirtual = onInterface && !primary.IsStatic;
            if (!suppressPublic)
            {
                sb.Append(AccessModifier(primary));
                sb.Append(' ');
            }
            if (primary.IsStatic) sb.Append("static ");
            AppendInheritanceModifiers(sb, primary, suppressImplicitAbstractVirtual);
        }
        if (isRequired) sb.Append("required ");
        sb.Append(SafeFriendlyTypeName(() => property.PropertyType));
        sb.Append(' ');
        var indexerParams = SafeParameters(() => property.GetIndexParameters());
        if (indexerParams.Length > 0)
        {
            sb.Append("this[");
            AppendParameters(sb, indexerParams);
            sb.Append(']');
        }
        else
        {
            sb.Append(property.Name);
        }
        sb.Append(" { ");
        if (property.CanRead) sb.Append("get; ");
        if (property.CanWrite) sb.Append(setMethod != null && ApiSurfaceReader.IsInitAccessorSafe(setMethod) ? "init; " : "set; ");
        sb.Append('}');
        return sb.ToString();
    }

    private static string FormatField(FieldInfo field, bool isConst, bool isRequired)
    {
        var sb = new StringBuilder();
        sb.Append(AccessModifier(field));
        sb.Append(' ');
        if (field.IsStatic) sb.Append("static ");
        if (isConst) sb.Append("const ");
        else if (field.IsInitOnly) sb.Append("readonly ");
        if (IsVolatileField(field)) sb.Append("volatile ");
        if (isRequired) sb.Append("required ");
        sb.Append(SafeFriendlyTypeName(() => field.FieldType));
        sb.Append(' ');
        sb.Append(field.Name);
        return sb.ToString();
    }

    private static string FormatEvent(EventInfo eventInfo)
    {
        var sb = new StringBuilder();
        var onInterface = eventInfo.DeclaringType?.IsInterface == true;
        var primary = SelectMostAccessible(eventInfo.GetAddMethod(true), eventInfo.GetRemoveMethod(true));
        if (primary != null)
        {
            var suppressPublic = onInterface && primary.IsPublic;
            var suppressImplicitAbstractVirtual = onInterface && !primary.IsStatic;
            if (!suppressPublic)
            {
                sb.Append(AccessModifier(primary));
                sb.Append(' ');
            }
            if (primary.IsStatic) sb.Append("static ");
            AppendInheritanceModifiers(sb, primary, suppressImplicitAbstractVirtual);
        }
        sb.Append("event ");
        sb.Append(SafeFriendlyTypeName(() => eventInfo.EventHandlerType));
        sb.Append(' ');
        sb.Append(eventInfo.Name);
        return sb.ToString();
    }

    private static void AppendParameters(StringBuilder sb, ParameterInfo[] parameters)
    {
        for (var i = 0; i < parameters.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            var p = parameters[i];
            var parsed = SafeReadParameter(p, isLast: i == parameters.Length - 1);
            if (parsed.Modifier.Length > 0)
            {
                sb.Append(parsed.Modifier);
                sb.Append(' ');
            }
            if (parsed.IsParams) sb.Append("params ");
            sb.Append(SafeParameterTypeName(p));
            sb.Append(' ');
            sb.Append(parsed.Name);
            if (parsed.IsOptional && parsed.DefaultValue != null)
            {
                sb.Append(" = ");
                sb.Append(parsed.DefaultValue);
            }
        }
    }

    private static void AppendInheritanceModifiers(StringBuilder sb, MethodBase method, bool suppressImplicitAbstractVirtual)
    {
        var isOverride = method is MethodInfo info && info.IsVirtual && (info.Attributes & MethodAttributes.NewSlot) == 0;
        var isSealed = isOverride && method.IsFinal;
        if (method.IsAbstract && !suppressImplicitAbstractVirtual)
        {
            sb.Append("abstract ");
            if (isOverride) sb.Append("override ");
        }
        else if (isSealed)
        {
            sb.Append("sealed override ");
        }
        else if (isOverride)
        {
            sb.Append("override ");
        }
        else if (method.IsVirtual && !method.IsFinal && !suppressImplicitAbstractVirtual)
        {
            sb.Append("virtual ");
        }
    }

    internal static MethodInfo? SelectMostAccessible(MethodInfo? first, MethodInfo? second)
    {
        if (first == null) return second;
        if (second == null) return first;
        return AccessibilityRank(second) > AccessibilityRank(first) ? second : first;
    }

    private static int AccessibilityRank(MethodBase method) => method switch
    {
        { IsPublic: true } => 5,
        { IsFamilyOrAssembly: true } => 4,
        { IsFamily: true } or { IsAssembly: true } => 3,
        { IsFamilyAndAssembly: true } => 2,
        { IsPrivate: true } => 1,
        _ => 0
    };

    private static string AccessModifier(MemberInfo member) => member switch
    {
        MethodBase m when m.IsPublic => "public",
        MethodBase m when m.IsPrivate => "private",
        MethodBase m when m.IsFamily => "protected",
        MethodBase m when m.IsAssembly => "internal",
        MethodBase m when m.IsFamilyOrAssembly => "protected internal",
        MethodBase m when m.IsFamilyAndAssembly => "private protected",
        FieldInfo f when f.IsPublic => "public",
        FieldInfo f when f.IsPrivate => "private",
        FieldInfo f when f.IsFamily => "protected",
        FieldInfo f when f.IsAssembly => "internal",
        FieldInfo f when f.IsFamilyOrAssembly => "protected internal",
        FieldInfo f when f.IsFamilyAndAssembly => "private protected",
        _ => "private"
    };

    private static bool IsVolatileField(FieldInfo field)
    {
        try
        {
            return field.GetRequiredCustomModifiers().Any(m => m.FullName == "System.Runtime.CompilerServices.IsVolatile");
        }
        catch
        {
            return false;
        }
    }

    private static ApiParameter SafeReadParameter(ParameterInfo parameter, bool isLast)
    {
        try
        {
            return ApiSurfaceReader.ReadParameter(parameter, isLast);
        }
        catch
        {
            return new ApiParameter(parameter.Name ?? "param", string.Empty, false, false, null);
        }
    }

    private static ParameterInfo[] SafeParameters(Func<ParameterInfo[]> read)
    {
        try { return read(); }
        catch { return []; }
    }

    private static string[] SafeGenericNames(MethodInfo method)
    {
        try { return method.GetGenericArguments().Select(t => t.Name).ToArray(); }
        catch { return []; }
    }

    private static string SafeParameterTypeName(ParameterInfo parameter)
    {
        try
        {
            var type = parameter.ParameterType;
            var display = type.IsByRef ? type.GetElementType() ?? type : type;
            return TypeNameFormatter.FriendlyName(display);
        }
        catch
        {
            return "?";
        }
    }

    private static string SafeFriendlyTypeName(Func<Type?> getType)
    {
        try
        {
            var type = getType();
            return type != null ? TypeNameFormatter.FriendlyName(type) : "?";
        }
        catch
        {
            return "?";
        }
    }
}
