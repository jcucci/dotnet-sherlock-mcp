using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sherlock.MCP.Footprint;

public sealed class ApiDiffCorpus : IDisposable
{
    private readonly string _directory;

    private ApiDiffCorpus(string directory, string leftPath, string rightPath)
    {
        _directory = directory;
        LeftPath = leftPath;
        RightPath = rightPath;
    }

    public string LeftPath { get; }

    public string RightPath { get; }

    public static ApiDiffCorpus EmitDeterministicPair()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sherlock-footprint-apidiff", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        var leftPath = Path.Combine(dir, "Acme.Platform.v1.dll");
        var rightPath = Path.Combine(dir, "Acme.Platform.v2.dll");

        Compile(BuildSource(isV2: false), "Acme.Platform", leftPath);
        Compile(BuildSource(isV2: true), "Acme.Platform", rightPath);

        return new ApiDiffCorpus(dir, leftPath, rightPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }

    private static string BuildSource(bool isV2)
    {
        var sb = new StringBuilder();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine("namespace Acme.Platform");
        sb.AppendLine("{");

        // 16 unchanged domain services/models (~130 public members) to represent realistic API surface volume.
        for (var i = 1; i <= 16; i++)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"    public sealed class DomainEntity{i:D2}");
            sb.AppendLine("    {");
            sb.AppendLine(CultureInfo.InvariantCulture, $"        public DomainEntity{i:D2}(string id, string name, DateTimeOffset createdAt) {{ Id = id; Name = name; CreatedAt = createdAt; }}");
            sb.AppendLine("        public string Id { get; }");
            sb.AppendLine("        public string Name { get; set; }");
            sb.AppendLine("        public DateTimeOffset CreatedAt { get; }");
            sb.AppendLine("        public int Version { get; set; }");
            sb.AppendLine("        public bool IsActive { get; set; }");
            sb.AppendLine("        public IReadOnlyDictionary<string, string> Tags { get; set; } = new Dictionary<string, string>();");
            sb.AppendLine("        public bool Validate(out string? error) { error = null; return true; }");
            sb.AppendLine("        public string FormatSummary(bool includeTimestamp = false) => Name;");
            if (isV2)
            {
                sb.AppendLine("        public string? CorrelationId { get; set; }");
                sb.AppendLine("        public DateTimeOffset? UpdatedAt { get; set; }");
                sb.AppendLine("        public bool TryGetTag(string key, out string? value) { value = null; return false; }");
                sb.AppendLine("        public string ToAuditRecord(bool includeTags = false) => Name;");
            }

            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // Types with realistic breaking and non-breaking release changes.
        if (!isV2)
        {
            sb.AppendLine("""
                    public class LegacyClient
                    {
                        public string Endpoint { get; set; } = "";
                        public Task<string> FetchAsync(string id, CancellationToken ct = default) => Task.FromResult(id);
                    }

                    public class PipelineHook
                    {
                        public virtual void OnBeforeExecute(string operationName) { }
                        public virtual void OnAfterExecute(string operationName, long elapsedMs) { }
                    }

                    public interface IOrderRepository
                    {
                        Task<DomainEntity01?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
                        Task SaveAsync(DomainEntity01 entity, CancellationToken cancellationToken = default);
                    }

                    public class OrderProcessor
                    {
                        public OrderProcessor(IOrderRepository repository) { }
                        public int MaxRetries { get; set; } = 3;
                        public string Region { get; set; } = "us-east";
                        public Task<bool> SubmitAsync(string orderId, int priority) => Task.FromResult(true);
                        public long EstimateCostCents(string orderId) => 0;
                        public void CancelLegacy(string orderId) { }
                    }
                """);
        }
        else
        {
            sb.AppendLine("""
                    // Breaking 1: LegacyClient removed.
                    // Breaking 2: PipelineHook sealed (was inheritable).
                    public sealed class PipelineHook
                    {
                        public void OnBeforeExecute(string operationName) { }
                        public void OnAfterExecute(string operationName, long elapsedMs) { }
                    }

                    // Breaking 3: New abstract member added to IOrderRepository.
                    public interface IOrderRepository
                    {
                        Task<DomainEntity01?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
                        Task SaveAsync(DomainEntity01 entity, CancellationToken cancellationToken = default);
                        Task<IReadOnlyList<DomainEntity01>> ListRecentAsync(int limit, CancellationToken cancellationToken = default);
                    }

                    public class OrderProcessor
                    {
                        public OrderProcessor(IOrderRepository repository) { }
                        public int MaxRetries { get; set; } = 3;
                        // Breaking 4: setter removed from Region.
                        public string Region { get; } = "us-east";
                        // Breaking 5: parameter type changed (int -> long).
                        public Task<bool> SubmitAsync(string orderId, long priority) => Task.FromResult(true);
                        // Breaking 6: return type changed (long -> decimal).
                        public decimal EstimateCostCents(string orderId) => 0m;
                        // Breaking 7: CancelLegacy removed.
                        // Non-breaking additions:
                        public Task<bool> SubmitBatchAsync(IReadOnlyList<string> orderIds, CancellationToken ct = default) => Task.FromResult(true);
                        public Task<bool> CancelAsync(string orderId, string reason, CancellationToken ct = default) => Task.FromResult(true);
                    }

                    public sealed class TelemetrySnapshot
                    {
                        public long ProcessedCount { get; init; }
                        public long FailedCount { get; init; }
                        public double MeanLatencyMs { get; init; }
                    }

                    public sealed class BatchImportOptions
                    {
                        public int MaxDegreeOfParallelism { get; set; } = 4;
                        public bool ContinueOnError { get; set; }
                        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
                    }
                """);
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void Compile(string source, string assemblyName, string outputPath)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = TrustedPlatformReferences();

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));

        var emit = compilation.Emit(outputPath);
        if (!emit.Success)
        {
            var diagnostics = string.Join(Environment.NewLine, emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Failed to emit API diff corpus assembly '{assemblyName}':\n{diagnostics}");
        }
    }

    private static MetadataReference[] TrustedPlatformReferences()
    {
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Private.CoreLib.dll",
            "System.Runtime.dll",
            "System.Collections.dll",
            "System.Threading.Tasks.dll",
            "netstandard.dll"
        };

        return tpa
            .Where(path => needed.Contains(Path.GetFileName(path)))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
    }
}
