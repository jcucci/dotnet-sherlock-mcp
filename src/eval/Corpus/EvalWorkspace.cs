using System.Text;

namespace Sherlock.MCP.Eval.Corpus;

public sealed class EvalWorkspace : IDisposable
{
    private bool _disposed;

    private EvalWorkspace(string rootDirectory, IReadOnlyDictionary<string, string> placeholders)
    {
        RootDirectory = rootDirectory;
        Placeholders = placeholders;
    }

    public string RootDirectory { get; }

    public IReadOnlyDictionary<string, string> Placeholders { get; }

    public string RenderPrompt(string template)
    {
        var result = template;
        foreach (var (key, value) in Placeholders)
            result = result.Replace($"{{{key}}}", value, StringComparison.Ordinal);

        return result;
    }

    public static EvalWorkspace Materialize(string taskId, EvalCorpusFixtures fixtures)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "sherlock-eval-workspaces",
            $"{taskId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WORKSPACE"] = root
        };

        switch (taskId)
        {
            case "A1-mcp-v2-api-signatures":
                CopyDll(fixtures.ModelContextProtocolCoreDll, Path.Combine(root, "libs", "ModelContextProtocol.Core.dll"), placeholders, "ASSEMBLY_PATH");
                break;

            case "A2-ref-modifiers-bcl-api":
                CopyDll(fixtures.SystemTextJsonDll, Path.Combine(root, "libs", "System.Text.Json.dll"), placeholders, "ASSEMBLY_PATH");
                break;

            case "A3-nuget-extensions-and-impls":
                CopyDll(fixtures.ModelContextProtocolCoreDll, Path.Combine(root, "libs", "ModelContextProtocol.Core.dll"), placeholders, "CORE_ASSEMBLY_PATH");
                CopyDll(fixtures.ModelContextProtocolDll, Path.Combine(root, "libs", "ModelContextProtocol.dll"), placeholders, "SERVER_ASSEMBLY_PATH");
                break;

            case "B1-il-inbound-callers-async":
                CopyDll(fixtures.OrdersDomainDll, Path.Combine(root, "bin", "Eval.Orders.Domain.dll"), placeholders, "DOMAIN_DLL");
                CopyDll(fixtures.OrdersAppDll, Path.Combine(root, "bin", "Eval.Orders.App.dll"), placeholders, "APP_DLL");
                CopyDll(fixtures.OrdersWorkersDll, Path.Combine(root, "bin", "Eval.Orders.Workers.dll"), placeholders, "WORKERS_DLL");
                break;

            case "B2-outbound-il-calls-and-fields":
                CopyDll(fixtures.OrdersDomainDll, Path.Combine(root, "bin", "Eval.Orders.Domain.dll"), placeholders, "DOMAIN_DLL");
                CopyDll(fixtures.OrdersAppDll, Path.Combine(root, "bin", "Eval.Orders.App.dll"), placeholders, "APP_DLL");
                break;

            case "B3-csharp14-extensions-csharp15-unions":
                CopyDll(fixtures.ModernCSharpDll, Path.Combine(root, "bin", "Eval.ModernCSharp.dll"), placeholders, "ASSEMBLY_PATH");
                break;

            case "C1-api-breaking-change-audit":
                CopyDll(fixtures.ApiDiffLeftDll, Path.Combine(root, "releases", "v1", "Acme.Platform.v1.dll"), placeholders, "LEFT_DLL");
                CopyDll(fixtures.ApiDiffRightDll, Path.Combine(root, "releases", "v2", "Acme.Platform.v2.dll"), placeholders, "RIGHT_DLL");
                break;

            case "C2-restored-package-graph":
            {
                var projectDir = Path.Combine(root, "SampleApp");
                var objDir = Path.Combine(projectDir, "obj");
                Directory.CreateDirectory(objDir);
                var csprojPath = Path.Combine(projectDir, "SampleApp.csproj");
                File.WriteAllText(csprojPath, EvalCorpusFixtures.BuildRestoredPackageGraphProjectXml(), new UTF8Encoding(false));
                File.WriteAllText(
                    Path.Combine(objDir, "project.assets.json"),
                    EvalCorpusFixtures.BuildRestoredPackageGraphAssetsJson(projectDir),
                    new UTF8Encoding(false));
                placeholders["PROJECT_PATH"] = csprojPath;
                break;
            }

            case "C3-framework-archaeology":
                CopyDll(fixtures.ShopFrameworkDll, Path.Combine(root, "bin", "Eval.Shop.Service.dll"), placeholders, "ASSEMBLY_PATH");
                break;

            case "C4-targeted-member-source-decompile":
                CopyDll(fixtures.ModelContextProtocolCoreDll, Path.Combine(root, "libs", "ModelContextProtocol.Core.dll"), placeholders, "ASSEMBLY_PATH");
                break;

            case "D1-local-source-symbol-lookup":
                MaterializeD1LocalSource(root, placeholders);
                break;

            case "D2-local-config-and-validation-audit":
                MaterializeD2LocalSource(root, placeholders);
                break;

            default:
                throw new ArgumentException($"Unknown task ID '{taskId}'.", nameof(taskId));
        }

        return new EvalWorkspace(root, placeholders);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            if (Directory.Exists(RootDirectory))
                Directory.Delete(RootDirectory, recursive: true);
        }
        catch
        {
        }
    }

    private static void CopyDll(
        string sourcePath,
        string destinationPath,
        Dictionary<string, string> placeholders,
        string placeholderKey)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        File.Copy(sourcePath, destinationPath, overwrite: true);
        placeholders[placeholderKey] = destinationPath;
    }

    private static void MaterializeD1LocalSource(string root, Dictionary<string, string> placeholders)
    {
        var srcDir = Path.Combine(root, "src");
        Directory.CreateDirectory(srcDir);

        const string rateLimiterCs = """
            namespace Contoso.Gateway;

            public sealed class RateLimitPolicy
            {
                public const int DefaultBurstCapacity = 120;
                public const int HardMaxRequestsPerMinute = 2400;
                public const string PolicyHeaderName = "X-Contoso-RateLimit-Policy";

                public static bool IsWithinBurst(int observedRequests, bool isPriorityTier)
                {
                    var effectiveLimit = isPriorityTier ? DefaultBurstCapacity * 3 : DefaultBurstCapacity;
                    return observedRequests <= effectiveLimit;
                }

                public static int ComputeRetryAfterSeconds(int consecutiveThrottleCount)
                {
                    if (consecutiveThrottleCount <= 0)
                        return 5;

                    return Math.Min(300, 5 * (1 << Math.Min(consecutiveThrottleCount, 6)));
                }
            }
            """;

        var filePath = Path.Combine(srcDir, "RateLimitPolicy.cs");
        File.WriteAllText(filePath, rateLimiterCs, new UTF8Encoding(false));
        placeholders["SOURCE_FILE"] = filePath;
    }

    private static void MaterializeD2LocalSource(string root, Dictionary<string, string> placeholders)
    {
        var srcDir = Path.Combine(root, "src");
        Directory.CreateDirectory(srcDir);

        const string validatorCs = """
            namespace Contoso.Checkout;

            public sealed record CheckoutSettings(
                decimal FreeShippingThreshold,
                int MaxLineItems,
                string[] BlockedCountryCodes);

            public sealed class OrderValidator
            {
                public const string SupportEscalationEmail = "risk-ops@contoso.example";

                public static IReadOnlyList<string> Validate(
                    decimal subtotal,
                    int lineItemCount,
                    string countryCode,
                    CheckoutSettings settings)
                {
                    var errors = new List<string>();
                    if (subtotal <= 0m)
                        errors.Add("SUBTOTAL_MUST_BE_POSITIVE");
                    if (lineItemCount > settings.MaxLineItems)
                        errors.Add("MAX_LINE_ITEMS_EXCEEDED");
                    if (settings.BlockedCountryCodes.Contains(countryCode, StringComparer.OrdinalIgnoreCase))
                        errors.Add("BLOCKED_COUNTRY");

                    return errors;
                }
            }
            """;

        const string appSettingsJson = """
            {
              "Checkout": {
                "FreeShippingThreshold": 75.00,
                "MaxLineItems": 40,
                "BlockedCountryCodes": [ "KP", "SY", "IR" ]
              }
            }
            """;

        File.WriteAllText(Path.Combine(srcDir, "OrderValidator.cs"), validatorCs, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "appsettings.json"), appSettingsJson, new UTF8Encoding(false));
        placeholders["SOURCE_DIR"] = srcDir;
    }
}
