using System.Reflection;
using System.Reflection.Metadata;
using System.Text.RegularExpressions;

namespace Sherlock.MCP.Runtime.FrameworkPatterns;

internal static partial class ControllerEndpointReader
{
    private const string MvcNamespace = "Microsoft.AspNetCore.Mvc";
    private const string MvcNamespacePrefix = "Microsoft.AspNetCore.Mvc.";
    private const string ControllerBaseType = "Microsoft.AspNetCore.Mvc.ControllerBase";
    private const string ControllerAttributeType = "Microsoft.AspNetCore.Mvc.ControllerAttribute";
    private const string ApiControllerAttributeType = "Microsoft.AspNetCore.Mvc.ApiControllerAttribute";
    private const string NonControllerAttributeType = "Microsoft.AspNetCore.Mvc.NonControllerAttribute";
    private const string NonActionAttributeType = "Microsoft.AspNetCore.Mvc.NonActionAttribute";
    private const string ActionNameAttributeType = "Microsoft.AspNetCore.Mvc.ActionNameAttribute";
    private const string AreaAttributeType = "Microsoft.AspNetCore.Mvc.AreaAttribute";
    private const string RouteAttributeType = "Microsoft.AspNetCore.Mvc.RouteAttribute";
    private const string AcceptVerbsAttributeType = "Microsoft.AspNetCore.Mvc.AcceptVerbsAttribute";
    private const string DisposableType = "System.IDisposable";
    private const string AsyncDisposableType = "System.IAsyncDisposable";

    [GeneratedRegex(@"^Microsoft\.AspNetCore\.Mvc\.Http(?<verb>Get|Post|Put|Delete|Patch|Head|Options)Attribute$")]
    private static partial Regex HttpVerbAttribute();

    [GeneratedRegex(@"\[(controller|action|area)\]", RegexOptions.IgnoreCase)]
    private static partial Regex RouteToken();

    private sealed record RouteSpec(string[] HttpMethods, string? Template);

    private readonly record struct ControllerInfo(bool IsController, string?[] ClassTemplates, string? Area);

    internal static bool ReferencesMvc(MetadataReader md)
    {
        var cmp = md.StringComparer;
        foreach (var handle in md.TypeReferences)
        {
            var ns = md.GetTypeReference(handle).Namespace;
            if (cmp.Equals(ns, MvcNamespace) || cmp.StartsWith(ns, MvcNamespacePrefix))
                return true;
        }

        foreach (var handle in md.TypeDefinitions)
        {
            var ns = md.GetTypeDefinition(handle).Namespace;
            if (cmp.Equals(ns, MvcNamespace) || cmp.StartsWith(ns, MvcNamespacePrefix))
                return true;
        }

        foreach (var handle in md.AssemblyReferences)
        {
            var name = md.GetAssemblyReference(handle).Name;
            if (cmp.Equals(name, MvcNamespace) || cmp.StartsWith(name, MvcNamespacePrefix))
                return true;
        }

        return false;
    }

    internal static bool IsController(Type type, bool allowPocoConvention = true) =>
        InspectController(type, allowPocoConvention).IsController;

    internal static IEnumerable<EndpointHit> ReadIfController(string assemblyPath, Type type, bool allowPocoConvention = true)
    {
        var info = InspectController(type, allowPocoConvention);
        if (!info.IsController) yield break;

        string controllerFullName;
        string? controllerMetadataName;
        try
        {
            controllerFullName = TypeNameFormatter.FriendlyFullName(type);
            controllerMetadataName = type.FullName;
        }
        catch
        {
            yield break;
        }

        var controllerName = TrimSuffix(type.Name, "Controller", StringComparison.OrdinalIgnoreCase);
        var interfaces = AssemblyScanner.GetInterfacesSafe(type);
        var implementsDisposable = interfaces.Any(i => i.FullName == DisposableType);
        var implementsAsyncDisposable = interfaces.Any(i => i.FullName == AsyncDisposableType);

        foreach (var action in Actions(type, implementsDisposable, implementsAsyncDisposable))
        {
            var attributes = Attributes(action);
            if (HasNonAction(action, attributes)) continue;

            var actionName = ResolveActionName(action, attributes) ?? TrimSuffix(action.Name, "Async");
            var area = FindArea(attributes) ?? info.Area;

            foreach (var spec in ActionRoutes(attributes, info.ClassTemplates))
            {
                yield return new EndpointHit(
                    AssemblyPath: assemblyPath,
                    Kind: "controller",
                    HttpMethods: spec.HttpMethods,
                    RouteTemplate: spec.Template is null ? null : ReplaceTokens(spec.Template, controllerName, actionName, area),
                    HandlerTypeFullName: controllerFullName,
                    HandlerMethod: action.Name,
                    RegisteredIn: null,
                    TypeMetadataName: controllerMetadataName);
            }
        }
    }

    private static ControllerInfo InspectController(Type type, bool allowPocoConvention)
    {
        if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
            return default;

        var isController = false;
        string?[]? classTemplates = null;
        string? classArea = null;

        for (Type? current = type; current is not null; current = SafeBaseType(current))
        {
            var fullName = SafeFullName(current);
            if (fullName == "System.Object") break;
            if (fullName == ControllerBaseType)
            {
                isController = true;
                break;
            }

            var attrs = Attributes(current);
            List<string?>? levelTemplates = null;

            for (var i = 0; i < attrs.Count; i++)
            {
                var attr = attrs[i];
                var name = AttributeName(attr);
                if (name is null) continue;

                switch (name)
                {
                    case NonControllerAttributeType:
                        return default;
                    case ControllerAttributeType:
                    case ApiControllerAttributeType:
                        isController = true;
                        break;
                    case RouteAttributeType when classTemplates is null:
                        levelTemplates ??= [];
                        levelTemplates.Add(NormalizeTilde(FirstStringArgument(attr) ?? NamedString(attr, "Template")));
                        break;
                    case AreaAttributeType when classArea is null:
                        classArea = FirstStringArgument(attr) ?? NamedString(attr, "RouteValue");
                        break;
                }
            }

            if (levelTemplates is not null)
                classTemplates = levelTemplates.ToArray();
        }

        if (!isController)
        {
            isController = allowPocoConvention &&
                           !IsMvcNamespace(SafeNamespace(type)) &&
                           type.Name.Length > "Controller".Length &&
                           type.Name.EndsWith("Controller", StringComparison.OrdinalIgnoreCase);
        }

        return isController
            ? new ControllerInfo(true, classTemplates ?? [null], classArea)
            : default;
    }

    private static IEnumerable<MethodInfo> Actions(Type controller, bool implementsDisposable, bool implementsAsyncDisposable)
    {
        MethodInfo[] methods;
        try { methods = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance); }
        catch { yield break; }

        foreach (var method in methods)
        {
            if (method.IsSpecialName || method.IsGenericMethodDefinition || method.IsAbstract) continue;
            var declaring = method.DeclaringType;
            if (declaring is null || SafeFullName(declaring) == "System.Object") continue;
            if (IsMvcNamespace(SafeNamespace(declaring))) continue;
            if (implementsDisposable && method.Name == "Dispose" && ParameterCountSafe(method) == 0) continue;
            if (implementsAsyncDisposable && method.Name == "DisposeAsync" && ParameterCountSafe(method) == 0) continue;
            yield return method;
        }
    }

    private static bool HasNonAction(MethodInfo method, IList<CustomAttributeData> ownAttributes)
    {
        if (HasAttribute(ownAttributes, NonActionAttributeType)) return true;

        foreach (var baseMethod in OverriddenBaseMethods(method))
        {
            if (HasAttribute(Attributes(baseMethod), NonActionAttributeType))
                return true;
        }

        return false;
    }

    private static string? ResolveActionName(MethodInfo method, IList<CustomAttributeData> ownAttributes)
    {
        if (FindActionName(ownAttributes) is { } own) return own;

        foreach (var baseMethod in OverriddenBaseMethods(method))
        {
            if (FindActionName(Attributes(baseMethod)) is { } inherited)
                return inherited;
        }

        return null;
    }

    private static IEnumerable<MethodInfo> OverriddenBaseMethods(MethodInfo method)
    {
        if (!method.IsVirtual || (method.Attributes & MethodAttributes.NewSlot) != 0)
            yield break;

        string[]? paramTypes = null;
        for (var baseType = SafeBaseType(method.DeclaringType); baseType is not null; baseType = SafeBaseType(baseType))
        {
            if (SafeFullName(baseType) == "System.Object") break;

            MethodInfo[] candidates;
            try
            {
                candidates = baseType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            }
            catch
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                if (!candidate.IsVirtual || candidate.Name != method.Name) continue;
                paramTypes ??= ParameterTypeNamesSafe(method);
                if (paramTypes is null) yield break;

                var candidateParams = ParameterTypeNamesSafe(candidate);
                if (candidateParams is not null && candidateParams.SequenceEqual(paramTypes, StringComparer.Ordinal))
                {
                    yield return candidate;
                    if ((candidate.Attributes & MethodAttributes.NewSlot) != 0) yield break;
                    break;
                }
            }
        }
    }

    private static IEnumerable<RouteSpec> ActionRoutes(IList<CustomAttributeData> attributes, string?[] classTemplates)
    {
        List<string?>? methodTemplates = null;
        List<RouteSpec>? templatedVerbs = null;
        List<RouteSpec>? untemplatedVerbs = null;

        for (var i = 0; i < attributes.Count; i++)
        {
            var attribute = attributes[i];
            var name = AttributeName(attribute);
            if (name is null) continue;

            if (name == RouteAttributeType)
            {
                methodTemplates ??= [];
                methodTemplates.Add(FirstStringArgument(attribute) ?? NamedString(attribute, "Template"));
                continue;
            }

            if (VerbRoute(attribute, name) is { } verbRoute)
            {
                if (verbRoute.Template is not null)
                {
                    templatedVerbs ??= [];
                    templatedVerbs.Add(verbRoute);
                }
                else
                {
                    untemplatedVerbs ??= [];
                    untemplatedVerbs.Add(verbRoute);
                }
            }
        }

        var actionSpecs = new List<RouteSpec>();
        if (templatedVerbs is not null)
            actionSpecs.AddRange(templatedVerbs);

        if (methodTemplates is not null)
        {
            if (untemplatedVerbs is not null)
            {
                foreach (var verb in untemplatedVerbs)
                {
                    foreach (var template in methodTemplates)
                        actionSpecs.Add(verb with { Template = template });
                }
            }
            else
            {
                foreach (var template in methodTemplates)
                    actionSpecs.Add(new RouteSpec([], template));
            }
        }
        else if (untemplatedVerbs is not null)
        {
            actionSpecs.AddRange(untemplatedVerbs);
        }
        else if (actionSpecs.Count == 0)
        {
            actionSpecs.Add(new RouteSpec([], null));
        }

        return actionSpecs.SelectMany(spec => IsAbsolute(spec.Template)
            ? [spec with { Template = NormalizeTilde(spec.Template) }]
            : classTemplates.Select(c => spec with { Template = Combine(c, spec.Template) }));
    }

    private static RouteSpec? VerbRoute(CustomAttributeData attribute, string name)
    {
        var verb = HttpVerbAttribute().Match(name);
        if (verb.Success)
            return new RouteSpec([verb.Groups["verb"].Value.ToUpperInvariant()], FirstStringArgument(attribute) ?? NamedString(attribute, "Template"));

        return name == AcceptVerbsAttributeType
            ? new RouteSpec(AcceptedVerbs(attribute), NamedString(attribute, "Route"))
            : null;
    }

    private static string[] AcceptedVerbs(CustomAttributeData attribute) =>
        attribute.ConstructorArguments
            .SelectMany(arg => arg.Value switch
            {
                string single => [single],
                IEnumerable<CustomAttributeTypedArgument> many => many.Select(m => m.Value as string).OfType<string>(),
                _ => []
            })
            .Select(v => v.ToUpperInvariant())
            .ToArray();

    private static bool IsAbsolute(string? template) =>
        template is not null && (template.StartsWith('/') || template.StartsWith("~/", StringComparison.Ordinal));

    private static string? NormalizeTilde(string? template) =>
        template is not null && template.StartsWith("~/", StringComparison.Ordinal) ? template[1..] : template;

    private static string? Combine(string? prefix, string? template)
    {
        if (string.IsNullOrEmpty(prefix)) return template;
        if (string.IsNullOrEmpty(template)) return prefix;
        return $"{prefix.TrimEnd('/')}/{template.TrimStart('/')}";
    }

    private static string ReplaceTokens(string template, string controllerName, string actionName, string? area) =>
        RouteToken().Replace(template, m => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "controller" => controllerName,
            "action" => actionName,
            "area" => area ?? m.Value,
            _ => m.Value
        });

    private static bool IsMvcNamespace(string? ns) =>
        ns is not null && (ns == MvcNamespace || ns.StartsWith(MvcNamespacePrefix, StringComparison.Ordinal));

    private static string TrimSuffix(string name, string suffix, StringComparison comparison = StringComparison.Ordinal) =>
        name.Length > suffix.Length && name.EndsWith(suffix, comparison) ? name[..^suffix.Length] : name;

    private static string? FindActionName(IList<CustomAttributeData> attributes)
    {
        for (var i = 0; i < attributes.Count; i++)
        {
            if (AttributeName(attributes[i]) == ActionNameAttributeType)
                return FirstStringArgument(attributes[i]) ?? NamedString(attributes[i], "Name");
        }
        return null;
    }

    private static string? FindArea(IList<CustomAttributeData> attributes)
    {
        for (var i = 0; i < attributes.Count; i++)
        {
            if (AttributeName(attributes[i]) == AreaAttributeType)
                return FirstStringArgument(attributes[i]) ?? NamedString(attributes[i], "RouteValue");
        }
        return null;
    }

    private static bool HasAttribute(IList<CustomAttributeData> attributes, string attributeFullName)
    {
        for (var i = 0; i < attributes.Count; i++)
        {
            if (AttributeName(attributes[i]) == attributeFullName) return true;
        }
        return false;
    }

    private static string? FirstStringArgument(CustomAttributeData attribute)
    {
        try { return attribute.ConstructorArguments.Select(a => a.Value).OfType<string>().FirstOrDefault(); }
        catch { return null; }
    }

    private static string? NamedString(CustomAttributeData attribute, string name)
    {
        try { return attribute.NamedArguments.FirstOrDefault(n => n.MemberName == name).TypedValue.Value as string; }
        catch { return null; }
    }

    private static string? AttributeName(CustomAttributeData attribute)
    {
        try { return attribute.AttributeType.FullName; }
        catch { return null; }
    }

    private static IList<CustomAttributeData> Attributes(MemberInfo member)
    {
        try { return member.GetCustomAttributesData(); }
        catch { return []; }
    }

    private static Type? SafeBaseType(Type? type)
    {
        if (type is null) return null;
        try { return type.BaseType; }
        catch { return null; }
    }

    private static string? SafeFullName(Type type)
    {
        try { return type.FullName; }
        catch { return null; }
    }

    private static string? SafeNamespace(Type type)
    {
        try { return type.Namespace; }
        catch { return null; }
    }

    private static int ParameterCountSafe(MethodInfo method)
    {
        try { return method.GetParameters().Length; }
        catch { return -1; }
    }

    private static string[]? ParameterTypeNamesSafe(MethodInfo method)
    {
        try
        {
            var parameters = method.GetParameters();
            var names = new string[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
                names[i] = TypeNameFormatter.FriendlyFullName(parameters[i].ParameterType);
            return names;
        }
        catch
        {
            return null;
        }
    }
}
