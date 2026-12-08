using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sherlock.MCP.Tests;

internal static class ExtensionBlockFixtures
{
    public const string AssemblyName = "Acme.Text";

    public const string Types = """
        using System;
        using System.Collections.Generic;

        namespace Acme.Text
        {
            public static class TextExtensions
            {
                extension(string s)
                {
                    /// <summary>True when the string is empty or whitespace.</summary>
                    [Obsolete("use IsWhiteSpace")]
                    public bool IsBlank => string.IsNullOrWhiteSpace(s);
                    public string Shout() => s.ToUpperInvariant();
                    public char this[int index, bool fromEnd] => fromEnd ? s[s.Length - index - 1] : s[index];
                }

                extension(string)
                {
                    public static string Blank => "";
                    [Obsolete("use Join")]
                    public static string Pair(string a, string b) => a + b;
                }

                extension<T>(List<T> list) where T : class
                {
                    public T? FirstOrNone => list.Count > 0 ? list[0] : null;
                    public void AddTwice(T item) { list.Add(item); list.Add(item); }
                    public TResult Fold<TResult>(TResult seed, Func<TResult, T, TResult> step)
                    {
                        var result = seed;
                        foreach (var item in list) result = step(result, item);
                        return result;
                    }
                }

                public static int Classic(this string s) => s.Length;
                public static int Shout(this int value) => value;
            }

            public static class RefExtensions
            {
                extension(ref int value)
                {
                    public void Bump() => value++;
                }

                extension(in DateTime when)
                {
                    public int Decade => when.Year / 10;
                }
            }
        }
        """;

    public const string Version1 = """
        using System.Collections.Generic;

        namespace Acme.Text
        {
            public static class TextExtensions
            {
                public static int Count(this string s) => s.Length;
                public static int Total<T>(this List<T> list) where T : class => list.Count;
                public static T Pick<T>(this T[] items) => items[0];

                extension<T>(List<T> list)
                {
                    public int Size => list.Count;
                }

                extension(string s)
                {
                    public bool IsBlank => string.IsNullOrWhiteSpace(s);
                    public int Width => s.Length;
                    public string Shout() => s.ToUpperInvariant();
                }
            }
        }
        """;

    public const string Version2 = """
        using System.Collections.Generic;

        namespace Acme.Text
        {
            public static class TextExtensions
            {
                extension<T>(List<T> list) where T : class
                {
                    public int Size => list.Count;
                    public int Total() => list.Count;
                }

                public static T Pick<T>(this T[] items) where T : struct => items[0];
                extension(string s)
                {
                    public int Count() => s.Length;
                    public long Width => s.Length;
                    public bool IsEmpty => s.Length == 0;
                    public string Shout() => s.ToUpperInvariant();
                }
            }
        }
        """;

    public static string Emit(string source = Types, string? directory = null, IEnumerable<MetadataReference>? extraReferences = null, string? assemblyName = null)
    {
        directory ??= TestHandles.NewStateDirectory();
        Directory.CreateDirectory(directory);
        assemblyName ??= AssemblyName;
        var assemblyPath = Path.Combine(directory, $"{assemblyName}.dll");
        var references = extraReferences == null
            ? PdbFixtures.PlatformReferences()
            : PdbFixtures.PlatformReferences().Concat(extraReferences);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Diagnose))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, deterministic: true));

        using var peStream = File.Create(assemblyPath);
        using var xmlStream = File.Create(Path.ChangeExtension(assemblyPath, ".xml"));
        var result = compilation.Emit(peStream, xmlDocumentationStream: xmlStream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return assemblyPath;
    }
}
