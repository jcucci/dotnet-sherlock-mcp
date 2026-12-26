using System.Globalization;
using System.Text.Json;
using Sherlock.MCP.Footprint;

namespace Sherlock.MCP.Tests;

public class ShowcaseDataTests
{
    [Fact]
    public void ShowcaseSummaryJson_CheckedInArtifacts_MatchesFootprintAndEval()
    {
        var repoRoot = ResolveRepoRoot();
        var footprintPath = Path.Combine(repoRoot, "src", "docs", "context-footprint.json");
        var evalPath = Path.Combine(repoRoot, "src", "docs", "agent-evaluation.json");
        var summaryPath = Path.Combine(repoRoot, "src", "docs", "showcase", "data", "summary.json");

        Assert.True(File.Exists(footprintPath), $"Missing {footprintPath}");
        Assert.True(File.Exists(evalPath), $"Missing {evalPath}");
        Assert.True(File.Exists(summaryPath), $"Missing {summaryPath}");

        var summaryText = File.ReadAllText(summaryPath);
        Assert.DoesNotContain(int.MaxValue.ToString(CultureInfo.InvariantCulture), summaryText);

        using var footprint = JsonDocument.Parse(File.ReadAllText(footprintPath));
        using var eval = JsonDocument.Parse(File.ReadAllText(evalPath));
        using var summary = JsonDocument.Parse(summaryText);

        var kpis = summary.RootElement.GetProperty("headlineKpis");
        var discovery = footprint.RootElement.GetProperty("discovery");
        var fullProfile = discovery.GetProperty("fullProfile");
        var coreProfile = discovery.GetProperty("coreProfile");
        var equivalence = discovery.GetProperty("equivalence");

        Assert.Equal(
            fullProfile.GetProperty("totalUpfrontWireResult").GetProperty("cl100kTokens").GetInt32(),
            kpis.GetProperty("fullUpfrontTotalCl100k").GetInt32());
        Assert.Equal(
            fullProfile.GetProperty("toolsListWireResult").GetProperty("cl100kTokens").GetInt32(),
            kpis.GetProperty("fullToolsListCl100k").GetInt32());
        Assert.Equal(
            coreProfile.GetProperty("totalUpfrontWireResult").GetProperty("cl100kTokens").GetInt32(),
            kpis.GetProperty("coreUpfrontTotalCl100k").GetInt32());
        Assert.Equal(
            coreProfile.GetProperty("toolsListWireResult").GetProperty("cl100kTokens").GetInt32(),
            kpis.GetProperty("coreToolsListCl100k").GetInt32());
        Assert.Equal(
            equivalence.GetProperty("fullUpfrontEquivalentCSharpLinesCl100k").GetInt32(),
            kpis.GetProperty("fullEquivalentCSharpLinesCl100k").GetInt32());
        Assert.Equal(
            equivalence.GetProperty("coreUpfrontEquivalentCSharpLinesCl100k").GetInt32(),
            kpis.GetProperty("coreEquivalentCSharpLinesCl100k").GetInt32());

        var arms = eval.RootElement.GetProperty("armAggregates")
            .EnumerateArray()
            .ToDictionary(a => a.GetProperty("arm").GetString()!);

        Assert.Equal(arms["baseline"].GetProperty("accuracyMeanPct").GetDouble(), kpis.GetProperty("evalAccuracyBaselinePct").GetDouble());
        Assert.Equal(arms["sherlockCore"].GetProperty("accuracyMeanPct").GetDouble(), kpis.GetProperty("evalAccuracyCorePct").GetDouble());
        Assert.Equal(arms["sherlockFull"].GetProperty("accuracyMeanPct").GetDouble(), kpis.GetProperty("evalAccuracyFullPct").GetDouble());
        Assert.Equal(arms["baseline"].GetProperty("hallucinationRatePct").GetDouble(), kpis.GetProperty("evalHallucinationBaselinePct").GetDouble());
        Assert.Equal(arms["sherlockFull"].GetProperty("hallucinationRatePct").GetDouble(), kpis.GetProperty("evalHallucinationFullPct").GetDouble());
        Assert.Equal(arms["baseline"].GetProperty("estimatedCostUsd").GetProperty("mean").GetDouble(), kpis.GetProperty("evalMeanCostBaselineUsd").GetDouble());
        Assert.Equal(arms["sherlockFull"].GetProperty("estimatedCostUsd").GetProperty("mean").GetDouble(), kpis.GetProperty("evalMeanCostFullUsd").GetDouble());

        var breakEvenScenarios = summary.RootElement
            .GetProperty("agentEvaluation")
            .GetProperty("breakEven")
            .GetProperty("scenarios");
        Assert.Contains(
            breakEvenScenarios.EnumerateArray(),
            s => s.GetProperty("fullBreakEvenLookupsCachedOpenAiCl100k").ValueKind == JsonValueKind.Null);

        var architecture = footprint.RootElement.GetProperty("architecture");
        Assert.Equal(
            architecture.GetProperty("binaryFootprint").GetProperty("nupkgBytes").GetInt64(),
            kpis.GetProperty("nupkgBytes").GetInt64());
        Assert.False(kpis.GetProperty("roslynReferenced").GetBoolean());
        Assert.True(kpis.GetProperty("metadataLoadContextIsolated").GetBoolean());
        Assert.Equal(
            architecture.GetProperty("benchmarks").GetArrayLength(),
            summary.RootElement.GetProperty("runtimeAndSafety").GetProperty("benchmarks").GetArrayLength());
    }

    [Fact]
    public void ShowcaseCsvTables_CheckedInData_ParseAndMatchSourceMetrics()
    {
        var repoRoot = ResolveRepoRoot();
        var footprintPath = Path.Combine(repoRoot, "src", "docs", "context-footprint.json");
        var evalPath = Path.Combine(repoRoot, "src", "docs", "agent-evaluation.json");

        Assert.True(File.Exists(Path.Combine(repoRoot, "src", "docs", "performance-and-context.md")));
        Assert.True(File.Exists(Path.Combine(repoRoot, "src", "docs", "showcase", "README.md")));
        Assert.True(File.Exists(Path.Combine(repoRoot, "src", "docs", "showcase", "jcucci-dev-sherlock.md")));

        using var footprint = JsonDocument.Parse(File.ReadAllText(footprintPath));
        using var eval = JsonDocument.Parse(File.ReadAllText(evalPath));

        var dataDir = Path.Combine(repoRoot, "src", "docs", "showcase", "data");
        var expectedCsvFiles = new Dictionary<string, (int DataRows, int Columns)>
        {
            ["upfront-tax.csv"] = (27, 7),
            ["payload-savings.csv"] = (24, 12),
            ["agent-eval-arms.csv"] = (15, 14),
            ["agent-eval-tasks.csv"] = (eval.RootElement.GetProperty("taskComparisons").GetArrayLength() * 3, 14),
            ["break-even-curve.csv"] = (eval.RootElement.GetProperty("breakEven").GetProperty("multiTurnUpfrontTax").GetArrayLength(), 8),
            ["core-group-crossover.csv"] = (eval.RootElement.GetProperty("breakEven").GetProperty("coreGroupCrossovers").GetArrayLength(), 9),
            ["runtime-benchmarks.csv"] = (footprint.RootElement.GetProperty("architecture").GetProperty("benchmarks").GetArrayLength(), 7)
        };

        foreach (var (fileName, (expectedRows, expectedCols)) in expectedCsvFiles)
        {
            var path = Path.Combine(dataDir, fileName);
            Assert.True(File.Exists(path), $"Missing chart-ready CSV: {path}");

            var rows = ReadCsvRows(path);
            Assert.Equal(expectedRows + 1, rows.Count);
            Assert.All(rows, row => Assert.Equal(expectedCols, row.Count));
        }

        // Verify upfront-tax.csv has no blank cells and matches current full/core tools/list tokens.
        var upfrontRows = ReadCsvRows(Path.Combine(dataDir, "upfront-tax.csv"));
        Assert.All(upfrontRows.Skip(1), row => Assert.All(row, cell => Assert.False(string.IsNullOrWhiteSpace(cell))));

        var fullToolsRow = Assert.Single(upfrontRows, r => r[0] == "post-trim (#172+#173)" && r[1] == "full" && r[2] == "tools/list");
        var coreToolsRow = Assert.Single(upfrontRows, r => r[0] == "post-trim (#172+#173)" && r[1] == "core" && r[2] == "tools/list");
        var discovery = footprint.RootElement.GetProperty("discovery");
        Assert.Equal(
            discovery.GetProperty("fullProfile").GetProperty("toolsListWireResult").GetProperty("cl100kTokens").GetInt32(),
            int.Parse(fullToolsRow[5], CultureInfo.InvariantCulture));
        Assert.Equal(
            discovery.GetProperty("coreProfile").GetProperty("toolsListWireResult").GetProperty("cl100kTokens").GetInt32(),
            int.Parse(coreToolsRow[5], CultureInfo.InvariantCulture));

        // Verify agent-eval-arms.csv overall rows match agent-evaluation.json.
        var armRows = ReadCsvRows(Path.Combine(dataDir, "agent-eval-arms.csv"));
        var arms = eval.RootElement.GetProperty("armAggregates")
            .EnumerateArray()
            .ToDictionary(a => a.GetProperty("arm").GetString()!);
        foreach (var armName in new[] { "baseline", "sherlockCore", "sherlockFull" })
        {
            var row = Assert.Single(armRows, r => r[0] == "overall" && r[1] == armName);
            Assert.Equal(
                arms[armName].GetProperty("accuracyMeanPct").GetDouble(),
                double.Parse(row[3], CultureInfo.InvariantCulture));
            Assert.Equal(
                arms[armName].GetProperty("estimatedCostUsd").GetProperty("mean").GetDouble(),
                double.Parse(row[10], CultureInfo.InvariantCulture));
        }
    }

    private static List<List<string>> ReadCsvRows(string path)
    {
        var rows = new List<List<string>>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var fields = new List<string>();
            var current = new System.Text.StringBuilder();
            var inQuotes = false;
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                if (inQuotes)
                {
                    if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else if (ch == '"')
                    {
                        inQuotes = false;
                    }
                    else
                    {
                        current.Append(ch);
                    }
                }
                else if (ch == '"')
                {
                    inQuotes = true;
                }
                else if (ch == ',')
                {
                    fields.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(ch);
                }
            }

            fields.Add(current.ToString());
            rows.Add(fields);
        }

        return rows;
    }

    private static string ResolveRepoRoot()
    {
        var baselinePath = CorpusLocator.TryFindDefaultBaselinePath();
        Assert.NotNull(baselinePath);
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(baselinePath)!, "..", ".."));
    }
}
