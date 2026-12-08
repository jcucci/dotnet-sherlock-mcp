namespace Sherlock.MCP.Tests.ReverseLookupFixtures;

public interface ISampleEventReader
{
    void Read();
}

public interface ISampleEventReader<T> : ISampleEventReader
{
    T? Next();
}

public class ConcreteReader : ISampleEventReader
{
    public void Read() { }
}

public class TypedReader : ISampleEventReader<RecordedEvent>
{
    public void Read() { }
    public RecordedEvent? Next() => null;
}

public class FakeEventReader : ConcreteReader
{
}

public record RecordedEvent(string Name, long Position);

public class Snapshot<T>
{
    public T? Value { get; init; }
}

public class SnapshotFactory
{
    public Snapshot<int> CreateIntSnapshot() => new() { Value = 0 };
    public Snapshot<RecordedEvent> CreateEventSnapshot() => new();
    public int GetCount() => 0;
    public Task<Snapshot<string>> CreateAsync() => Task.FromResult(new Snapshot<string>());
}

public static class SampleExtensions
{
    public static string Shout(this string s) => s.ToUpperInvariant();
    public static int CountAll<T>(this IEnumerable<T> source) => source.Count();
    public static T? FirstOrNull<T>(this ISampleEventReader<T> reader) where T : class => reader.Next();
}

public class EventStore
{
    public RecordedEvent? LastEvent;
    public List<RecordedEvent> All { get; } = new();
    public Snapshot<RecordedEvent>? CurrentSnapshot { get; set; }

    public void Append(RecordedEvent evt) { }
    public RecordedEvent? GetAt(int index) => null;
    public event Action<RecordedEvent>? OnAppended;
    public void RaiseOnAppended(RecordedEvent evt) => OnAppended?.Invoke(evt);
}

[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
public sealed class ReferenceMarkerAttribute : Attribute
{
    public ReferenceMarkerAttribute(string tag = "") => Tag = tag;
    public string Tag { get; }
}

[AttributeUsage(AttributeTargets.All)]
public sealed class GenericReferenceMarkerAttribute<T> : Attribute { }

public class RecordedEventSnapshotBase : Snapshot<RecordedEvent>
{
}

public class ConstrainedEventHolder<T> where T : RecordedEvent
{
    public T? Item { get; set; }
}

public class GenericInterfaceConstrainedHolder<T> where T : ISampleEventReader<RecordedEvent>
{
    public void Process<TItem>(TItem item) where TItem : RecordedEvent { }
}

[ReferenceMarker("a")]
[ReferenceMarker("b")]
[GenericReferenceMarker<RecordedEvent>]
public class IndexedAndAttributedStore
{
    public string this[RecordedEvent key] => key.Name;

    public string this[RecordedEvent key, int offset] => $"{key.Name}:{offset}";

    [ReferenceMarker("method")]
    public void Tag([ReferenceMarker("param")] int value) { }
}
