using Sherlock.MCP.Runtime;

namespace Sherlock.MCP.Tests;

public sealed class XmlDocInheritanceTests : IDisposable
{
    private readonly string _directory = TestHandles.NewStateDirectory();

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void InheritDoc_FillsOnlyMissingFields()
    {
        var assemblyPath = WriteDocs("""
            <member name="M:Acme.Base.Run(System.Int32)">
              <summary>Base summary.</summary>
              <remarks>Base remarks.</remarks>
              <returns>Base returns.</returns>
              <param name="count">Base count.</param>
              <param name="mode">Base mode.</param>
            </member>
            <member name="M:Acme.Derived.Run(System.Int32)">
              <inheritdoc cref="M:Acme.Base.Run(System.Int32)"/>
              <remarks>Derived remarks.</remarks>
              <param name="count">Derived count.</param>
            </member>
            """);

        var docs = new XmlDocService().GetXmlDocsById(assemblyPath, "M:Acme.Derived.Run(System.Int32)")!;

        Assert.Equal("Base summary.", docs.Summary);
        Assert.Equal("Derived remarks.", docs.Remarks);
        Assert.Equal("Base returns.", docs.Returns);
        Assert.Equal([("count", "Derived count."), ("mode", "Base mode.")], docs.Params.Select(p => (p.Name, p.Text)));
    }

    [Fact]
    public void InheritDoc_CycleStops()
    {
        var assemblyPath = WriteDocs("""
            <member name="T:Acme.A"><inheritdoc cref="T:Acme.B"/></member>
            <member name="T:Acme.B"><inheritdoc cref="T:Acme.A"/></member>
            """);

        Assert.Null(new XmlDocService().GetXmlDocsById(assemblyPath, "T:Acme.A")!.Summary);
    }

    private string WriteDocs(string members)
    {
        Directory.CreateDirectory(_directory);
        var assemblyPath = Path.Combine(_directory, "Acme.dll");
        File.WriteAllText(Path.ChangeExtension(assemblyPath, ".xml"), $"<?xml version=\"1.0\"?><doc><members>{members}</members></doc>");
        return assemblyPath;
    }
}
