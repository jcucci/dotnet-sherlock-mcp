using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sherlock.MCP.Footprint;

namespace Sherlock.MCP.Eval.Corpus;

public sealed class EvalCorpusFixtures : IDisposable
{
    private readonly string _rootDirectory;
    private readonly CorpusLocator _footprintCorpus;
    private bool _disposed;

    public EvalCorpusFixtures()
    {
        _footprintCorpus = new CorpusLocator();
        _rootDirectory = Path.Combine(Path.GetTempPath(), "sherlock-eval-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_rootDirectory);

        OrdersDomainDll = Path.Combine(_rootDirectory, "il", "Eval.Orders.Domain.dll");
        OrdersAppDll = Path.Combine(_rootDirectory, "il", "Eval.Orders.App.dll");
        OrdersWorkersDll = Path.Combine(_rootDirectory, "il", "Eval.Orders.Workers.dll");
        EmitOrdersAssemblies(OrdersDomainDll, OrdersAppDll, OrdersWorkersDll);

        ModernCSharpDll = Path.Combine(_rootDirectory, "modern", "Eval.ModernCSharp.dll");
        EmitModernCSharpAssembly(ModernCSharpDll);

        ShopFrameworkDll = Path.Combine(_rootDirectory, "framework", "Eval.Shop.Service.dll");
        EmitFrameworkAssembly(ShopFrameworkDll);
    }

    public string RepoRoot => _footprintCorpus.RepoRoot;

    public string ServerDllPath => _footprintCorpus.ServerDllPath;

    public string ModelContextProtocolCoreDll => _footprintCorpus.ModelContextProtocolCoreDll;

    public string ModelContextProtocolDll => _footprintCorpus.ModelContextProtocolDll;

    public string SystemTextJsonDll => _footprintCorpus.SystemTextJsonDll;

    public string DecompilerDll => _footprintCorpus.DecompilerDll;

    public string ApiDiffLeftDll => _footprintCorpus.ApiDiffPair.LeftPath;

    public string ApiDiffRightDll => _footprintCorpus.ApiDiffPair.RightPath;

    public string OrdersDomainDll { get; }

    public string OrdersAppDll { get; }

    public string OrdersWorkersDll { get; }

    public string ModernCSharpDll { get; }

    public string ShopFrameworkDll { get; }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _footprintCorpus.Dispose();
        try
        {
            if (Directory.Exists(_rootDirectory))
                Directory.Delete(_rootDirectory, recursive: true);
        }
        catch
        {
        }
    }

    private static void EmitOrdersAssemblies(string domainDll, string appDll, string workersDll)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(domainDll)!);

        const string domainSource = """
            using System;

            namespace Eval.Orders.Domain
            {
                public sealed record OrderRequest(string OrderId, decimal Amount, string Region);

                public sealed class AuditLogger
                {
                    private int _entryCount;
                    private string _lastCategory = string.Empty;

                    public int EntryCount => _entryCount;

                    public void RecordInfo(string category)
                    {
                        _entryCount++;
                        _lastCategory = category;
                    }

                    public void RecordAlert(string category, int severity)
                    {
                        _entryCount += severity;
                        _lastCategory = category;
                    }
                }

                public sealed class DecoyRecorder
                {
                    public void RecordAlert(string category, int severity)
                    {
                        _ = "AuditLogger.RecordAlert";
                    }
                }
            }
            """;

        const string appSource = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Eval.Orders.Domain;

            namespace Eval.Orders.App
            {
                public sealed class PricingGateway
                {
                    public decimal ComputeFee(decimal amount) => amount * 0.025m;

                    public string FormatReceipt(string orderId, decimal total) => $"{orderId}:{total:F2}";
                }

                public sealed class OrderPipeline
                {
                    private readonly AuditLogger _logger;
                    private readonly PricingGateway _pricing;
                    private int _processedCount;
                    private decimal _cumulativeTotal;

                    public OrderPipeline(AuditLogger logger, PricingGateway pricing)
                    {
                        _logger = logger;
                        _pricing = pricing;
                    }

                    public async Task<string> ProcessOrderAsync(OrderRequest request)
                    {
                        await Task.Yield();
                        var fee = _pricing.ComputeFee(request.Amount);
                        var total = request.Amount + fee;
                        _processedCount++;
                        _cumulativeTotal += total;
                        _logger.RecordAlert("order.processed", 2);
                        return _pricing.FormatReceipt(request.OrderId, total);
                    }

                    public IEnumerable<string> StreamAuditedIds(IReadOnlyList<OrderRequest> requests)
                    {
                        foreach (var request in requests)
                        {
                            _logger.RecordAlert("order.streamed", 1);
                            yield return request.OrderId;
                        }
                    }

                    public void RecordOnlyCategory(string id)
                    {
                        _logger.RecordInfo(id);
                    }

                    public string DecoyMention()
                    {
                        var decoy = new DecoyRecorder();
                        decoy.RecordAlert("not-audit-logger", 9);
                        return "AuditLogger.RecordAlert(string, int)";
                    }
                }
            }
            """;

        const string workersSource = """
            using System.Threading.Tasks;
            using Eval.Orders.Domain;

            namespace Eval.Orders.Workers
            {
                public sealed class ReconciliationJob
                {
                    private readonly AuditLogger _logger;

                    public ReconciliationJob(AuditLogger logger)
                    {
                        _logger = logger;
                    }

                    public async Task<int> RunBatchAsync(int batchSize)
                    {
                        await Task.Yield();
                        for (var i = 0; i < batchSize; i++)
                        {
                            _logger.RecordAlert("reconcile.tick", 3);
                        }

                        return batchSize;
                    }

                    public void PingSingleArg()
                    {
                        _logger.RecordInfo("reconcile.ping");
                    }
                }
            }
            """;

        var platformRefs = PlatformReferences();
        Compile(domainSource, "Eval.Orders.Domain", domainDll, platformRefs);

        var domainRef = MetadataReference.CreateFromFile(domainDll);
        Compile(appSource, "Eval.Orders.App", appDll, [.. platformRefs, domainRef]);
        Compile(workersSource, "Eval.Orders.Workers", workersDll, [.. platformRefs, domainRef]);
    }

    private static void EmitModernCSharpAssembly(string outputDll)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputDll)!);

        const string polyfills = """
            namespace System.Runtime.CompilerServices
            {
                [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct, Inherited = false)]
                internal sealed class UnionAttribute : System.Attribute { }

                internal interface IUnion { object? Value { get; } }

                [System.AttributeUsage(System.AttributeTargets.Class, Inherited = false)]
                internal sealed class IsClosedTypeAttribute : System.Attribute { public System.Type[] DerivedTypes { get; set; } = []; }
            }
            """;

        const string source = """
            using System;
            using System.Collections.Generic;

            namespace Eval.ModernCSharp
            {
                public static class StringBlockExtensions
                {
                    extension(string text)
                    {
                        public bool IsBlank => string.IsNullOrWhiteSpace(text);

                        public string ToSlug() => text.Trim().ToLowerInvariant().Replace(' ', '-');

                        public char this[int index, bool fromEnd] => fromEnd ? text[text.Length - index - 1] : text[index];
                    }

                    extension<T>(List<T> items) where T : class
                    {
                        public T? FirstOrNull => items.Count > 0 ? items[0] : null;

                        public bool AddIfMissing(T item)
                        {
                            if (items.Contains(item))
                                return false;
                            items.Add(item);
                            return true;
                        }
                    }

                    extension(ref int counter)
                    {
                        public void IncrementBy(int delta) => counter += delta;
                    }

                    public static int WordCount(this string text) =>
                        string.IsNullOrWhiteSpace(text) ? 0 : text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                }

                public sealed record PaymentApproved(string TransactionId, decimal CapturedAmount);

                public sealed record PaymentDeclined(string ReasonCode, bool Retryable);

                public sealed record PaymentPending(string ReferenceId);

                public union PaymentResult(PaymentApproved, PaymentDeclined, PaymentPending);

                public closed class DeliveryEvent
                {
                    protected virtual string FormatCode() => "EV";
                }

                public sealed class ShipmentDispatched : DeliveryEvent { }

                public sealed class ShipmentDelivered : DeliveryEvent { }

                public sealed class ShipmentDelayed : DeliveryEvent { }
            }
            """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "Eval.ModernCSharp",
            [CSharpSyntaxTree.ParseText(source, parseOptions), CSharpSyntaxTree.ParseText(polyfills, parseOptions)],
            PlatformReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                optimizationLevel: OptimizationLevel.Release,
                deterministic: true));

        var emit = compilation.Emit(outputDll);
        if (!emit.Success)
        {
            var diagnostics = string.Join(Environment.NewLine, emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Failed to emit Eval.ModernCSharp.dll:\n{diagnostics}");
        }
    }

    private static void EmitFrameworkAssembly(string outputDll)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputDll)!);

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Microsoft.Extensions.DependencyInjection
            {
                public interface IServiceCollection { }

                public static class ServiceCollectionServiceExtensions
                {
                    public static IServiceCollection AddScoped<TService, TImplementation>(this IServiceCollection services) where TImplementation : TService => services;
                    public static IServiceCollection AddSingleton<TService, TImplementation>(this IServiceCollection services) where TImplementation : TService => services;
                    public static IServiceCollection AddTransient(this IServiceCollection services, Type serviceType, Type implementationType) => services;
                }
            }

            namespace Microsoft.Extensions.DependencyInjection.Extensions
            {
                using Microsoft.Extensions.DependencyInjection;

                public static class ServiceCollectionDescriptorExtensions
                {
                    public static void TryAddScoped<TService, TImplementation>(this IServiceCollection services) where TImplementation : TService { }
                }
            }

            namespace Microsoft.AspNetCore.Mvc
            {
                public abstract class ControllerBase { }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
                public sealed class RouteAttribute(string template) : Attribute
                {
                    public string Template { get; } = template;
                }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpGetAttribute : Attribute
                {
                    public HttpGetAttribute() { }
                    public HttpGetAttribute(string template) { }
                }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpPostAttribute : Attribute
                {
                    public HttpPostAttribute() { }
                    public HttpPostAttribute(string template) { }
                }
            }

            namespace Microsoft.AspNetCore.Builder
            {
                public interface IEndpointRouteBuilder { }

                public static class EndpointRouteBuilderExtensions
                {
                    public static IEndpointRouteBuilder MapGet(this IEndpointRouteBuilder endpoints, string pattern, Delegate handler) => endpoints;
                    public static IEndpointRouteBuilder MapPost(this IEndpointRouteBuilder endpoints, string pattern, Delegate handler) => endpoints;
                }
            }

            namespace Microsoft.EntityFrameworkCore
            {
                public class DbContext { }

                public class DbSet<TEntity> where TEntity : class { }
            }

            namespace MediatR
            {
                public interface IRequest<out TResponse> { }

                public interface IRequestHandler<in TRequest, TResponse> where TRequest : IRequest<TResponse>
                {
                    Task<TResponse> Handle(TRequest request, CancellationToken cancellationToken);
                }
            }

            namespace Eval.Shop.Service
            {
                using MediatR;
                using Microsoft.AspNetCore.Builder;
                using Microsoft.AspNetCore.Mvc;
                using Microsoft.EntityFrameworkCore;
                using Microsoft.Extensions.DependencyInjection;
                using Microsoft.Extensions.DependencyInjection.Extensions;

                public sealed class Invoice { public Guid Id { get; set; } }
                public sealed class LineItem { public int Id { get; set; } }
                public sealed class CustomerAccount { public string Code { get; set; } = ""; }
                public sealed record InvoiceReceipt(Guid InvoiceId, string Status);

                public interface IInvoiceRepository { }
                public sealed class SqlInvoiceRepository : IInvoiceRepository { }

                public interface IPricingEngine { }
                public sealed class TieredPricingEngine : IPricingEngine { }

                public interface ITaxCalculator { }
                public sealed class RegionalTaxCalculator : ITaxCalculator { }

                public interface IAuditSink { }
                public sealed class QueueAuditSink : IAuditSink { }

                [Route("api/v2/invoices")]
                public sealed class InvoicesController : ControllerBase
                {
                    [HttpGet]
                    public Invoice[] List() => [];

                    [HttpGet("{id:guid}")]
                    public Invoice? GetById(Guid id) => null;

                    [HttpPost("finalize")]
                    public InvoiceReceipt FinalizeInvoice() => new(Guid.Empty, "finalized");
                }

                public static class BillingBootstrap
                {
                    public static void AddBillingServices(IServiceCollection services)
                    {
                        services.AddScoped<IInvoiceRepository, SqlInvoiceRepository>();
                        services.AddSingleton<IPricingEngine, TieredPricingEngine>();
                        services.AddTransient(typeof(ITaxCalculator), typeof(RegionalTaxCalculator));
                        services.TryAddScoped<IAuditSink, QueueAuditSink>();
                    }

                    public static void MapBillingEndpoints(IEndpointRouteBuilder app)
                    {
                        app.MapGet("/health/live", () => "ok");
                        app.MapPost("/webhooks/stripe", () => "accepted");
                    }
                }

                public sealed class BillingDbContext : DbContext
                {
                    public DbSet<Invoice> Invoices { get; set; } = new();
                    public DbSet<LineItem> LineItems { get; set; } = new();
                    public DbSet<CustomerAccount> Customers { get; set; } = new();
                }

                public sealed record IssueInvoiceCommand(string CustomerCode) : IRequest<InvoiceReceipt>;
                public sealed record VoidInvoiceCommand(Guid InvoiceId) : IRequest<bool>;

                public sealed class IssueInvoiceHandler : IRequestHandler<IssueInvoiceCommand, InvoiceReceipt>
                {
                    public Task<InvoiceReceipt> Handle(IssueInvoiceCommand request, CancellationToken cancellationToken) =>
                        Task.FromResult(new InvoiceReceipt(Guid.Empty, "issued"));
                }

                public sealed class VoidInvoiceHandler : IRequestHandler<VoidInvoiceCommand, bool>
                {
                    public Task<bool> Handle(VoidInvoiceCommand request, CancellationToken cancellationToken) =>
                        Task.FromResult(true);
                }
            }
            """;

        Compile(source, "Eval.Shop.Service", outputDll, PlatformReferences());
    }

    private static void Compile(
        string source,
        string assemblyName,
        string outputPath,
        IReadOnlyList<MetadataReference> references)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest)
            .WithFeatures([new KeyValuePair<string, string>("runtime-async", "off")]);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                optimizationLevel: OptimizationLevel.Release,
                deterministic: true));

        var emit = compilation.Emit(outputPath);
        if (!emit.Success)
        {
            var diagnostics = string.Join(Environment.NewLine, emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Failed to emit '{assemblyName}':\n{diagnostics}");
        }
    }

    private static MetadataReference[] PlatformReferences()
    {
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Private.CoreLib.dll",
            "System.Runtime.dll",
            "System.Collections.dll",
            "System.Threading.Tasks.dll",
            "System.Linq.dll",
            "netstandard.dll"
        };

        return tpa
            .Where(path => needed.Contains(Path.GetFileName(path)))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
    }

    public static string BuildRestoredPackageGraphProjectXml() => """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <OutputType>Library</OutputType>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Acme.HttpClient" Version="2.4.0" />
            <PackageReference Include="Acme.Telemetry" Version="1.8.0" />
          </ItemGroup>
        </Project>
        """;

    public static string BuildRestoredPackageGraphAssetsJson(string projectDirectory)
    {
        var normalizedDir = projectDirectory.Replace('\\', '/');
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"version\": 3,");
        sb.AppendLine("  \"targets\": {");
        sb.AppendLine("    \"net10.0\": {");
        sb.AppendLine("      \"Acme.HttpClient/2.4.0\": {");
        sb.AppendLine("        \"type\": \"package\",");
        sb.AppendLine("        \"dependencies\": {");
        sb.AppendLine("          \"Newtonsoft.Json\": \"13.0.3\",");
        sb.AppendLine("          \"Polly.Core\": \"8.5.0\",");
        sb.AppendLine("          \"System.Diagnostics.DiagnosticSource\": \"10.0.0\"");
        sb.AppendLine("        },");
        sb.AppendLine("        \"compile\": { \"lib/net10.0/Acme.HttpClient.dll\": {} },");
        sb.AppendLine("        \"runtime\": { \"lib/net10.0/Acme.HttpClient.dll\": {} }");
        sb.AppendLine("      },");
        sb.AppendLine("      \"Acme.Telemetry/1.8.0\": {");
        sb.AppendLine("        \"type\": \"package\",");
        sb.AppendLine("        \"dependencies\": {");
        sb.AppendLine("          \"OpenTelemetry.Api\": \"1.11.2\",");
        sb.AppendLine("          \"System.Diagnostics.DiagnosticSource\": \"10.0.0\"");
        sb.AppendLine("        },");
        sb.AppendLine("        \"compile\": { \"lib/net10.0/Acme.Telemetry.dll\": {} },");
        sb.AppendLine("        \"runtime\": { \"lib/net10.0/Acme.Telemetry.dll\": {} }");
        sb.AppendLine("      },");
        sb.AppendLine("      \"Newtonsoft.Json/13.0.3\": {");
        sb.AppendLine("        \"type\": \"package\",");
        sb.AppendLine("        \"compile\": { \"lib/net6.0/Newtonsoft.Json.dll\": {} },");
        sb.AppendLine("        \"runtime\": { \"lib/net6.0/Newtonsoft.Json.dll\": {} }");
        sb.AppendLine("      },");
        sb.AppendLine("      \"Polly.Core/8.5.0\": {");
        sb.AppendLine("        \"type\": \"package\",");
        sb.AppendLine("        \"compile\": { \"lib/net8.0/Polly.Core.dll\": {} },");
        sb.AppendLine("        \"runtime\": { \"lib/net8.0/Polly.Core.dll\": {} }");
        sb.AppendLine("      },");
        sb.AppendLine("      \"OpenTelemetry.Api/1.11.2\": {");
        sb.AppendLine("        \"type\": \"package\",");
        sb.AppendLine("        \"dependencies\": {");
        sb.AppendLine("          \"System.Diagnostics.DiagnosticSource\": \"10.0.0\"");
        sb.AppendLine("        },");
        sb.AppendLine("        \"compile\": { \"lib/net8.0/OpenTelemetry.Api.dll\": {} },");
        sb.AppendLine("        \"runtime\": { \"lib/net8.0/OpenTelemetry.Api.dll\": {} }");
        sb.AppendLine("      },");
        sb.AppendLine("      \"System.Diagnostics.DiagnosticSource/10.0.0\": {");
        sb.AppendLine("        \"type\": \"package\",");
        sb.AppendLine("        \"compile\": { \"lib/net10.0/System.Diagnostics.DiagnosticSource.dll\": {} },");
        sb.AppendLine("        \"runtime\": { \"lib/net10.0/System.Diagnostics.DiagnosticSource.dll\": {} }");
        sb.AppendLine("      }");
        sb.AppendLine("    }");
        sb.AppendLine("  },");
        sb.AppendLine("  \"libraries\": {");
        sb.AppendLine("    \"Acme.HttpClient/2.4.0\": { \"type\": \"package\", \"path\": \"acme.httpclient/2.4.0\", \"files\": [] },");
        sb.AppendLine("    \"Acme.Telemetry/1.8.0\": { \"type\": \"package\", \"path\": \"acme.telemetry/1.8.0\", \"files\": [] },");
        sb.AppendLine("    \"Newtonsoft.Json/13.0.3\": { \"type\": \"package\", \"path\": \"newtonsoft.json/13.0.3\", \"files\": [] },");
        sb.AppendLine("    \"Polly.Core/8.5.0\": { \"type\": \"package\", \"path\": \"polly.core/8.5.0\", \"files\": [] },");
        sb.AppendLine("    \"OpenTelemetry.Api/1.11.2\": { \"type\": \"package\", \"path\": \"opentelemetry.api/1.11.2\", \"files\": [] },");
        sb.AppendLine("    \"System.Diagnostics.DiagnosticSource/10.0.0\": { \"type\": \"package\", \"path\": \"system.diagnostics.diagnosticsource/10.0.0\", \"files\": [] }");
        sb.AppendLine("  },");
        sb.AppendLine("  \"projectFileDependencyGroups\": {");
        sb.AppendLine("    \"net10.0\": [");
        sb.AppendLine("      \"Acme.HttpClient >= 2.4.0\",");
        sb.AppendLine("      \"Acme.Telemetry >= 1.8.0\"");
        sb.AppendLine("    ]");
        sb.AppendLine("  },");
        sb.AppendLine("  \"packageFolders\": {");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    \"{normalizedDir}/packages/\": {{}}");
        sb.AppendLine("  },");
        sb.AppendLine("  \"project\": {");
        sb.AppendLine("    \"version\": \"1.0.0\",");
        sb.AppendLine("    \"restore\": {");
        sb.AppendLine(CultureInfo.InvariantCulture, $"      \"projectUniqueName\": \"{normalizedDir}/SampleApp.csproj\",");
        sb.AppendLine("      \"projectName\": \"SampleApp\",");
        sb.AppendLine(CultureInfo.InvariantCulture, $"      \"projectPath\": \"{normalizedDir}/SampleApp.csproj\",");
        sb.AppendLine(CultureInfo.InvariantCulture, $"      \"packagesPath\": \"{normalizedDir}/packages/\",");
        sb.AppendLine(CultureInfo.InvariantCulture, $"      \"outputPath\": \"{normalizedDir}/obj/\",");
        sb.AppendLine("      \"projectStyle\": \"PackageReference\",");
        sb.AppendLine("      \"originalTargetFrameworks\": [ \"net10.0\" ],");
        sb.AppendLine("      \"frameworks\": {");
        sb.AppendLine("        \"net10.0\": {");
        sb.AppendLine("          \"targetAlias\": \"net10.0\",");
        sb.AppendLine("          \"projectReferences\": {}");
        sb.AppendLine("        }");
        sb.AppendLine("      }");
        sb.AppendLine("    },");
        sb.AppendLine("    \"frameworks\": {");
        sb.AppendLine("      \"net10.0\": {");
        sb.AppendLine("        \"targetAlias\": \"net10.0\",");
        sb.AppendLine("        \"dependencies\": {");
        sb.AppendLine("          \"Acme.HttpClient\": { \"target\": \"Package\", \"version\": \"[2.4.0, )\" },");
        sb.AppendLine("          \"Acme.Telemetry\": { \"target\": \"Package\", \"version\": \"[1.8.0, )\" }");
        sb.AppendLine("        }");
        sb.AppendLine("      }");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
