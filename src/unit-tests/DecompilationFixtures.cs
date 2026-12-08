namespace Sherlock.MCP.Tests.DecompilationFixtures;

public class DecompileSubject
{
    private static readonly string Greeting;
    private readonly int _seed;

    static DecompileSubject() => Greeting = "hello-from-cctor";

    public DecompileSubject(int seed) => _seed = seed;

    public DecompileSubject() : this(seed: 7)
    {
    }

    public int Seed => _seed * 3;

    public string Format(string value) => $"{Greeting}:{value}";

    public string Format(string value, int count) => string.Concat(Enumerable.Repeat(value, count + _seed));

    public string Format(Dictionary<string, int> values) => string.Join(";", values.Keys);

    public int Total(int[] values)
    {
        var total = 0;
        foreach (var value in values)
            total += Scale(value);
        return total;
    }

    private int Scale(int value) => value * 1234;

    public class Inner
    {
        public string Describe() => "inner-describe";
    }
}

public class Output { }

public class Input { }

public class NestedBox<TOuter>
{
    public class InnerGeneric<TInner> { }

    public class InnerPlain { }
}

public class FilterSubject
{
    public string Parse((int, string) pair) => $"{pair.Item1}:{pair.Item2}";

    public string Parse((int, (string, bool)) nested) => $"{nested.Item1}:{nested.Item2.Item1}:{nested.Item2.Item2}";

    public bool Parse(out int value)
    {
        value = 42;
        return true;
    }

    public bool Parse(ref string value)
    {
        value = value.Trim();
        return true;
    }

    public string Parse(in Guid value) => value.ToString();

    public string Parse(ref readonly DateTime value) => value.ToString("O");

    public string Parse(int? optional) => optional?.ToString() ?? "none";

    public int Parse(List<int?> values) => values.Count;

    public bool Parse(out (int, string) pair)
    {
        pair = (1, "a");
        return true;
    }

    public string Parse(Output value) => value.ToString()!;

    public string Parse(Input value) => value.ToString()!;

    public string Parse(NestedBox<int>.InnerGeneric<int?> value) => value.ToString()!;

    public string Parse(NestedBox<int?>.InnerPlain value) => value.ToString()!;
}
