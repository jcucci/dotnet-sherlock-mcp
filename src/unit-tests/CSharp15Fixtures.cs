using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sherlock.MCP.Tests;

internal static class CSharp15Fixtures
{
    public const string AssemblyName = "Acme.Shapes";

    private const string Polyfills = """
        namespace System.Runtime.CompilerServices
        {
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct, Inherited = false)]
            internal sealed class UnionAttribute : System.Attribute { }

            internal interface IUnion { object? Value { get; } }

            [System.AttributeUsage(System.AttributeTargets.Class, Inherited = false)]
            internal sealed class IsClosedTypeAttribute : System.Attribute { public System.Type[] DerivedTypes { get; set; } = []; }
        }
        """;

    public const string Types = """
        namespace Acme.Shapes
        {
            public record Circle(double Radius);
            public record Square(double Side);

            public union Shape(Circle, Square);

            public closed class Animal
            {
                protected virtual void Groom() { }
            }

            public sealed class Dog : Animal { }
            public class Cat : Animal { }
            public class Lion : Cat { }
        }
        """;

    public const string Version1 = """
        namespace Acme.Shapes
        {
            public record Circle(double Radius);
            public record Square(double Side);
            public record Triangle(double Base);

            public union Shape(Circle, Square);
            public union Pet(Circle, Square, Triangle);

            public closed class Animal { }
            public sealed class Dog : Animal { }

            public class Vehicle
            {
                protected void Tune() { }
            }
            public sealed class Car : Vehicle { }

            public closed class Token { }
            public sealed class Word : Token { }
            public closed class Layer
            {
                protected void Paint() { }
                protected class Brush { }
            }
            public class Canvas : Layer { }

            public class Mount
            {
                protected void Saddle() { }
            }
            public class Horse : Mount { }

            public record Some<T>(T Value);
            public record None;
            public union Option<T>(Some<T>, None);

            public closed class Expr<T> { }
            public sealed class Lit<T> : Expr<T> { }
        }
        """;

    public const string Version2 = """
        namespace Acme.Shapes
        {
            public record Circle(double Radius);
            public record Square(double Side);
            public record Triangle(double Base);

            public union Shape(Circle, Square, Triangle);
            public union Pet(Circle, Square);

            public closed class Animal { }
            public sealed class Dog : Animal { }
            public sealed class Cat : Animal { }

            public closed class Vehicle
            {
                protected void Tune() { }
            }
            public sealed class Car : Vehicle { }

            public abstract class Token { }
            public sealed class Word : Token { }
            public closed class Layer { }
            public class Canvas : Layer { }

            public closed class Mount { }
            public class Horse : Mount { }

            public record Some<TValue>(TValue Value);
            public record None;
            public union Option<TValue>(Some<TValue>, None);

            public closed class Expr<TValue> { }
            public sealed class Lit<TValue> : Expr<TValue> { }
        }
        """;

    public static string Emit(string source = Types, string? directory = null)
    {
        directory ??= TestHandles.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var assemblyPath = Path.Combine(directory, $"{AssemblyName}.dll");
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            AssemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions), CSharpSyntaxTree.ParseText(Polyfills, parseOptions)],
            PdbFixtures.PlatformReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, deterministic: true));

        using var peStream = File.Create(assemblyPath);
        var result = compilation.Emit(peStream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return assemblyPath;
    }
}
