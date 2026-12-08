using System.Reflection;
using System.Reflection.Metadata;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.Il;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Tests;

public class MetadataReaderCacheTests
{
    private readonly string _testAssemblyPath = Assembly.GetExecutingAssembly().Location;
    private readonly string _runtimeAssemblyPath = typeof(RuntimeOptions).Assembly.Location;

    [Fact]
    public void AcquireMetadata_Reuses_Reader_For_Unchanged_File()
    {
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions());

        MetadataReader first;
        MetadataReader second;
        using (var lease = provider.AcquireMetadata(_testAssemblyPath))
            first = lease.Reader;
        using (var lease = provider.AcquireMetadata(_testAssemblyPath))
            second = lease.Reader;

        Assert.Same(first, second);
    }

    [Fact]
    public void AcquireMetadata_Returns_Fresh_Reader_After_File_Change()
    {
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions());
        var tempPath = Path.Combine(Path.GetTempPath(), $"sherlock-md-fresh-{Guid.NewGuid():N}.dll");
        try
        {
            File.Copy(_testAssemblyPath, tempPath);
            string firstName;
            using (var lease = provider.AcquireMetadata(tempPath))
                firstName = AssemblyName(lease.Reader);

            File.Delete(tempPath);
            File.Copy(_runtimeAssemblyPath, tempPath);
            File.SetLastWriteTimeUtc(tempPath, DateTime.UtcNow.AddSeconds(5));
            string secondName;
            using (var lease = provider.AcquireMetadata(tempPath))
                secondName = AssemblyName(lease.Reader);

            Assert.NotEqual(firstName, secondName);
            Assert.Equal(typeof(RuntimeOptions).Assembly.GetName().Name, secondName);
        }
        finally
        {
            provider.Dispose();
            File.Delete(tempPath);
        }
    }

    [Fact]
    public void AcquireMetadata_CachesStateMachineMap_AndRefreshesOnFileChange()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"sherlock-sm-cache-{Guid.NewGuid():N}.dll");
        File.Copy(_testAssemblyPath, tempPath);
        var provider = new SharedInspectionContextProvider(new RuntimeOptions());
        try
        {
            object first;
            object second;
            using (var lease = provider.AcquireMetadata(tempPath)) first = lease.StateMachines;
            using (var lease = provider.AcquireMetadata(tempPath)) second = lease.StateMachines;

            Assert.Same(first, second);

            File.SetLastWriteTimeUtc(tempPath, File.GetLastWriteTimeUtc(tempPath).AddSeconds(5));
            object third;
            using (var lease = provider.AcquireMetadata(tempPath)) third = lease.StateMachines;

            Assert.NotSame(first, third);
        }
        finally
        {
            provider.Dispose();
            File.Delete(tempPath);
        }
    }

    [Fact]
    public void AcquireMetadata_Evicts_Idle_Readers_But_Keeps_Leased_Ones_Usable()
    {
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions { MaxLoadedAssemblies = 1 });

        var held = provider.AcquireMetadata(_testAssemblyPath);
        var heldReader = held.Reader;
        using (provider.AcquireMetadata(_runtimeAssemblyPath)) { }

        Assert.Equal(AssemblyName(heldReader), Assembly.GetExecutingAssembly().GetName().Name);
        held.Dispose();

        using (provider.AcquireMetadata(_runtimeAssemblyPath)) { }
        using var reacquired = provider.AcquireMetadata(_testAssemblyPath);

        Assert.NotSame(heldReader, reacquired.Reader);
    }

    [Fact]
    public void AcquireMetadata_Lease_Survives_Provider_Dispose_Until_Released()
    {
        var provider = new SharedInspectionContextProvider(new RuntimeOptions());
        using var lease = provider.AcquireMetadata(_testAssemblyPath);

        provider.Dispose();

        Assert.Equal(Assembly.GetExecutingAssembly().GetName().Name, AssemblyName(lease.Reader));
        Assert.NotEmpty(lease.Reader.TypeDefinitions);
    }

    [Fact]
    public void AcquireMetadata_Missing_File_Throws_FileNotFound()
    {
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions());

        Assert.Throws<FileNotFoundException>(() =>
            provider.AcquireMetadata(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.dll")));
    }

    [Fact]
    public void AcquireMetadata_Invalid_Image_Throws_And_Is_Not_Cached()
    {
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions());
        var tempPath = Path.Combine(Path.GetTempPath(), $"sherlock-md-invalid-{Guid.NewGuid():N}.dll");
        try
        {
            File.WriteAllBytes(tempPath, new byte[] { 0x4D, 0x5A, 0x00, 0x01, 0x02, 0x03 });
            Assert.Throws<BadImageFormatException>(() => provider.AcquireMetadata(tempPath));

            File.Copy(_testAssemblyPath, tempPath, overwrite: true);
            File.SetLastWriteTimeUtc(tempPath, DateTime.UtcNow.AddSeconds(5));
            using var lease = provider.AcquireMetadata(tempPath);

            Assert.Equal(Assembly.GetExecutingAssembly().GetName().Name, AssemblyName(lease.Reader));
        }
        finally
        {
            provider.Dispose();
            File.Delete(tempPath);
        }
    }

    [Fact]
    public void AcquireMetadata_Handles_Concurrent_Acquire()
    {
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions { MaxLoadedAssemblies = 2 });
        var paths = new[]
        {
            _testAssemblyPath,
            _runtimeAssemblyPath,
            typeof(Sherlock.MCP.Server.Shared.CacheKeyHelper).Assembly.Location
        };

        Parallel.For(0, 32, i =>
        {
            using var lease = provider.AcquireMetadata(paths[i % paths.Length]);
            Assert.NotEmpty(AssemblyName(lease.Reader));
        });
    }

    [Fact]
    public void FindInboundCallers_Concurrent_Calls_Match_Serial_Result()
    {
        IIlAnalysisService service = new IlAnalysisService();
        var paths = new[] { _testAssemblyPath, _runtimeAssemblyPath };
        var expected = Describe(service.FindInboundCallers(paths, "Console", new ReverseLookupOptions()).Hits);

        var results = new string[8];
        Parallel.For(0, results.Length, i =>
            results[i] = Describe(service.FindInboundCallers(paths, "Console", new ReverseLookupOptions()).Hits));

        Assert.NotEmpty(expected);
        Assert.All(results, r => Assert.Equal(expected, r));
    }

    [Fact]
    public void Acquire_AfterDispose_ThrowsObjectDisposedException()
    {
        var provider = new SharedInspectionContextProvider(new RuntimeOptions());
        provider.Dispose();
        provider.Dispose();

        Assert.Throws<ObjectDisposedException>(() => provider.Acquire(_testAssemblyPath));
        Assert.Throws<ObjectDisposedException>(() => provider.AcquireMetadata(_testAssemblyPath));
    }

    [Fact]
    public void Acquire_DeferredEvictionOnRelease_EvictsWhenOverCapacityBecomesIdle()
    {
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions { MaxLoadedAssemblies = 1 });

        var first = provider.Acquire(_testAssemblyPath);
        var second = provider.Acquire(_runtimeAssemblyPath);
        Assert.Equal(2, provider.CachedContextCount);

        first.Dispose();
        Assert.Equal(1, provider.CachedContextCount);

        second.Dispose();
        Assert.Equal(1, provider.CachedContextCount);
    }

    [Fact]
    public void AcquireMetadata_DeferredEvictionOnRelease_EvictsWhenOverCapacityBecomesIdle()
    {
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions { MaxLoadedAssemblies = 1 });

        var first = provider.AcquireMetadata(_testAssemblyPath);
        var second = provider.AcquireMetadata(_runtimeAssemblyPath);
        Assert.Equal(2, provider.CachedMetadataCount);

        first.Dispose();
        Assert.Equal(1, provider.CachedMetadataCount);

        second.Dispose();
        Assert.Equal(1, provider.CachedMetadataCount);
    }

    [Fact]
    public void Acquire_CaseDistinctPaths_DoNotCollideOnCaseSensitiveFileSystem()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) return;

        var dir = Path.Combine(Path.GetTempPath(), $"sherlock-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var provider = new SharedInspectionContextProvider(new RuntimeOptions());
        try
        {
            var upper = Path.Combine(dir, "Sample.dll");
            var lower = Path.Combine(dir, "sample.dll");
            File.Copy(_testAssemblyPath, upper);
            File.Copy(_runtimeAssemblyPath, lower);

            using var upperLease = provider.Acquire(upper);
            using var lowerLease = provider.Acquire(lower);
            using var upperMd = provider.AcquireMetadata(upper);
            using var lowerMd = provider.AcquireMetadata(lower);

            Assert.NotSame(upperLease.Context, lowerLease.Context);
            Assert.Equal(Assembly.GetExecutingAssembly().GetName().Name, upperLease.Assembly.GetName().Name);
            Assert.Equal(typeof(RuntimeOptions).Assembly.GetName().Name, lowerLease.Assembly.GetName().Name);
            Assert.NotSame(upperMd.Reader, lowerMd.Reader);
            Assert.Equal(Assembly.GetExecutingAssembly().GetName().Name, AssemblyName(upperMd.Reader));
            Assert.Equal(typeof(RuntimeOptions).Assembly.GetName().Name, AssemblyName(lowerMd.Reader));
        }
        finally
        {
            provider.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Dispose_RacingWithConcurrentAcquires_DoesNotHangOrCorruptState()
    {
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var provider = new SharedInspectionContextProvider(new RuntimeOptions { MaxLoadedAssemblies = 2 });
            var paths = new[] { _testAssemblyPath, _runtimeAssemblyPath };
            using var start = new ManualResetEventSlim();

            var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    using var lease = i % 2 == 0
                        ? (IDisposable)provider.Acquire(paths[i % paths.Length])
                        : provider.AcquireMetadata(paths[i % paths.Length]);
                }
                catch (ObjectDisposedException)
                {
                }
            })).ToArray();

            var disposeTask = Task.Run(() =>
            {
                start.Wait();
                provider.Dispose();
            });

            start.Set();
            await Task.WhenAll([.. tasks, disposeTask]);
            Assert.Equal(0, provider.CachedContextCount);
            Assert.Equal(0, provider.CachedMetadataCount);
        }
    }

    private static string AssemblyName(MetadataReader reader) =>
        reader.GetString(reader.GetAssemblyDefinition().Name);

    private static string Describe(InboundCallHit[] hits) =>
        string.Join("\n", hits.Select(h => $"{h.AssemblyPath}|{h.CallerTypeFullName}|{h.CallerMethod}|{h.ReferenceKind}|{h.TargetMember}"));
}
