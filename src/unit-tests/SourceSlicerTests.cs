using Sherlock.MCP.Runtime.SourceLink;

namespace Sherlock.MCP.Tests;

public class SourceSlicerTests
{
    private static readonly SourceDocument DummyDoc = new("Test.cs", Guid.Empty, [], null, null);

    [Fact]
    public void Slice_AttachesSingleLineAndMultiLineDocCommentsAndAttributes()
    {
        var source = """
            namespace Demo;

            public class Sample
            {
                // regular section comment (not attached)
                /// <summary>First method.</summary>
                /// <param name="x">Input.</param>
                [Obsolete("old")]
                [return: NotNull]
                public string First(int x)
                {
                    return x.ToString();
                }

                //// four slashes is a regular comment
                /**
                 * <summary>Second method.</summary>
                 */
                [Custom(new[] { 1, 2 }, Name = "a;b{c}")]
                public int Second() => 42;

                /**/
                /*** banner comment ***/
                public int Third() => 3;
            }
            """;

        var first = SliceAt(source, "return x.ToString();");
        Assert.StartsWith("/// <summary>First method.</summary>", first.Text);
        Assert.DoesNotContain("regular section comment", first.Text);
        Assert.Contains("[Obsolete(\"old\")]", first.Text);
        Assert.Contains("[return: NotNull]", first.Text);
        Assert.EndsWith("}", first.Text);

        var second = SliceAt(source, "=> 42;");
        Assert.StartsWith("/**", second.Text);
        Assert.DoesNotContain("four slashes", second.Text);
        Assert.Contains("[Custom(new[] { 1, 2 }, Name = \"a;b{c}\")]", second.Text);
        Assert.EndsWith("=> 42;", second.Text);

        var third = SliceAt(source, "=> 3;");
        Assert.Equal("public int Third() => 3;", third.Text);
    }

    [Fact]
    public void Slice_HandlesStringsRawStringsInterpolationsAndCharsWithBracesAndSemicolons()
    {
        var source = """""
            namespace Demo;

            public class Strings
            {
                public string Regular()
                {
                    var a = "\"};{\"\\";
                    var b = @"""}
            ;
            {""";
                    var c = '}';
                    var d = '\'';
                    var e = $"{(a.Length > 0 ? "}" : "{"):0.00} {{literal}} {global::System.String.Empty}";
                    var f = $@"verbatim
            {a switch { "}" => ";", _ => "{" }}
            end";
                    var g = @$"alt-verbatim {"}"}";
                    return a + b + c + d + e + f + g;
                }

                public string Raw() => """
                    {
                        "broken": "};",
                        "quotes": ""not-closed""
                    }
                    """;

                public string RawWithExtraQuotes() => """hello"""";

                public string RawInterpolated(int n) => $$"""
                    { "single": {{n switch { 0 => "}", _ => "{" }}}, "fmt": {{n:0.00}} }
                    """;

                public int AfterStrings() => 99;
            }
            """"";

        var regular = SliceAt(source, "return a + b");
        Assert.StartsWith("public string Regular()", regular.Text.TrimStart());
        Assert.EndsWith("}", regular.Text);
        Assert.DoesNotContain("public string Raw()", regular.Text);

        var raw = SliceAt(source, "\"broken\"");
        Assert.StartsWith("public string Raw() =>", raw.Text);
        Assert.EndsWith("\"\"\";", raw.Text);

        var extra = SliceAt(source, "hello");
        Assert.Equal("public string RawWithExtraQuotes() => \"\"\"hello\"\"\"\";", extra.Text);

        var rawInterp = SliceAt(source, "\"single\"");
        Assert.StartsWith("public string RawInterpolated(int n) =>", rawInterp.Text);
        Assert.EndsWith("\"\"\";", rawInterp.Text);

        var after = SliceAt(source, "=> 99;");
        Assert.Equal("public int AfterStrings() => 99;", after.Text);
    }

    [Fact]
    public void Slice_HandlesExpressionBodiedMembersWithLambdasSwitchAndInitializers()
    {
        var source = """
            namespace Demo;

            public class Expressions
            {
                public string Classify(int x) => x switch
                {
                    > 0 => "pos",
                    _ => "non-pos"
                };

                public Func<int> MakeLambda() => () =>
                {
                    var y = 1;
                    return y;
                };

                public object MakeObj() => new { A = 1, B = ";" };

                public int this[int i] => i * 2;

                public static int operator +(Expressions a, Expressions b) => 0;

                public static implicit operator int(Expressions a) => 1;

                public Expressions(int x) : this() => _ = x;

                public Expressions() { }

                ~Expressions() => _ = 0;
            }
            """;

        var classify = SliceAt(source, "> 0 =>");
        Assert.StartsWith("public string Classify(int x) => x switch", classify.Text);
        Assert.EndsWith("};", classify.Text);

        var lambda = SliceAt(source, "var y = 1;");
        Assert.StartsWith("public Func<int> MakeLambda()", lambda.Text);
        Assert.EndsWith("};", lambda.Text);

        var indexer = SliceAt(source, "i * 2;");
        Assert.Equal("public int this[int i] => i * 2;", indexer.Text);

        var op = SliceAt(source, "operator +");
        Assert.Equal("public static int operator +(Expressions a, Expressions b) => 0;", op.Text);

        var conv = SliceAt(source, "implicit operator");
        Assert.Equal("public static implicit operator int(Expressions a) => 1;", conv.Text);

        var ctor = SliceAt(source, ": this() => _ = x;");
        Assert.Equal("public Expressions(int x) : this() => _ = x;", ctor.Text);

        var dtor = SliceAt(source, "~Expressions()");
        Assert.Equal("~Expressions() => _ = 0;", dtor.Text);
    }

    [Fact]
    public void Slice_HandlesPropertiesWithInitializersAndEventsIncludingFieldLikeEvents()
    {
        var source = """
            namespace Demo;

            public class PropsAndEvents
            {
                private EventHandler? _changed;

                /// <summary>Auto property with initializer.</summary>
                public string Name { get; set; } = "widget";

                public List<int> Items { get; init; } = new() { 1, 2, 3 };

                public int IndexerProp { get => 1; set { _ = value; } }

                public int this[string key]
                {
                    [Tag("g")]
                    get => key.Length;
                    [Tag("s")]
                    set { _ = value; }
                }

                /// <summary>Field-like event.</summary>
                [Tag("ev")]
                public event EventHandler? Processed;

                /// <summary>Initialized field-like event.</summary>
                public event EventHandler? Initialized = delegate { };

                /// <summary>Accessor event.</summary>
                public event EventHandler? Changed
                {
                    add { _changed += value; }
                    remove { _changed -= value; }
                }
            }
            """;

        var name = SliceAt(source, "public string Name");
        Assert.StartsWith("/// <summary>Auto property with initializer.</summary>", name.Text);
        Assert.EndsWith("= \"widget\";", name.Text);

        var items = SliceAt(source, "public List<int> Items");
        Assert.Equal("public List<int> Items { get; init; } = new() { 1, 2, 3 };", items.Text);

        var indexer = SliceAt(source, "get => key.Length;");
        Assert.StartsWith("public int this[string key]", indexer.Text);
        Assert.EndsWith("}", indexer.Text);

        var processed = SliceAt(source, "Processed;");
        Assert.StartsWith("/// <summary>Field-like event.</summary>", processed.Text);
        Assert.Contains("[Tag(\"ev\")]", processed.Text);
        Assert.EndsWith("public event EventHandler? Processed;", processed.Text);

        var initialized = SliceAt(source, "delegate { }");
        Assert.StartsWith("/// <summary>Initialized field-like event.</summary>", initialized.Text);
        Assert.EndsWith("= delegate { };", initialized.Text);

        var changed = SliceAt(source, "_changed += value;");
        Assert.StartsWith("/// <summary>Accessor event.</summary>", changed.Text);
        Assert.Contains("remove { _changed -= value; }", changed.Text);
        Assert.EndsWith("}", changed.Text);
    }

    [Fact]
    public void Slice_HandlesPreprocessorIfBranchesAndSplitBraces()
    {
        var source = """
            namespace Demo;

            #if FEATURE_A
            public class Platform : IOne
            {
            #else
            public class Platform : ITwo
            {
            #endif
            #if FEATURE_A
                /// <summary>Feature A.</summary>
                public int Run() => 1;
            #elif FEATURE_B
                /// <summary>Feature B.</summary>
                public int Run() => 2;
            #else
                /// <summary>Default.</summary>
                public int Run() => 3;
            #endif

                public int SplitBraces(bool a, bool b)
                {
            #if FEATURE_A
                    if (a)
                    {
            #else
                    if (b)
                    {
            #endif
                        return 10;
                    }
                    return 20;
                }

                /// <summary>Split signature.</summary>
            #if FEATURE_A
                public int SplitSig(ReadOnlySpan<char> s)
            #else
                public int SplitSig(string s)
            #endif
                {
                    return s.Length;
                }

            #if false
                public void BrokenUnclosed() {
            #endif

                public int AfterFalse() => 42;
            }
            """;

        var runA = SliceAt(source, "=> 1;");
        Assert.StartsWith("/// <summary>Feature A.</summary>", runA.Text);
        Assert.EndsWith("public int Run() => 1;", runA.Text);

        var runB = SliceAt(source, "=> 2;");
        Assert.StartsWith("/// <summary>Feature B.</summary>", runB.Text);
        Assert.EndsWith("public int Run() => 2;", runB.Text);

        var runElse = SliceAt(source, "=> 3;");
        Assert.StartsWith("/// <summary>Default.</summary>", runElse.Text);
        Assert.EndsWith("public int Run() => 3;", runElse.Text);

        var splitBraces = SliceAt(source, "return 10;");
        Assert.StartsWith("public int SplitBraces(bool a, bool b)", splitBraces.Text.TrimStart());
        Assert.Contains("return 20;", splitBraces.Text);
        Assert.EndsWith("}", splitBraces.Text);

        var splitSig = SliceAt(source, "return s.Length;");
        Assert.StartsWith("/// <summary>Split signature.</summary>", splitSig.Text.TrimStart());
        Assert.Contains("return s.Length;", splitSig.Text);
        Assert.EndsWith("}", splitSig.Text);

        var afterFalse = SliceAt(source, "=> 42;");
        Assert.Equal("public int AfterFalse() => 42;", afterFalse.Text);
    }

    [Fact]
    public void Slice_SharedDocCommentBeforeConditionalBranchesDoesNotOverlapBranches()
    {
        var source = """
            namespace Demo;

            public class Conditional
            {
                /// <summary>Shared summary.</summary>
            #if FAST
                public int Value() => 1;
            #else
                public int Value() => 2;
            #endif
            }
            """;

        var fast = SliceAt(source, "=> 1;");
        Assert.Contains("/// <summary>Shared summary.</summary>", fast.Text);
        Assert.Contains("public int Value() => 1;", fast.Text);
        Assert.DoesNotContain("=> 2;", fast.Text);

        var fallback = SliceAt(source, "=> 2;");
        Assert.Equal("public int Value() => 2;", fallback.Text);
    }

    [Fact]
    public void Slice_HandlesNestedTypesLocalFunctionsLambdasAndExtensionBlocks()
    {
        var source = """
            namespace Demo;

            public class Outer
            {
                public int WithLocalAndLambda(int x)
                {
                    int Local(int v)
                    {
                        return v + 1;
                    }

                    Func<int, int> fn = y =>
                    {
                        return Local(y) * 2;
                    };

                    return fn(x);
                }

                public class Inner
                {
                    /// <summary>Inner doc.</summary>
                    public int InnerMethod() => 7;
                }

                public record NestedRecord(int Id)
                {
                    public int DoubleId() => Id * 2;
                }

                public int AfterNested() => 8;
            }

            public static class StringExtensions
            {
                extension(string value)
                {
                    /// <summary>Checks emptiness.</summary>
                    public bool IsEmpty => value.Length == 0;

                    public string Shout() => value.ToUpperInvariant();
                }
            }
            """;

        var fromLocal = SliceAt(source, "return v + 1;");
        Assert.StartsWith("public int WithLocalAndLambda(int x)", fromLocal.Text);
        Assert.Contains("return fn(x);", fromLocal.Text);

        var fromLambda = SliceAt(source, "return Local(y) * 2;");
        Assert.Equal(fromLocal.Text, fromLambda.Text);

        var inner = SliceAt(source, "=> 7;");
        Assert.StartsWith("/// <summary>Inner doc.</summary>", inner.Text);
        Assert.EndsWith("public int InnerMethod() => 7;", inner.Text);

        var recMethod = SliceAt(source, "=> Id * 2;");
        Assert.Equal("public int DoubleId() => Id * 2;", recMethod.Text);

        var afterNested = SliceAt(source, "=> 8;");
        Assert.Equal("public int AfterNested() => 8;", afterNested.Text);

        var extProp = SliceAt(source, "value.Length == 0;");
        Assert.StartsWith("/// <summary>Checks emptiness.</summary>", extProp.Text);
        Assert.EndsWith("public bool IsEmpty => value.Length == 0;", extProp.Text);
        Assert.DoesNotContain("Shout", extProp.Text);

        var extMethod = SliceAt(source, "ToUpperInvariant");
        Assert.Equal("public string Shout() => value.ToUpperInvariant();", extMethod.Text);
    }

    [Fact]
    public void Slice_HandlesSingleLineMembersConstraintsFunctionPointersAndVerbatimIdentifiers()
    {
        var source = """
            namespace Demo;

            public class OneLiner { public int X() => 1; public int Y() => 2; }

            public abstract class EdgeCases
            {
                private readonly Func<int> _fieldLambda = () => 1;
                private (int A, int B) _tupleField;

                public T Make<T>() where T : class, new() => new T();

                public abstract T MakeAbstract<T>() where T : struct;

                public unsafe delegate*<int, void> GetPointer() => null;

                public int @class() => 10;

                public int @record() => 20;
            }
            """;

        var x = SliceAt(source, "=> 1;");
        Assert.Equal("public int X() => 1;", x.Text);

        var y = SliceAt(source, "=> 2;");
        Assert.Equal("public int Y() => 2;", y.Text);

        var make = SliceAt(source, "=> new T();");
        Assert.Equal("public T Make<T>() where T : class, new() => new T();", make.Text);

        var makeAbstract = SliceAt(source, "MakeAbstract");
        Assert.Equal("public abstract T MakeAbstract<T>() where T : struct;", makeAbstract.Text);

        var ptr = SliceAt(source, "GetPointer");
        Assert.Equal("public unsafe delegate*<int, void> GetPointer() => null;", ptr.Text);

        var verbatimClass = SliceAt(source, "@class()");
        Assert.Equal("public int @class() => 10;", verbatimClass.Text);

        var verbatimRecord = SliceAt(source, "@record()");
        Assert.Equal("public int @record() => 20;", verbatimRecord.Text);

        // Field with lambda initializer falls back cleanly to requested line range without capturing adjacent members
        var fieldSlice = SliceAt(source, "_fieldLambda");
        Assert.Equal("private readonly Func<int> _fieldLambda = () => 1;", fieldSlice.Text);

        var tupleField = SliceAt(source, "_tupleField");
        Assert.Equal("private (int A, int B) _tupleField;", tupleField.Text);
    }

    [Fact]
    public void Slice_HandlesEmptyAndMalformedDocumentsGracefully()
    {
        var empty = SourceSlicer.Slice(string.Empty, new MemberSourceLocation(DummyDoc, 1, 1, 1, 1));
        Assert.Equal(string.Empty, empty.Text);

        var malformed = "public class Broken { public void M() { var s = \"unterminated";
        var slice = SourceSlicer.Slice(malformed, new MemberSourceLocation(DummyDoc, 1, 1, 1, 1));
        Assert.Equal(malformed, slice.Text);
    }

    [Fact]
    public void Slice_HandlesDeeplyNestedInterpolatedStringsWithoutStackOverflow()
    {
        var deeplyNested = "class C { string M() => " + string.Concat(Enumerable.Repeat("$\"{", 5000)) + "1" +
            string.Concat(Enumerable.Repeat("}\"", 5000)) + "; }";

        var slice = SourceSlicer.Slice(deeplyNested, new MemberSourceLocation(DummyDoc, 1, 1, 1, 1));

        Assert.NotNull(slice.Text);
    }

    [Fact]
    public void Slice_HandlesConditionalDirectivesSplitAcrossMethodBracesParensAndExpressions()
    {
        var source = """
            namespace Demo;

            public class SplitDirectives
            {
            #if FAST
                public int SplitOpenBrace(int x)
                {
                    var y = x + 1;
            #else
                public int SplitOpenBrace(long x)
                {
                    var y = (int)x + 2;
            #endif
                    return y;
                }

                public int SplitExpression() =>
            #if FAST
                    100;
            #else
                    200;
            #endif

            #if FAST
                public int SplitParen(ReadOnlySpan<char> a,
            #else
                public int SplitParen(string a,
            #endif
                    int b)
                {
                    return a.Length + b;
                }

                public int Trailing() => 77;
            }
            """;

        var openBrace = SliceAt(source, "return y;");
        Assert.StartsWith("public int SplitOpenBrace(int x)", openBrace.Text.TrimStart());
        Assert.Contains("return y;", openBrace.Text);
        Assert.DoesNotContain("SplitExpression", openBrace.Text);

        var exprFast = SliceAt(source, "100;");
        var exprElse = SliceAt(source, "200;");
        Assert.StartsWith("public int SplitExpression() =>", exprFast.Text.TrimStart());
        Assert.Contains("200;", exprFast.Text);
        Assert.Equal(exprFast.Text, exprElse.Text);

        var splitParen = SliceAt(source, "return a.Length + b;");
        Assert.StartsWith("public int SplitParen(ReadOnlySpan<char> a,", splitParen.Text.TrimStart());
        Assert.Contains("return a.Length + b;", splitParen.Text);
        Assert.DoesNotContain("Trailing", splitParen.Text);

        var trailing = SliceAt(source, "=> 77;");
        Assert.Equal("public int Trailing() => 77;", trailing.Text);
    }

    private static SourceSlice SliceAt(string source, string needle)
    {
        var index = source.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Needle not found: {needle}");

        var line = 1;
        var col = 1;
        for (var i = 0; i < index; i++)
        {
            if (source[i] == '\n')
            {
                line++;
                col = 1;
            }
            else if (source[i] != '\r')
            {
                col++;
            }
        }

        return SourceSlicer.Slice(source, new MemberSourceLocation(DummyDoc, line, line, line, col));
    }
}
