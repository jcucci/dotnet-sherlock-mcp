using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Sherlock.MCP.Server.Shared;

// Defers McpServerTool.Create (AIFunctionFactory, JSON schema export, and OutputSchemaCompactor)
// until ProtocolTool, Metadata, or InvokeAsync is actually needed, while exposing the wire name
// through IMcpServerPrimitive.Id so McpServerPrimitiveCollection can index it at startup for free.
public sealed class LazyMcpServerTool : McpServerTool, IMcpServerPrimitive
{
    private readonly string _wireName;
    private readonly Lazy<McpServerTool> _inner;

    public LazyMcpServerTool(string wireName, Type declaringType, string methodName, IServiceProvider? services)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wireName);
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);

        _wireName = wireName;
        _inner = new Lazy<McpServerTool>(
            () => BuildTool(declaringType, methodName, services),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string WireName => _wireName;

    public bool IsMaterialized => _inner.IsValueCreated;

    string IMcpServerPrimitive.Id => _wireName;

    public override Tool ProtocolTool => _inner.Value.ProtocolTool;

    public override IReadOnlyList<object> Metadata => _inner.Value.Metadata;

    public override ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default) =>
        _inner.Value.InvokeAsync(request, cancellationToken);

    public override string ToString() => _wireName;

    internal McpServerTool Materialize() => _inner.Value;

    private static McpServerTool BuildTool(Type declaringType, string methodName, IServiceProvider? services)
    {
        var method = declaringType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .SingleOrDefault(m => m.Name == methodName && m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            ?? throw new InvalidOperationException($"Tool method '{declaringType.FullName}.{methodName}' was not found.");

        var tool = Create(method, target: null, new McpServerToolCreateOptions { Services = services });
        OutputSchemaCompactor.Compact(tool);
        return tool;
    }
}
