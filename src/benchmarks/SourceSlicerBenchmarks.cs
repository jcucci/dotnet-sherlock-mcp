using BenchmarkDotNet.Attributes;
using Sherlock.MCP.Runtime.SourceLink;

namespace Sherlock.MCP.Benchmarks;

public class SourceSlicerBenchmarks
{
    public const string Small = "small";
    public const string Medium = "medium";
    public const string Large = "large";

    private string _sourceText = string.Empty;
    private ParsedSourceDocument _parsed = null!;
    private MemberSourceLocation _location = null!;

    [Params(Small, Medium, Large)]
    public string FileSize { get; set; } = Medium;

    [GlobalSetup]
    public void Setup()
    {
        (string relativePath, int anchorLine) = FileSize switch
        {
            Small => (Path.Combine("src", "runtime", "SourceLink", "SourceSlicer.cs"), 20),
            Medium => (Path.Combine("src", "runtime", "MemberAnalysisService.cs"), 47),
            Large => (Path.Combine("src", "runtime", "SourceLink", "CSharpMemberScanner.cs"), 10),
            _ => throw new ArgumentOutOfRangeException(nameof(FileSize), FileSize, "Unknown file size")
        };

        string fullPath = BenchmarkCorpus.RepoFile(relativePath);
        _sourceText = File.ReadAllText(fullPath);
        _parsed = SourceSlicer.Parse(_sourceText);
        var doc = new SourceDocument(fullPath, Guid.Empty, [], null, null);
        _location = new MemberSourceLocation(doc, StartLine: anchorLine, EndLine: anchorLine + 5, AnchorLine: anchorLine);

        SourceSlice check = _parsed.Slice(_location);
        if (string.IsNullOrWhiteSpace(check.Text))
            throw new InvalidOperationException($"SourceSlicer returned empty slice for {relativePath}:{anchorLine}");
    }

    [Benchmark(Baseline = true)]
    public SourceSlice ParseAndSlice() => SourceSlicer.Slice(_sourceText, _location);

    [Benchmark]
    public SourceSlice SlicePreparsed() => _parsed.Slice(_location);
}
