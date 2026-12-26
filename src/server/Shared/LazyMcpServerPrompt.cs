using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Sherlock.MCP.Server.Shared;

// Defers McpServerPrompt.Create until prompts/list or prompts/get is requested, while exposing
// the prompt name through IMcpServerPrimitive.Id so McpServerPrimitiveCollection can index it.
public sealed class LazyMcpServerPrompt : McpServerPrompt, IMcpServerPrimitive
{
    private readonly string _name;
    private readonly Lazy<McpServerPrompt> _inner;

    public LazyMcpServerPrompt(string name, Type declaringType, string methodName, IServiceProvider? services)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);

        _name = name;
        _inner = new Lazy<McpServerPrompt>(
            () => BuildPrompt(declaringType, methodName, services),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Name => _name;

    public bool IsMaterialized => _inner.IsValueCreated;

    string IMcpServerPrimitive.Id => _name;

    public override Prompt ProtocolPrompt => _inner.Value.ProtocolPrompt;

    public override IReadOnlyList<object> Metadata => _inner.Value.Metadata;

    public override ValueTask<GetPromptResult> GetAsync(
        RequestContext<GetPromptRequestParams> request,
        CancellationToken cancellationToken = default) =>
        _inner.Value.GetAsync(request, cancellationToken);

    public override string ToString() => _name;

    private static McpServerPrompt BuildPrompt(Type declaringType, string methodName, IServiceProvider? services)
    {
        var method = declaringType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .SingleOrDefault(m => m.Name == methodName && m.GetCustomAttribute<McpServerPromptAttribute>() is not null)
            ?? throw new InvalidOperationException($"Prompt method '{declaringType.FullName}.{methodName}' was not found.");

        return Create(method, target: null, new McpServerPromptCreateOptions { Services = services });
    }
}
