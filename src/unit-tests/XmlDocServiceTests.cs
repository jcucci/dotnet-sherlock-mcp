using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Tests;

public sealed class XmlDocServiceTests : IDisposable
{
    private readonly string _directory = TestHandles.NewStateDirectory();
    private readonly IInspectionContextProvider _contexts = new SharedInspectionContextProvider(new RuntimeOptions());

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Ecma334Ids_MatchRoslynEmittedXml_AcrossAllShapes()
    {
        var assemblyPath = EmitAssembly("Acme.EcmaDocs", """
            using System;
            using System.Collections.Generic;

            namespace Acme.Docs
            {
                /// <summary>Generic contract.</summary>
                /// <typeparam name="T">The input type.</typeparam>
                public interface IGenericContract<T>
                {
                    /// <summary>Computes a result.</summary>
                    int Compute(T value);
                }

                /// <summary>Generic outer type.</summary>
                /// <typeparam name="T1">First type parameter.</typeparam>
                /// <typeparam name="T2">Second type parameter.</typeparam>
                public class Outer<T1, T2>
                {
                    /// <summary>Static initializer for Outer.</summary>
                    static Outer() { }

                    /// <summary>Parameterless Outer ctor.</summary>
                    public Outer() { }

                    /// <summary>Parameterized Outer ctor.</summary>
                    public Outer(T1 first, T2 second) { }

                    /// <summary>Generic field.</summary>
                    public T1? ValueField;

                    /// <summary>Generic event.</summary>
                    public event EventHandler? Changed;

                    /// <summary>Single-parameter indexer.</summary>
                    public T2 this[int index] => default!;

                    /// <summary>Two-parameter indexer.</summary>
                    public T2 this[int index, T1 key] => default!;

                    /// <summary>Generic method with nested generic parameter.</summary>
                    /// <typeparam name="TM">Method type param.</typeparam>
                    public TM Transform<TM>(T1 seed, Dictionary<string, List<TM>> map) => default!;

                    /// <summary>Method accepting constructed generic nested types.</summary>
                    public void TakeNested(Outer<int, string>.Inner<bool> closed, Outer<T1, T2>.Plain open) { }

                    /// <summary>Generic nested type.</summary>
                    /// <typeparam name="U">Inner type parameter.</typeparam>
                    public class Inner<U>
                    {
                        /// <summary>Inner constructor.</summary>
                        public Inner(T1 a, T2 b, U c) { }

                        /// <summary>Inner generic method.</summary>
                        public void Combine<V>(T1 a, U b, V c) { }
                    }

                    /// <summary>Non-generic nested type inside generic outer.</summary>
                    public class Plain
                    {
                        /// <summary>Plain method.</summary>
                        public void Ping(T1 first) { }
                    }
                }

                /// <summary>Signature edge cases.</summary>
                public unsafe class Signatures : IDisposable, IGenericContract<string>
                {
                    /// <summary>By-ref parameters.</summary>
                    public void ByRefs(ref int a, out string b, in DateTime c) { b = string.Empty; }

                    /// <summary>Pointer parameters.</summary>
                    public void Pointers(int* p, void** pp, ref int* rp) { }

                    /// <summary>One-dimensional array.</summary>
                    public void Array1D(int[] a) { }

                    /// <summary>Two-dimensional array.</summary>
                    public void Array2D(int[,] a) { }

                    /// <summary>Three-dimensional array.</summary>
                    public void Array3D(int[,,] a) { }

                    /// <summary>Jagged array.</summary>
                    public void Jagged(int[][] a) { }

                    /// <summary>Array of 2D arrays.</summary>
                    public void JaggedOf2D(int[][,] a) { }

                    /// <summary>2D array of 1D arrays.</summary>
                    public void Array2DOf1D(int[,][] a) { }

                    /// <summary>Implicit string conversion.</summary>
                    public static implicit operator string(Signatures s) => string.Empty;

                    /// <summary>Explicit int conversion.</summary>
                    public static explicit operator int(Signatures s) => 0;

                    /// <summary>Explicit IDisposable implementation.</summary>
                    void IDisposable.Dispose() { }

                    /// <summary>Explicit generic interface implementation.</summary>
                    int IGenericContract<string>.Compute(string value) => value.Length;
                }

                /// <summary>Generic explicit interface implementation.</summary>
                public class Box<T> : IGenericContract<T>
                {
                    /// <summary>Computes for generic box.</summary>
                    int IGenericContract<T>.Compute(T value) => 1;
                }

                /// <summary>Matrix explicit interface implementation.</summary>
                public class Matrix : IGenericContract<int[,]>
                {
                    /// <summary>Computes for 2D int array.</summary>
                    int IGenericContract<int[,]>.Compute(int[,] value) => value.Length;
                }
            }
            """, allowUnsafe: true);

        var service = new XmlDocService();
        var documentedIds = service.GetDocumentedMemberIds(assemblyPath).ToHashSet(StringComparer.Ordinal);
        using var lease = _contexts.Acquire(assemblyPath);
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        void AssertExactType(Type type, string expectedId, string expectedSummary)
        {
            var id = XmlDocIdBuilder.BuildTypeId(type);
            Assert.Equal(expectedId, id);
            Assert.Contains(id!, documentedIds);
            Assert.Equal(expectedSummary, service.GetXmlDocsForType(type)?.Summary);
        }

        void AssertExactMember(MemberInfo member, string expectedId, string expectedSummary)
        {
            var id = XmlDocIdBuilder.BuildMemberId(member);
            Assert.Equal(expectedId, id);
            Assert.Contains(id!, documentedIds);
            Assert.Equal(expectedSummary, service.GetXmlDocsForMember(member)?.Summary);
        }

        var outer = lease.Assembly.GetType("Acme.Docs.Outer`2")!;
        var inner = lease.Assembly.GetType("Acme.Docs.Outer`2+Inner`1")!;
        var plain = lease.Assembly.GetType("Acme.Docs.Outer`2+Plain")!;
        var sigs = lease.Assembly.GetType("Acme.Docs.Signatures")!;

        AssertExactType(outer, "T:Acme.Docs.Outer`2", "Generic outer type.");
        Assert.Equal(["T1", "T2"], service.GetXmlDocsForType(outer)?.TypeParams?.Select(t => t.Name));
        AssertExactType(inner, "T:Acme.Docs.Outer`2.Inner`1", "Generic nested type.");
        AssertExactType(plain, "T:Acme.Docs.Outer`2.Plain", "Non-generic nested type inside generic outer.");

        AssertExactMember(outer.TypeInitializer!, "M:Acme.Docs.Outer`2.#cctor", "Static initializer for Outer.");
        var ctors = outer.GetConstructors(All).Where(c => !c.IsStatic).ToArray();
        AssertExactMember(ctors.Single(c => c.GetParameters().Length == 0), "M:Acme.Docs.Outer`2.#ctor", "Parameterless Outer ctor.");
        AssertExactMember(ctors.Single(c => c.GetParameters().Length == 2), "M:Acme.Docs.Outer`2.#ctor(`0,`1)", "Parameterized Outer ctor.");

        AssertExactMember(outer.GetField("ValueField", All)!, "F:Acme.Docs.Outer`2.ValueField", "Generic field.");
        AssertExactMember(outer.GetEvent("Changed", All)!, "E:Acme.Docs.Outer`2.Changed", "Generic event.");

        var indexers = outer.GetProperties(All).Where(p => p.Name == "Item").ToArray();
        AssertExactMember(indexers.Single(p => p.GetIndexParameters().Length == 1), "P:Acme.Docs.Outer`2.Item(System.Int32)", "Single-parameter indexer.");
        AssertExactMember(indexers.Single(p => p.GetIndexParameters().Length == 2), "P:Acme.Docs.Outer`2.Item(System.Int32,`0)", "Two-parameter indexer.");

        var transform = outer.GetMethod("Transform", All)!;
        AssertExactMember(
            transform,
            "M:Acme.Docs.Outer`2.Transform``1(`0,System.Collections.Generic.Dictionary{System.String,System.Collections.Generic.List{``0}})",
            "Generic method with nested generic parameter.");
        Assert.Equal(["TM"], service.GetXmlDocsForMember(transform)?.TypeParams?.Select(t => t.Name));

        AssertExactMember(
            outer.GetMethod("TakeNested", All)!,
            "M:Acme.Docs.Outer`2.TakeNested(Acme.Docs.Outer{System.Int32,System.String}.Inner{System.Boolean},Acme.Docs.Outer{`0,`1}.Plain)",
            "Method accepting constructed generic nested types.");
        AssertExactMember(inner.GetConstructors(All).Single(), "M:Acme.Docs.Outer`2.Inner`1.#ctor(`0,`1,`2)", "Inner constructor.");
        AssertExactMember(inner.GetMethod("Combine", All)!, "M:Acme.Docs.Outer`2.Inner`1.Combine``1(`0,`2,``0)", "Inner generic method.");
        AssertExactMember(plain.GetMethod("Ping", All)!, "M:Acme.Docs.Outer`2.Plain.Ping(`0)", "Plain method.");

        AssertExactMember(sigs.GetMethod("ByRefs", All)!, "M:Acme.Docs.Signatures.ByRefs(System.Int32@,System.String@,System.DateTime@)", "By-ref parameters.");
        AssertExactMember(sigs.GetMethod("Pointers", All)!, "M:Acme.Docs.Signatures.Pointers(System.Int32*,System.Void**,System.Int32*@)", "Pointer parameters.");
        AssertExactMember(sigs.GetMethod("Array1D", All)!, "M:Acme.Docs.Signatures.Array1D(System.Int32[])", "One-dimensional array.");
        AssertExactMember(sigs.GetMethod("Array2D", All)!, "M:Acme.Docs.Signatures.Array2D(System.Int32[0:,0:])", "Two-dimensional array.");
        AssertExactMember(sigs.GetMethod("Array3D", All)!, "M:Acme.Docs.Signatures.Array3D(System.Int32[0:,0:,0:])", "Three-dimensional array.");
        AssertExactMember(sigs.GetMethod("Jagged", All)!, "M:Acme.Docs.Signatures.Jagged(System.Int32[][])", "Jagged array.");
        AssertExactMember(sigs.GetMethod("JaggedOf2D", All)!, "M:Acme.Docs.Signatures.JaggedOf2D(System.Int32[0:,0:][])", "Array of 2D arrays.");
        AssertExactMember(sigs.GetMethod("Array2DOf1D", All)!, "M:Acme.Docs.Signatures.Array2DOf1D(System.Int32[][0:,0:])", "2D array of 1D arrays.");
        AssertExactMember(sigs.GetMethod("op_Implicit", All)!, "M:Acme.Docs.Signatures.op_Implicit(Acme.Docs.Signatures)~System.String", "Implicit string conversion.");
        AssertExactMember(sigs.GetMethod("op_Explicit", All)!, "M:Acme.Docs.Signatures.op_Explicit(Acme.Docs.Signatures)~System.Int32", "Explicit int conversion.");

        var explicitDispose = sigs.GetMethods(All).Single(m => m.Name.EndsWith("Dispose", StringComparison.Ordinal));
        var explicitCompute = sigs.GetMethods(All).Single(m => m.Name.EndsWith("Compute", StringComparison.Ordinal));
        AssertExactMember(explicitDispose, "M:Acme.Docs.Signatures.System#IDisposable#Dispose", "Explicit IDisposable implementation.");
        AssertExactMember(explicitCompute, "M:Acme.Docs.Signatures.Acme#Docs#IGenericContract{System#String}#Compute(System.String)", "Explicit generic interface implementation.");

        var box = lease.Assembly.GetType("Acme.Docs.Box`1")!;
        var boxCompute = box.GetMethods(All).Single(m => m.Name.EndsWith("Compute", StringComparison.Ordinal));
        AssertExactMember(boxCompute, "M:Acme.Docs.Box`1.Acme#Docs#IGenericContract{T}#Compute(`0)", "Computes for generic box.");

        var matrix = lease.Assembly.GetType("Acme.Docs.Matrix")!;
        var matrixCompute = matrix.GetMethods(All).Single(m => m.Name.EndsWith("Compute", StringComparison.Ordinal));
        AssertExactMember(matrixCompute, "M:Acme.Docs.Matrix.Acme#Docs#IGenericContract{System#Int32[,]}#Compute(System.Int32[0:,0:])", "Computes for 2D int array.");
    }

    [Fact]
    public void ExactFallback_DoesNotMatchPrefixNeighbors()
    {
        var assemblyPath = EmitAssembly("Acme.Fallback", """
            namespace Acme.Fallback
            {
                public class Reader
                {
                    public void Read() { }

                    /// <summary>Reads all text.</summary>
                    public string ReadAllText() => string.Empty;

                    /// <summary>Reads asynchronously.</summary>
                    public string ReadAsync() => string.Empty;

                    public void Parse(int value) { }

                    /// <summary>Parses a string.</summary>
                    public void Parse(string text) { }
                }
            }
            """);

        var service = new XmlDocService();
        using var lease = _contexts.Acquire(assemblyPath);
        var reader = lease.Assembly.GetType("Acme.Fallback.Reader")!;

        Assert.Null(service.GetXmlDocsForMember(reader.GetMethod("Read")!));

        var parseInt = reader.GetMethods().Single(m => m.Name == "Parse" && m.GetParameters()[0].ParameterType.Name == "Int32");
        Assert.Equal("Parses a string.", service.GetXmlDocsForMember(parseInt)?.Summary);
    }

    [Fact]
    public void InlineTags_AndRichSections_AreRenderedAndExtracted()
    {
        var assemblyPath = WriteXmlOnly("Acme.Inline", """
            <member name="M:Acme.Inline.Helper.Format``1(``0,System.String)">
              <summary>
                <para>Formats <paramref name="value"/> of type <typeparamref name="T"/> as a <see cref="T:System.String"/>.</para>
                <para>Returns <see langword="null"/> when <paramref name="pattern"/> is <c>empty</c>, see <see href="https://example.com/fmt">the format guide</see> or <see cref="T:System.IFormattable">custom label</see>.</para>
              </summary>
              <typeparam name="T">The input type implementing <see cref="T:System.IFormattable"/>.</typeparam>
              <param name="value">Value of <typeparamref name="T"/> to format.</param>
              <param name="pattern">Format string or <see langword="null"/>.</param>
              <returns>Formatted <see cref="T:System.String"/>.</returns>
              <exception cref="T:System.ArgumentNullException">Thrown when <paramref name="value"/> is <see langword="null"/>.</exception>
              <exception cref="T:System.FormatException">Thrown when <paramref name="pattern"/> is invalid.</exception>
              <example>Call <c>Helper.Format(42, "D4")</c> to obtain <c>"0042"</c>.</example>
            </member>
            """);

        var docs = new XmlDocService().GetXmlDocsById(assemblyPath, "M:Acme.Inline.Helper.Format``1(``0,System.String)")!;

        Assert.Equal(
            "Formats value of type T as a System.String.\n\nReturns null when pattern is `empty`, see the format guide or custom label.",
            docs.Summary);
        Assert.Equal([("T", "The input type implementing System.IFormattable.")], docs.TypeParams!.Select(p => (p.Name, p.Text)));
        Assert.Equal(
            [("value", "Value of T to format."), ("pattern", "Format string or null.")],
            docs.Params.Select(p => (p.Name, p.Text)));
        Assert.Equal("Formatted System.String.", docs.Returns);
        Assert.Equal(
            [
                ("System.ArgumentNullException", "Thrown when value is null."),
                ("System.FormatException", "Thrown when pattern is invalid.")
            ],
            docs.Exceptions!.Select(e => (e.Type, e.Text)));
        Assert.Equal(["Call `Helper.Format(42, \"D4\")` to obtain `\"0042\"`."], docs.Examples!);
    }

    [Fact]
    public void EmptySummaryAndParam_DoNotBlockInheritDocFallback()
    {
        var assemblyPath = WriteXmlOnly("Acme.EmptyTags", """
            <member name="M:Acme.Base.Run(System.Int32)">
              <summary>Base summary.</summary>
              <param name="count">Base count.</param>
              <returns>Base returns.</returns>
            </member>
            <member name="M:Acme.Derived.Run(System.Int32)">
              <inheritdoc cref="M:Acme.Base.Run(System.Int32)"/>
              <summary>   </summary>
              <param name="count"></param>
            </member>
            """);

        var docs = new XmlDocService().GetXmlDocsById(assemblyPath, "M:Acme.Derived.Run(System.Int32)")!;

        Assert.Equal("Base summary.", docs.Summary);
        Assert.Equal("Base returns.", docs.Returns);
        Assert.Equal([("count", "Base count.")], docs.Params.Select(p => (p.Name, p.Text)));
    }

    [Fact]
    public void BareInheritDoc_TraversesBaseClassesGenericInterfacesAndConstructors()
    {
        var assemblyPath = EmitAssembly("Acme.Inherit", """
            using System;

            namespace Acme.Inherit
            {
                /// <summary>Base contract for workers.</summary>
                /// <typeparam name="T">Item type.</typeparam>
                public interface IWorker<T>
                {
                    /// <summary>Processes an item.</summary>
                    /// <param name="item">The item to process.</param>
                    /// <returns>True when processed.</returns>
                    /// <exception cref="ArgumentNullException">Thrown when <paramref name="item"/> is <see langword="null"/>.</exception>
                    bool Process(T item);

                    /// <summary>Gets an item by index.</summary>
                    /// <param name="index">Zero-based index.</param>
                    T this[int index] { get; }

                    /// <summary>Worker name.</summary>
                    string Name { get; }

                    /// <summary>Raised on work completion.</summary>
                    event EventHandler? Completed;
                }

                /// <summary>Abstract base worker.</summary>
                public abstract class BaseWorker<T> : IWorker<T>
                {
                    /// <summary>Initializes the worker with a name.</summary>
                    /// <param name="name">Display name.</param>
                    protected BaseWorker(string name) { Name = name; }

                    /// <inheritdoc/>
                    public string Name { get; }

                    /// <inheritdoc/>
                    public event EventHandler? Completed;

                    /// <inheritdoc/>
                    public virtual T this[int index] => default!;

                    /// <inheritdoc/>
                    public virtual bool Process(T item) => true;

                    /// <summary>Converts values generically.</summary>
                    /// <typeparam name="TIn">Input type.</typeparam>
                    /// <typeparam name="TOut">Output type.</typeparam>
                    public virtual TOut Convert<TIn, TOut>(TIn value) => default!;
                }

                /// <inheritdoc/>
                public sealed class StringWorker : BaseWorker<string>
                {
                    /// <inheritdoc/>
                    public StringWorker(string name) : base(name) { }

                    /// <inheritdoc/>
                    /// <remarks>Specialized for strings.</remarks>
                    public override bool Process(string item) => item.Length > 0;

                    /// <inheritdoc/>
                    public override string this[int index] => string.Empty;

                    /// <inheritdoc/>
                    public override TResult Convert<TSource, TResult>(TSource value) => default!;
                }
            }
            """);

        var service = new XmlDocService();
        using var lease = _contexts.Acquire(assemblyPath);
        var worker = lease.Assembly.GetType("Acme.Inherit.StringWorker")!;
        var baseWorker = lease.Assembly.GetType("Acme.Inherit.BaseWorker`1")!;

        Assert.Equal("Abstract base worker.", service.GetXmlDocsForType(worker)?.Summary);

        var ctorDocs = service.GetXmlDocsForMember(worker.GetConstructors().Single())!;
        Assert.Equal("Initializes the worker with a name.", ctorDocs.Summary);
        Assert.Equal([("name", "Display name.")], ctorDocs.Params.Select(p => (p.Name, p.Text)));

        var processDocs = service.GetXmlDocsForMember(worker.GetMethod("Process")!)!;
        Assert.Equal("Processes an item.", processDocs.Summary);
        Assert.Equal("Specialized for strings.", processDocs.Remarks);
        Assert.Equal("True when processed.", processDocs.Returns);
        Assert.Equal([("item", "The item to process.")], processDocs.Params.Select(p => (p.Name, p.Text)));
        Assert.Equal([("System.ArgumentNullException", "Thrown when item is null.")], processDocs.Exceptions!.Select(e => (e.Type, e.Text)));

        var indexerDocs = service.GetXmlDocsForMember(worker.GetProperty("Item")!)!;
        Assert.Equal("Gets an item by index.", indexerDocs.Summary);
        Assert.Equal([("index", "Zero-based index.")], indexerDocs.Params.Select(p => (p.Name, p.Text)));

        Assert.Equal("Worker name.", service.GetXmlDocsForMember(baseWorker.GetProperty("Name")!)?.Summary);
        Assert.Equal("Raised on work completion.", service.GetXmlDocsForMember(baseWorker.GetEvent("Completed")!)?.Summary);

        var convertDocs = service.GetXmlDocsForMember(worker.GetMethod("Convert")!)!;
        Assert.Equal("Converts values generically.", convertDocs.Summary);
        Assert.Equal(["TIn", "TOut"], convertDocs.TypeParams!.Select(p => p.Name));
    }

    [Fact]
    public void BareInheritDoc_ResolvesAcrossReferencedAssemblies()
    {
        var basePath = EmitAssembly("Acme.BaseLib", """
            namespace Acme.BaseLib
            {
                /// <summary>Base type across assembly boundary.</summary>
                public class RemoteBase
                {
                    /// <summary>Remote operation.</summary>
                    /// <param name="id">Identifier.</param>
                    public virtual void Execute(int id) { }
                }
            }
            """);

        var derivedPath = EmitAssembly("Acme.DerivedLib", """
            using Acme.BaseLib;

            namespace Acme.DerivedLib
            {
                /// <inheritdoc/>
                public sealed class LocalDerived : RemoteBase
                {
                    /// <inheritdoc/>
                    public override void Execute(int id) { }
                }
            }
            """, extraReferences: [MetadataReference.CreateFromFile(basePath)]);

        var service = new XmlDocService();
        using var lease = _contexts.Acquire(derivedPath);
        var derived = lease.Assembly.GetType("Acme.DerivedLib.LocalDerived")!;

        Assert.Equal("Base type across assembly boundary.", service.GetXmlDocsForType(derived)?.Summary);
        var methodDocs = service.GetXmlDocsForMember(derived.GetMethod("Execute")!)!;
        Assert.Equal("Remote operation.", methodDocs.Summary);
        Assert.Equal([("id", "Identifier.")], methodDocs.Params.Select(p => (p.Name, p.Text)));
    }

    [Fact]
    public void BareInheritDoc_ResolvesExplicitInterfaceImplementations()
    {
        var assemblyPath = EmitAssembly("Acme.ExplicitInherit", """
            namespace Acme.ExplicitInherit
            {
                public interface IRunner<T>
                {
                    /// <summary>Runs the typed payload.</summary>
                    /// <param name="payload">Payload value.</param>
                    void Run(T payload);
                }

                public sealed class StringRunner : IRunner<string>
                {
                    /// <inheritdoc/>
                    void IRunner<string>.Run(string payload) { }
                }
            }
            """);

        var service = new XmlDocService();
        using var lease = _contexts.Acquire(assemblyPath);
        var runner = lease.Assembly.GetType("Acme.ExplicitInherit.StringRunner")!;
        var explicitRun = runner.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Single(m => m.Name.EndsWith("Run", StringComparison.Ordinal));

        var docs = service.GetXmlDocsForMember(explicitRun)!;
        Assert.Equal("Runs the typed payload.", docs.Summary);
        Assert.Equal([("payload", "Payload value.")], docs.Params.Select(p => (p.Name, p.Text)));
    }

    [Fact]
    public void ConstructedRuntimeGenerics_ResolveOpenEcma334Ids()
    {
        var closedType = typeof(Dictionary<string, List<int>>);
        Assert.Equal("T:System.Collections.Generic.Dictionary`2", XmlDocIdBuilder.BuildTypeId(closedType));

        var closedAdd = typeof(List<int>).GetMethod("Add")!;
        Assert.Equal("M:System.Collections.Generic.List`1.Add(`0)", XmlDocIdBuilder.BuildMemberId(closedAdd));

        var closedGenericMethod = typeof(Enumerable).GetMethods()
            .First(m => m.Name == "First" && m.GetParameters().Length == 1)
            .MakeGenericMethod(typeof(string));
        Assert.Equal(
            "M:System.Linq.Enumerable.First``1(System.Collections.Generic.IEnumerable{``0})",
            XmlDocIdBuilder.BuildMemberId(closedGenericMethod));
    }

    [Fact]
    public void XmlDocTools_SelectsOverloadsByParameterTypes_AndCachesSeparately()
    {
        var assemblyPath = EmitAssembly("Acme.Overloads", """
            namespace Acme.Overloads
            {
                public class Formatter
                {
                    /// <summary>Default ctor.</summary>
                    public Formatter() { }

                    /// <summary>Named ctor.</summary>
                    public Formatter(string name) { }

                    /// <summary>Parameterless format.</summary>
                    public string Format() => string.Empty;

                    /// <summary>String format.</summary>
                    public string Format(string value) => value;

                    /// <summary>Int and bool format.</summary>
                    public string Format(int count, bool upper) => count.ToString();

                    /// <summary>Int indexer.</summary>
                    public string this[int index] => string.Empty;

                    /// <summary>Key indexer.</summary>
                    public string this[string key] => string.Empty;
                }
            }
            """);

        var xmlDocs = new XmlDocService();
        var middleware = TestMiddleware.Fresh;

        string Call(string member, string? parameterTypes) => XmlDocTools.GetXmlDocsForMember(
            xmlDocs, _contexts, middleware, TestHandles.Registry,
            "Acme.Overloads.Formatter", member, parameterTypes: parameterTypes, assemblyPath: assemblyPath).Text();

        static string SummaryOf(string json) =>
            JsonElement.Parse(json).GetProperty("data").GetProperty("docs").GetProperty("summary").GetString()!;

        Assert.Equal("Parameterless format.", SummaryOf(Call("Format", "")));
        Assert.Equal("String format.", SummaryOf(Call("Format", "string")));
        Assert.Equal("String format.", SummaryOf(Call("Format", "System.String")));
        Assert.Equal("Int and bool format.", SummaryOf(Call("Format", "int,bool")));

        Assert.Equal("Default ctor.", SummaryOf(Call(".ctor", "")));
        Assert.Equal("Named ctor.", SummaryOf(Call(".ctor", "string")));

        Assert.Equal("Int indexer.", SummaryOf(Call("Item", "int")));
        Assert.Equal("Key indexer.", SummaryOf(Call("Item", "string")));

        var missing = JsonElement.Parse(Call("Format", "double"));
        Assert.Equal("error", missing.GetProperty("kind").GetString());
        Assert.Equal("OverloadNotFound", missing.GetProperty("code").GetString());
        Assert.Equal(3, missing.GetProperty("recommendedParams").GetProperty("overloads").GetArrayLength());
    }

    [Fact]
    public void XmlDocTools_ParameterTypes_SelectsInheritedOverload_AndDoesNotFallbackForUndocumentedOverload()
    {
        var assemblyPath = EmitAssembly("Acme.InheritedOverloads", """
            namespace Acme.InheritedOverloads
            {
                public class BaseOps
                {
                    /// <summary>Base int overload.</summary>
                    public void Compute(int x) { }
                }

                public class DerivedOps : BaseOps
                {
                    /// <summary>Derived string overload.</summary>
                    public void Compute(string s) { }

                    public void Compute(bool undocumented) { }
                }
            }
            """);

        var xmlDocs = new XmlDocService();
        var middleware = TestMiddleware.Fresh;

        string Call(string? parameterTypes) => XmlDocTools.GetXmlDocsForMember(
            xmlDocs, _contexts, middleware, TestHandles.Registry,
            "Acme.InheritedOverloads.DerivedOps", "Compute", parameterTypes: parameterTypes, assemblyPath: assemblyPath).Text();

        var inherited = JsonElement.Parse(Call("int"));
        Assert.Equal("Base int overload.", inherited.GetProperty("data").GetProperty("docs").GetProperty("summary").GetString());

        var declared = JsonElement.Parse(Call("string"));
        Assert.Equal("Derived string overload.", declared.GetProperty("data").GetProperty("docs").GetProperty("summary").GetString());

        var undocumented = JsonElement.Parse(Call("bool"));
        Assert.Equal("error", undocumented.GetProperty("kind").GetString());
        Assert.Equal("XmlNotFound", undocumented.GetProperty("code").GetString());
    }

    [Fact]
    public void XmlDocTools_ParameterTypes_MatchesExtensionBlockSkeletonSignatures()
    {
        var assemblyPath = EmitAssembly("Acme.ExtDocs", """
            namespace Acme.ExtDocs
            {
                public static class StringExtensions
                {
                    extension(string s)
                    {
                        /// <summary>Shouts the string.</summary>
                        public string Shout() => s.ToUpperInvariant();

                        /// <summary>Picks a character by index.</summary>
                        public char this[int index, bool fromEnd] => fromEnd ? s[s.Length - index - 1] : s[index];
                    }

                    /// <summary>Classic int shout.</summary>
                    public static int Shout(this int value) => value;
                }
            }
            """);

        var xmlDocs = new XmlDocService();
        var middleware = TestMiddleware.Fresh;

        var extShout = JsonElement.Parse(XmlDocTools.GetXmlDocsForMember(
            xmlDocs, _contexts, middleware, TestHandles.Registry,
            "Acme.ExtDocs.StringExtensions", "Shout", parameterTypes: "", assemblyPath: assemblyPath).Text());
        Assert.Equal("Shouts the string.", extShout.GetProperty("data").GetProperty("docs").GetProperty("summary").GetString());

        var extIndexer = JsonElement.Parse(XmlDocTools.GetXmlDocsForMember(
            xmlDocs, _contexts, middleware, TestHandles.Registry,
            "Acme.ExtDocs.StringExtensions", "Item", parameterTypes: "int,bool", assemblyPath: assemblyPath).Text());
        Assert.Equal("Picks a character by index.", extIndexer.GetProperty("data").GetProperty("docs").GetProperty("summary").GetString());
    }

    [Fact]
    public void InheritDoc_SupportsTypeAsMemberInfo_AndCrefChainedToBareInheritDoc()
    {
        var assemblyPath = EmitAssembly("Acme.ChainedInherit", """
            namespace Acme.ChainedInherit
            {
                /// <summary>Base type doc.</summary>
                public interface IService
                {
                    /// <summary>Performs work from interface.</summary>
                    void Work(int count);
                }

                /// <inheritdoc/>
                public class MiddleService : IService
                {
                    /// <inheritdoc/>
                    public void Work(int count) { }
                }

                public static class Facade
                {
                    /// <inheritdoc cref="M:Acme.ChainedInherit.MiddleService.Work(System.Int32)"/>
                    public static void Run(int count) { }
                }
            }
            """);

        var service = new XmlDocService();
        using var lease = _contexts.Acquire(assemblyPath);
        var middle = lease.Assembly.GetType("Acme.ChainedInherit.MiddleService")!;
        var facade = lease.Assembly.GetType("Acme.ChainedInherit.Facade")!;

        Assert.Equal("Base type doc.", service.GetXmlDocsForMember((MemberInfo)middle)?.Summary);
        Assert.Equal("Performs work from interface.", service.GetXmlDocsForMember(facade.GetMethod("Run")!)?.Summary);
    }

    [Fact]
    public void RenderText_NormalizesMultiLineProseIndentation_DedentsCodeBlocks_AndSkipsUnnamedParams()
    {
        var assemblyPath = WriteXmlOnly("Acme.Formatting", """
            <member name="M:Acme.Formatting.Demo.Run(System.Int32)">
              <summary>
                  First line of prose
                  referencing <see cref="T:System.Int32"/>
                  across multiple lines.
              </summary>
              <param>Orphan param without name.</param>
              <param name="x">
                  Multi-line
                  param description.
              </param>
              <example>
                  Usage:
                  <code>
                      if (ready)
                      {
                          Run(1);
                      }
                  </code>
              </example>
            </member>
            """);

        var docs = new XmlDocService().GetXmlDocsById(assemblyPath, "M:Acme.Formatting.Demo.Run(System.Int32)")!;

        Assert.Equal("First line of prose referencing System.Int32 across multiple lines.", docs.Summary);
        Assert.Equal([("x", "Multi-line param description.")], docs.Params.Select(p => (p.Name, p.Text)));
        Assert.Equal(["Usage:\n\nif (ready)\n{\n    Run(1);\n}"], docs.Examples!);
    }

    [Fact]
    public void Cache_EvictsLeastRecentlyUsed_AndPreservesRecentlyAccessed()
    {
        var service = new XmlDocService(maxCachedDocs: 2);
        var pathA = WriteXmlOnly("DocA", """<member name="T:Acme.A"><summary>Original A</summary></member>""");
        var pathB = WriteXmlOnly("DocB", """<member name="T:Acme.B"><summary>Original B</summary></member>""");
        var pathC = WriteXmlOnly("DocC", """<member name="T:Acme.C"><summary>Original C</summary></member>""");

        Assert.Equal("Original A", service.GetXmlDocsById(pathA, "T:Acme.A")?.Summary);
        Assert.Equal("Original B", service.GetXmlDocsById(pathB, "T:Acme.B")?.Summary);

        // Touch A so B becomes the least-recently-used entry.
        Assert.Equal("Original A", service.GetXmlDocsById(pathA, "T:Acme.A")?.Summary);

        // Loading C overflows capacity (2) and must evict B, keeping A and C.
        Assert.Equal("Original C", service.GetXmlDocsById(pathC, "T:Acme.C")?.Summary);
        Assert.Equal(2, service.CachedDocCount);

        // Rewrite A and B with equal byte length and identical mtime so cache hits still return "Original *"
        // while cache misses re-read "Modified *" from disk.
        RewritePreservingStamp(Path.ChangeExtension(pathA, ".xml"), """<member name="T:Acme.A"><summary>Modified A</summary></member>""");
        RewritePreservingStamp(Path.ChangeExtension(pathB, ".xml"), """<member name="T:Acme.B"><summary>Modified B</summary></member>""");

        Assert.Equal("Original A", service.GetXmlDocsById(pathA, "T:Acme.A")?.Summary);
        Assert.Equal("Modified B", service.GetXmlDocsById(pathB, "T:Acme.B")?.Summary);
    }

    [Fact]
    public void Cache_RespectsPlatformPathSensitivity()
    {
        if (PathComparers.Comparison == StringComparison.OrdinalIgnoreCase)
            return;

        var service = new XmlDocService();
        var upper = WriteXmlOnly("CaseDoc", """<member name="T:Acme.X"><summary>Upper</summary></member>""");
        var lower = WriteXmlOnly("casedoc", """<member name="T:Acme.X"><summary>Lower</summary></member>""");

        Assert.Equal("Upper", service.GetXmlDocsById(upper, "T:Acme.X")?.Summary);
        Assert.Equal("Lower", service.GetXmlDocsById(lower, "T:Acme.X")?.Summary);
    }

    private string EmitAssembly(
        string assemblyName,
        string source,
        bool allowUnsafe = false,
        IReadOnlyList<MetadataReference>? extraReferences = null)
    {
        Directory.CreateDirectory(_directory);
        var assemblyPath = Path.Combine(_directory, $"{assemblyName}.dll");
        var references = PdbFixtures.PlatformReferences();
        if (extraReferences != null)
            references = [.. references, .. extraReferences];

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Diagnose))],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: allowUnsafe,
                nullableContextOptions: NullableContextOptions.Enable,
                deterministic: true));

        using var peStream = File.Create(assemblyPath);
        using var xmlStream = File.Create(Path.ChangeExtension(assemblyPath, ".xml"));
        var result = compilation.Emit(peStream, xmlDocumentationStream: xmlStream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return assemblyPath;
    }

    private string WriteXmlOnly(string assemblyName, string members)
    {
        Directory.CreateDirectory(_directory);
        var assemblyPath = Path.Combine(_directory, $"{assemblyName}.dll");
        File.WriteAllText(
            Path.ChangeExtension(assemblyPath, ".xml"),
            $"<?xml version=\"1.0\"?><doc><members>{members}</members></doc>");
        return assemblyPath;
    }

    private static void RewritePreservingStamp(string xmlPath, string members)
    {
        var originalStamp = File.GetLastWriteTimeUtc(xmlPath);
        File.WriteAllText(xmlPath, $"<?xml version=\"1.0\"?><doc><members>{members}</members></doc>");
        File.SetLastWriteTimeUtc(xmlPath, originalStamp);
    }
}
