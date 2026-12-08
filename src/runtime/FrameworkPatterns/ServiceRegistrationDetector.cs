using System.Reflection.Metadata;
using System.Text.RegularExpressions;
using Sherlock.MCP.Runtime.Il;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime.FrameworkPatterns;

internal static partial class ServiceRegistrationDetector
{
    internal const IlCallSiteWalker.OperandCapture Capture =
        IlCallSiteWalker.OperandCapture.Types | IlCallSiteWalker.OperandCapture.Integers | IlCallSiteWalker.OperandCapture.NewObj;

    private const string DiNamespace = "Microsoft.Extensions.DependencyInjection";
    private const string DiExtensionsNamespace = "Microsoft.Extensions.DependencyInjection.Extensions";
    private const string ServiceExtensionsName = "ServiceCollectionServiceExtensions";
    private const string DescriptorExtensionsName = "ServiceCollectionDescriptorExtensions";
    private const string HostedServiceExtensionsName = "ServiceCollectionHostedServiceExtensions";
    private const string ServiceDescriptorName = "ServiceDescriptor";

    private const string ServiceExtensionsType = $"{DiNamespace}.{ServiceExtensionsName}";
    private const string DescriptorExtensionsType = $"{DiExtensionsNamespace}.{DescriptorExtensionsName}";
    private const string HostedServiceExtensionsType = $"{DiNamespace}.{HostedServiceExtensionsName}";
    private const string ServiceDescriptorType = $"{DiNamespace}.{ServiceDescriptorName}";
    private const string ServiceLifetimeType = $"{DiNamespace}.ServiceLifetime";
    private const string HostedServiceType = "Microsoft.Extensions.Hosting.IHostedService";

    [GeneratedRegex(@"^Add(?<keyed>Keyed)?(?<lifetime>Singleton|Scoped|Transient)$")]
    private static partial Regex AddMethod();

    [GeneratedRegex(@"^TryAdd(?<keyed>Keyed)?(?<lifetime>Singleton|Scoped|Transient)$")]
    private static partial Regex TryAddMethod();

    [GeneratedRegex(@"^(?<keyed>Keyed)?(?<lifetime>Singleton|Scoped|Transient)$")]
    private static partial Regex DescriptorMethod();

    internal static bool MayContainRegistrations(MetadataReader md)
    {
        foreach (var handle in md.TypeReferences)
        {
            var tr = md.GetTypeReference(handle);
            if (IsKnownDiType(md, tr.Namespace, tr.Name))
                return true;
        }

        foreach (var handle in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(handle);
            if (IsKnownDiType(md, td.Namespace, td.Name))
                return true;
        }

        return false;
    }

    internal static bool IsCandidateTarget(ResolvedMember target) => target.DeclaringType switch
    {
        ServiceExtensionsType => AddMethod().IsMatch(target.MemberName),
        DescriptorExtensionsType => target.MemberName is "TryAdd" or "TryAddEnumerable" || TryAddMethod().IsMatch(target.MemberName),
        HostedServiceExtensionsType => target.MemberName == "AddHostedService",
        ServiceDescriptorType => target.MemberName is ".ctor" or "Describe" or "DescribeKeyed" || DescriptorMethod().IsMatch(target.MemberName),
        _ => false
    };

    internal static IlCallSiteWalker.EvalValue Detect(
        string assemblyPath, MetadataReaderLease metadata, IlCallSiteWalker.CallSite site, List<ServiceRegistrationHit> hits)
    {
        if (site.Target.DeclaringType == DescriptorExtensionsType &&
            site.Target.MemberName is "TryAdd" or "TryAddEnumerable")
        {
            UpgradePendingDescriptors(site, hits);
            return IlCallSiteWalker.EvalValue.Unknown;
        }

        var parameters = IlCallSiteWalker.ParameterTypes(metadata, site.Token);
        var shape = Classify(site, parameters);
        if (shape is null) return IlCallSiteWalker.EvalValue.Unknown;

        var genericArguments = IlCallSiteWalker.GenericArguments(metadata, site.Token, site.GenericContext);
        var significant = SignificantParameters(parameters, shape.Value.IsKeyed);
        var typeParameterCount = significant.Count(p => p == "System.Type");
        var kind = RegistrationKind(significant, typeParameterCount);
        var (service, implementation) = shape.Value.IsHostedService
            ? (HostedServiceType, genericArguments.FirstOrDefault())
            : ServiceAndImplementation(metadata, site, genericArguments, parameters, kind);

        hits.Add(new ServiceRegistrationHit(
            AssemblyPath: assemblyPath,
            RegisteringTypeFullName: site.CallerType,
            RegisteringMethod: site.CallerMethod,
            RegistrationMethod: shape.Value.DisplayName,
            Lifetime: shape.Value.Lifetime,
            ServiceTypeFullName: service,
            ImplementationTypeFullName: implementation,
            RegistrationKind: kind,
            IsTryAdd: shape.Value.IsTryAdd,
            IsKeyed: shape.Value.IsKeyed,
            TypeMetadataName: site.CallerType));

        return shape.Value.ReturnsDescriptor
            ? new IlCallSiteWalker.EvalValue(IlCallSiteWalker.EvalKind.DescriptorHit, hits.Count - 1)
            : IlCallSiteWalker.EvalValue.Unknown;
    }

    private readonly record struct RegistrationShape(
        string DisplayName, string Lifetime, bool IsTryAdd, bool IsKeyed, bool IsHostedService, bool ReturnsDescriptor);

    private static bool IsKnownDiType(MetadataReader md, StringHandle ns, StringHandle name)
    {
        var cmp = md.StringComparer;
        if (cmp.Equals(ns, DiNamespace))
        {
            return cmp.Equals(name, ServiceExtensionsName) ||
                   cmp.Equals(name, ServiceDescriptorName) ||
                   cmp.Equals(name, HostedServiceExtensionsName);
        }

        return cmp.Equals(ns, DiExtensionsNamespace) && cmp.Equals(name, DescriptorExtensionsName);
    }

    private static void UpgradePendingDescriptors(IlCallSiteWalker.CallSite site, List<ServiceRegistrationHit> hits)
    {
        for (var i = 0; i < site.ArgumentCount; i++)
        {
            foreach (var index in site.DescriptorIndices(i))
            {
                if ((uint)index < (uint)hits.Count)
                    hits[index] = hits[index] with { IsTryAdd = true, RegistrationMethod = site.Target.MemberName };
            }
        }
    }

    private static RegistrationShape? Classify(IlCallSiteWalker.CallSite site, IReadOnlyList<string> parameters)
    {
        var target = site.Target;

        if (target.DeclaringType == ServiceDescriptorType)
        {
            if (site.IsNewObj && target.MemberName == ".ctor")
            {
                var hasLifetimeParam = parameters.Count > 0 && parameters[^1] == ServiceLifetimeType;
                var lifetime = hasLifetimeParam ? LifetimeFromInt(site.ResolveInt(parameters.Count - 1)) : "singleton";
                var isKeyed = hasLifetimeParam ? parameters.Count >= 4 : parameters.Count >= 3;
                return new RegistrationShape("ServiceDescriptor", lifetime, IsTryAdd: false, isKeyed, IsHostedService: false, ReturnsDescriptor: true);
            }

            if (!site.IsNewObj && target.MemberName is "Describe" or "DescribeKeyed")
            {
                var lifetime = LifetimeFromInt(site.ResolveInt(parameters.Count - 1));
                var isKeyed = target.MemberName == "DescribeKeyed";
                return new RegistrationShape($"ServiceDescriptor.{target.MemberName}", lifetime, IsTryAdd: false, isKeyed, IsHostedService: false, ReturnsDescriptor: true);
            }

            if (!site.IsNewObj)
            {
                var descriptor = DescriptorMethod().Match(target.MemberName);
                if (descriptor.Success)
                    return new RegistrationShape($"ServiceDescriptor.{target.MemberName}", Lifetime(descriptor), IsTryAdd: false, descriptor.Groups["keyed"].Success, IsHostedService: false, ReturnsDescriptor: true);
            }

            return null;
        }

        if (site.IsNewObj) return null;

        if (target.DeclaringType == HostedServiceExtensionsType && target.MemberName == "AddHostedService")
            return new RegistrationShape(target.MemberName, "singleton", IsTryAdd: false, IsKeyed: false, IsHostedService: true, ReturnsDescriptor: false);

        if (target.DeclaringType == ServiceExtensionsType)
        {
            var match = AddMethod().Match(target.MemberName);
            if (match.Success)
                return new RegistrationShape(target.MemberName, Lifetime(match), IsTryAdd: false, match.Groups["keyed"].Success, IsHostedService: false, ReturnsDescriptor: false);
        }

        if (target.DeclaringType == DescriptorExtensionsType)
        {
            var match = TryAddMethod().Match(target.MemberName);
            if (match.Success)
                return new RegistrationShape(target.MemberName, Lifetime(match), IsTryAdd: true, match.Groups["keyed"].Success, IsHostedService: false, ReturnsDescriptor: false);
        }

        return null;
    }

    private static string Lifetime(Match match) => match.Groups["lifetime"].Value.ToLowerInvariant();

    private static string LifetimeFromInt(int? value) => value switch
    {
        0 => "singleton",
        1 => "scoped",
        2 => "transient",
        _ => "unknown"
    };

    private static List<string> SignificantParameters(IReadOnlyList<string> parameters, bool isKeyed)
    {
        var significant = parameters
            .Where(p => !p.EndsWith("IServiceCollection", StringComparison.Ordinal) && p != ServiceLifetimeType)
            .ToList();
        if (isKeyed)
        {
            var keyIndex = significant.IndexOf("System.Object");
            if (keyIndex >= 0) significant.RemoveAt(keyIndex);
        }
        return significant;
    }

    private static string RegistrationKind(List<string> parameters, int typeParameterCount)
    {
        if (parameters.Any(p => p.StartsWith("System.Func<", StringComparison.Ordinal))) return "factory";
        var last = parameters.LastOrDefault();
        if (last == "!!0" || (typeParameterCount == 1 && last == "System.Object")) return "instance";
        return "type";
    }

    private static (string? Service, string? Implementation) ServiceAndImplementation(
        MetadataReaderLease metadata,
        IlCallSiteWalker.CallSite site,
        IReadOnlyList<string> genericArguments,
        IReadOnlyList<string> parameters,
        string kind)
    {
        if (genericArguments.Count > 0)
        {
            if (genericArguments.Count >= 2) return (genericArguments[0], genericArguments[1]);
            return (genericArguments[0], kind == "type" ? genericArguments[0] : null);
        }

        string? firstType = null;
        string? secondType = null;
        var typeParamIndex = 0;
        for (var i = 0; i < parameters.Count; i++)
        {
            if (parameters[i] != "System.Type") continue;
            var resolved = site.ResolveType(metadata, i);
            if (typeParamIndex == 0) firstType = resolved;
            else if (typeParamIndex == 1) secondType = resolved;
            typeParamIndex++;
        }

        if (typeParamIndex == 0) return (null, null);
        if (typeParamIndex >= 2) return (firstType, secondType);
        return (firstType, kind == "type" ? firstType : null);
    }
}
