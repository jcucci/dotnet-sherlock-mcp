namespace Sherlock.MCP.Footprint.Models;

public sealed record ArchitectureBaselineReport(
    ArchitectureBaselineReport.StartupLatencyMetrics FullProfileStartup,
    ArchitectureBaselineReport.StartupLatencyMetrics CoreProfileStartup,
    ArchitectureBaselineReport.BinaryFootprintMetrics BinaryFootprint,
    ArchitectureBaselineReport.MetadataIsolationCheck MetadataIsolation,
    IReadOnlyList<ArchitectureBaselineReport.BenchmarkRow> Benchmarks)
{
    public sealed record StartupLatencyMetrics(
        string Profile,
        int Runs,
        double MinMs,
        double MedianMs,
        double P95Ms,
        double MaxMs,
        IReadOnlyList<double> SamplesMs);

    public sealed record BinaryFootprintMetrics(
        string ServerOutputDirectory,
        int OutputAssemblyCount,
        long ServerDllBytes,
        long RuntimeDllBytes,
        long TotalOutputDllBytes,
        long? NupkgBytes,
        string? NupkgFileName,
        bool RoslynReferencedByServer,
        bool RoslynReferencedByRuntime,
        string Notes);

    public sealed record MetadataIsolationCheck(
        string InspectedAssemblyPath,
        string InspectedAssemblyName,
        int InspectedTypeCount,
        bool LoadedIntoAppDomainBefore,
        bool LoadedIntoAppDomainAfter,
        bool Isolated);

    public sealed record BenchmarkRow(
        string TypeName,
        string Method,
        string Parameters,
        double MeanNanoseconds,
        double? MedianNanoseconds,
        double? StdDevNanoseconds,
        long? AllocatedBytes);
}
