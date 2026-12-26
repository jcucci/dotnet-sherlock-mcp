using ModelContextProtocol.Server;

namespace Sherlock.MCP.Server.Shared;

public sealed record ToolGroupLoad(IReadOnlyList<McpServerTool> Loaded, IReadOnlyList<string> AlreadyLoaded);

// Holds tools the active profile leaves out of tools/list until load_tools adds their group back.
// Tools may either be detached from an existing collection or registered lazily as factories so
// non-core tools are never instantiated unless load_tools requests their group.
// Adding a group to the live collection raises its Changed event, which the SDK turns into
// notifications/tools/list_changed for clients that listen for it.
public sealed class ToolGroupRegistry(ToolProfile profile)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Func<McpServerTool>> _detached = new(StringComparer.Ordinal);

    public ToolProfile Profile => profile;

    public void RegisterDeferred(string toolName, Func<McpServerTool> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(factory);

        if (ToolGroups.GroupOf(toolName) is null)
            return;

        lock (_gate)
        {
            _detached[toolName] = factory;
        }
    }

    public void Detach(McpServerPrimitiveCollection<McpServerTool>? tools)
    {
        if (tools is null) return;

        lock (_gate)
        {
            foreach (var tool in tools.ToArray())
            {
                var name = ((IMcpServerPrimitive)tool).Id;
                if (profile.Includes(name))
                    continue;

                tools.Remove(tool);
                if (ToolGroups.GroupOf(name) is not null)
                    _detached[name] = () => tool;
            }
        }
    }

    public bool IsLoaded(ToolGroup group)
    {
        lock (_gate) return !group.Tools.Any(_detached.ContainsKey);
    }

    public ToolGroupLoad Load(IEnumerable<ToolGroup> groups, McpServerPrimitiveCollection<McpServerTool> tools)
    {
        var loaded = new List<McpServerTool>();
        var alreadyLoaded = new List<string>();

        lock (_gate)
        using (tools.DeferChangedEvents())
        {
            foreach (var group in groups.Distinct())
            {
                var added = new List<McpServerTool>();
                foreach (var name in group.Tools)
                {
                    if (!_detached.TryGetValue(name, out var factory))
                        continue;

                    var tool = factory();
                    if (tools.TryAdd(tool))
                    {
                        _detached.Remove(name);
                        added.Add(tool);
                    }
                }

                if (added.Count == 0)
                    alreadyLoaded.Add(group.Name);
                else
                    loaded.AddRange(added);
            }
        }

        return new ToolGroupLoad(loaded, alreadyLoaded);
    }
}
