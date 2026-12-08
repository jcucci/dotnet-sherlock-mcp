using System.Reflection.Metadata;
using System.Text.RegularExpressions;
using Sherlock.MCP.Runtime.Il;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime.FrameworkPatterns;

internal static partial class MinimalApiDetector
{
    internal const IlCallSiteWalker.OperandCapture Capture =
        IlCallSiteWalker.OperandCapture.Strings | IlCallSiteWalker.OperandCapture.Functions;

    [GeneratedRegex(@"^Map(?<verb>Get|Post|Put|Delete|Patch|Methods|Group|Fallback)?\d*$")]
    private static partial Regex MapMethod();

    internal static bool MayContainEndpoints(MetadataReader md)
    {
        foreach (var handle in md.TypeReferences)
        {
            if (IsRouteBuilderTypeName(md.GetString(md.GetTypeReference(handle).Name)))
                return true;
        }

        foreach (var handle in md.TypeDefinitions)
        {
            if (IsRouteBuilderTypeName(md.GetString(md.GetTypeDefinition(handle).Name)))
                return true;
        }

        return false;
    }

    internal static bool IsCandidateTarget(ResolvedMember target) =>
        IsRouteBuilderExtension(target.DeclaringType) && MapMethod().IsMatch(target.MemberName);

    internal static EndpointHit? Detect(string assemblyPath, MetadataReaderLease metadata, IlCallSiteWalker.CallSite site)
    {
        if (!IsRouteBuilderExtension(site.Target.DeclaringType)) return null;

        var match = MapMethod().Match(site.Target.MemberName);
        if (!match.Success) return null;

        var verb = match.Groups["verb"].Value;
        var isGroup = verb == "Group";
        var parameters = IlCallSiteWalker.ParameterTypes(metadata, site.Token);

        var routeIndex = FindRouteParameterIndex(parameters);
        var routeTemplate = routeIndex >= 0 ? site.ResolveString(metadata, routeIndex) : null;
        var httpMethods = HttpMethods(verb, metadata, site, parameters, routeIndex);

        (string TypeName, string MethodName)? handler = null;
        var isLocalHandler = false;
        if (!isGroup && FindHandler(metadata, site) is { } resolved)
        {
            handler = IlCallSiteWalker.UserFacingCaller(resolved.Member.DeclaringType, resolved.Member.MemberName);
            isLocalHandler = resolved.IsLocal;
        }

        return new EndpointHit(
            AssemblyPath: assemblyPath,
            Kind: isGroup ? "minimalApiGroup" : "minimalApi",
            HttpMethods: httpMethods,
            RouteTemplate: routeTemplate,
            HandlerTypeFullName: handler?.TypeName,
            HandlerMethod: handler?.MethodName,
            RegisteredIn: $"{site.CallerType}.{site.CallerMethod}",
            TypeMetadataName: isLocalHandler && handler is not null ? handler.Value.TypeName : site.CallerType);
    }

    private static bool IsRouteBuilderTypeName(string typeName) =>
        typeName.EndsWith("EndpointRouteBuilderExtensions", StringComparison.Ordinal) ||
        typeName.Contains("GeneratedRouteBuilderExtensions", StringComparison.Ordinal);

    private static bool IsRouteBuilderExtension(string declaringType) =>
        declaringType.EndsWith("EndpointRouteBuilderExtensions", StringComparison.Ordinal) ||
        declaringType.Contains("GeneratedRouteBuilderExtensions", StringComparison.Ordinal);

    private static int FindRouteParameterIndex(IReadOnlyList<string> parameters)
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            if (parameters[i] == "System.String") return i;
        }
        return -1;
    }

    private static string[] HttpMethods(
        string verb, MetadataReaderLease metadata, IlCallSiteWalker.CallSite site, IReadOnlyList<string> parameters, int routeIndex) =>
        verb switch
        {
            "" or "Group" or "Fallback" => [],
            "Methods" => ResolveMethodsArgument(metadata, site, parameters, routeIndex),
            _ => [verb.ToUpperInvariant()]
        };

    private static string[] ResolveMethodsArgument(
        MetadataReaderLease metadata, IlCallSiteWalker.CallSite site, IReadOnlyList<string> parameters, int routeIndex)
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            if (i == routeIndex) continue;
            if (!parameters[i].Contains("System.String", StringComparison.Ordinal)) continue;
            return site.ResolveStringArray(metadata, i).Select(s => s.ToUpperInvariant()).ToArray();
        }

        return [];
    }

    private static (ResolvedMember Member, bool IsLocal)? FindHandler(MetadataReaderLease metadata, IlCallSiteWalker.CallSite site)
    {
        for (var i = site.ArgumentCount - 1; i >= 0; i--)
        {
            if (site.ResolveFunction(metadata, i) is { } fn)
                return fn;
        }
        return null;
    }
}
