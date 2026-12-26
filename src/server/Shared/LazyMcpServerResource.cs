using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Sherlock.MCP.Server.Shared;

// Defers McpServerResource.Create (URI template compilation and AIFunctionFactory setup) until
// resource listing or reading is requested, while exposing the URI template through
// IMcpServerPrimitive.Id so McpServerResourceCollection can register it at startup.
public sealed class LazyMcpServerResource : McpServerResource, IMcpServerPrimitive
{
    private readonly string _uriTemplate;
    private readonly Lazy<McpServerResource> _inner;

    public LazyMcpServerResource(string uriTemplate, Type declaringType, string methodName, IServiceProvider? services)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uriTemplate);
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);

        _uriTemplate = uriTemplate;
        _inner = new Lazy<McpServerResource>(
            () => BuildResource(declaringType, methodName, services),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string UriTemplate => _uriTemplate;

    public bool IsMaterialized => _inner.IsValueCreated;

    string IMcpServerPrimitive.Id => _uriTemplate;

    public override ResourceTemplate ProtocolResourceTemplate => _inner.Value.ProtocolResourceTemplate;

    public override Resource? ProtocolResource => _inner.Value.ProtocolResource;

    public override IReadOnlyList<object> Metadata => _inner.Value.Metadata;

    public override bool IsMatch(string uri) => _inner.Value.IsMatch(uri);

    public override ValueTask<ReadResourceResult> ReadAsync(
        RequestContext<ReadResourceRequestParams> request,
        CancellationToken cancellationToken = default) =>
        _inner.Value.ReadAsync(request, cancellationToken);

    public override string ToString() => _uriTemplate;

    private static McpServerResource BuildResource(Type declaringType, string methodName, IServiceProvider? services)
    {
        var method = declaringType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .SingleOrDefault(m => m.Name == methodName && m.GetCustomAttribute<McpServerResourceAttribute>() is not null)
            ?? throw new InvalidOperationException($"Resource method '{declaringType.FullName}.{methodName}' was not found.");

        return Create(method, target: null, new McpServerResourceCreateOptions { Services = services });
    }
}
