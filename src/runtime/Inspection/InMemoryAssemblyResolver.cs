using System.Collections.Concurrent;
using System.Reflection;

namespace Sherlock.MCP.Runtime.Inspection;

internal readonly record struct AssemblyCandidate(string Path, int Tier);

internal sealed class InMemoryAssemblyResolver : MetadataAssemblyResolver
{
    private readonly Dictionary<string, List<AssemblyCandidate>> _candidatesByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AssemblyName?> _nameCache = new(PathComparers.Comparer);

    public InMemoryAssemblyResolver(IEnumerable<string> assemblyPaths)
        : this(assemblyPaths.Select(path => new AssemblyCandidate(path, Tier: 0)))
    {
    }

    public InMemoryAssemblyResolver(IEnumerable<AssemblyCandidate> candidates)
    {
        foreach (var candidate in candidates)
        {
            var name = Path.GetFileNameWithoutExtension(candidate.Path);
            if (!_candidatesByName.TryGetValue(name, out var list))
                _candidatesByName[name] = list = [];
            list.Add(candidate);
        }

        foreach (var list in _candidatesByName.Values)
        {
            if (list.Count > 1)
                list.Sort(static (left, right) => left.Tier.CompareTo(right.Tier));
        }
    }

    public override Assembly? Resolve(MetadataLoadContext context, AssemblyName assemblyName)
    {
        if (assemblyName.Name is not { } simpleName || !_candidatesByName.TryGetValue(simpleName, out var candidates))
            return null;

        var winner = SelectCandidate(assemblyName, candidates);
        return winner == null ? null : AssemblyLocations.LoadInMemory(context, winner);
    }

    private string? SelectCandidate(AssemblyName requested, List<AssemblyCandidate> candidates)
    {
        var requestedToken = requested.GetPublicKeyToken() ?? [];
        (string Path, int Tier, Version? Version)? sameToken = null;
        (string Path, int Tier, Version? Version)? ignoringToken = null;

        foreach (var entry in candidates)
        {
            if (sameToken != null && entry.Tier > sameToken.Value.Tier)
                break;

            if (TryReadName(entry.Path) is not { } candidate) continue;
            if (!string.Equals(candidate.Name, requested.Name, StringComparison.OrdinalIgnoreCase)) continue;

            var candidateToken = candidate.GetPublicKeyToken() ?? [];
            if (requestedToken.AsSpan().SequenceEqual(candidateToken))
            {
                if (IsBetter(entry.Tier, candidate.Version, sameToken))
                    sameToken = (entry.Path, entry.Tier, candidate.Version);
            }
            else if (sameToken == null && requestedToken.Length == 0)
            {
                if (IsBetter(entry.Tier, candidate.Version, ignoringToken))
                    ignoringToken = (entry.Path, entry.Tier, candidate.Version);
            }
        }

        return (sameToken ?? ignoringToken)?.Path;
    }

    private static bool IsBetter(int tier, Version? version, (string Path, int Tier, Version? Version)? current)
    {
        if (current is null) return true;
        if (tier != current.Value.Tier) return tier < current.Value.Tier;
        return version != null && (current.Value.Version == null || version > current.Value.Version);
    }

    private AssemblyName? TryReadName(string path) =>
        _nameCache.GetOrAdd(path, static p =>
        {
            try { return AssemblyName.GetAssemblyName(p); }
            catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException) { return null; }
        });
}
