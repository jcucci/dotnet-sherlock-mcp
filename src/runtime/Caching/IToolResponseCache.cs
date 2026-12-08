namespace Sherlock.MCP.Runtime.Caching;

public interface IToolResponseCache
{
    bool TryGet(string key, out string? payload);

    void Set(string key, string payload, TimeSpan ttl);

    bool TryGet<T>(string key, out T? value) where T : class;

    void Set<T>(string key, T value, int estimatedBytes, TimeSpan ttl) where T : class;
}
