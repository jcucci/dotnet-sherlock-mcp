using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime.ProjectEvaluation;

public sealed class DotnetCliProjectEvaluator : IProjectEvaluator, IDisposable
{
    public const string SdkNotFoundReason = "dotnet SDK not found";

    internal const int DefaultMaxConcurrency = 4;

    private const int MaxReasonLength = 300;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly char[] DisallowedPropertyValueChars = [';', ',', '=', '"'];
    private static readonly string[] JsonOutputSentinels = ["MSBuildProjectFullPath", "MSBuildProjectName"];

    private static volatile DotnetLocationCache? _cachedLocation;

    private readonly TimeSpan _timeout;
    private readonly Func<string?> _locateDotnet;
    private readonly bool _usesDefaultLocator;
    private readonly SemaphoreSlim _semaphore;

    public DotnetCliProjectEvaluator(
        TimeSpan? timeout = null,
        Func<string?>? locateDotnet = null,
        int maxConcurrency = DefaultMaxConcurrency)
    {
        if (maxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), "Max concurrency must be at least 1.");

        _timeout = timeout ?? DefaultTimeout;
        _usesDefaultLocator = locateDotnet is null;
        _locateDotnet = locateDotnet ?? LocateDotnet;
        _semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public void Dispose() => _semaphore.Dispose();

    public async Task<ProjectEvaluationResult> EvaluateAsync(
        string projectPath,
        IReadOnlyDictionary<string, string> globalProperties,
        IReadOnlyList<string> properties,
        IReadOnlyList<string> items,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateInputs(globalProperties, properties, items);
        var dotnet = _locateDotnet();
        if (dotnet is null)
            return ProjectEvaluationResult.Failed(SdkNotFoundReason);

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            return await RunEvaluationAsync(dotnet, projectPath, globalProperties, properties, items, cancellationToken);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<ProjectEvaluationResult> RunEvaluationAsync(
        string dotnet,
        string projectPath,
        IReadOnlyDictionary<string, string> globalProperties,
        IReadOnlyList<string> properties,
        IReadOnlyList<string> items,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = BuildStartInfo(dotnet, projectPath, globalProperties, properties, items) };
        try
        {
            process.Start();
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            if (!File.Exists(dotnet))
            {
                if (_usesDefaultLocator)
                    ResetDotnetLocationCache();
                return ProjectEvaluationResult.Failed(SdkNotFoundReason);
            }

            return ProjectEvaluationResult.Failed(Truncate($"Failed to start dotnet msbuild: {ex.Message}"));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        try
        {
            stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            var error = await stderr;
            return process.ExitCode == 0
                ? Parse(output)
                : ProjectEvaluationResult.Failed(FailureReason(output, error, process.ExitCode));
        }
        catch (OperationCanceledException)
        {
            await KillAndWaitAsync(process);
            await ObserveStreamReadAsync(stdout);
            await ObserveStreamReadAsync(stderr);
            cancellationToken.ThrowIfCancellationRequested();
            return ProjectEvaluationResult.Failed($"MSBuild evaluation timed out after {_timeout.TotalSeconds:0}s");
        }
        catch
        {
            await KillAndWaitAsync(process);
            await ObserveStreamReadAsync(stdout);
            await ObserveStreamReadAsync(stderr);
            throw;
        }
    }

    internal static ProjectEvaluationResult Parse(string output)
    {
        if (string.IsNullOrEmpty(output))
            return ProjectEvaluationResult.Failed("MSBuild returned no evaluation output");

        var bytes = Encoding.UTF8.GetBytes(output);
        var sawOpenBrace = false;
        ProjectEvaluationResult? parsed = null;
        var offset = 0;

        while (offset < bytes.Length)
        {
            var relative = bytes.AsSpan(offset).IndexOf((byte)'{');
            if (relative < 0)
                break;

            sawOpenBrace = true;
            var start = offset + relative;
            if (TryParseEvaluationObject(bytes.AsSpan(start), out var candidate, out var consumed))
            {
                if (candidate is not null)
                    parsed = candidate;
                offset = start + Math.Max(1, consumed);
            }
            else
            {
                offset = start + 1;
            }
        }

        if (parsed is not null)
            return parsed;

        return ProjectEvaluationResult.Failed(sawOpenBrace
            ? "MSBuild returned unreadable evaluation output"
            : "MSBuild returned no evaluation output");
    }

    internal static string? LocateDotnet()
    {
        var hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var pathEnv = Environment.GetEnvironmentVariable("PATH");

        if (!string.IsNullOrWhiteSpace(FrameworkReferenceResolver.DotnetRootOverride))
            return ProbeDotnet(hostPath, pathEnv);

        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var cached = _cachedLocation;
        if (cached is not null
            && string.Equals(cached.HostPath, hostPath, StringComparison.Ordinal)
            && string.Equals(cached.DotnetRoot, dotnetRoot, StringComparison.Ordinal)
            && string.Equals(cached.PathEnv, pathEnv, StringComparison.Ordinal))
        {
            return cached.ResolvedPath;
        }

        var resolved = ProbeDotnet(hostPath, pathEnv);
        _cachedLocation = resolved is not null
            ? new DotnetLocationCache(hostPath, dotnetRoot, pathEnv, resolved)
            : null;
        return resolved;
    }

    internal static void ResetDotnetLocationCache() => _cachedLocation = null;

    internal static void ValidateGlobalProperty(string name, string value)
    {
        ValidatePropertyName(name, nameof(name));
        if (value is null)
            throw new ArgumentException($"Global property '{name}' value must not be null.", nameof(value));
        if (value.IndexOfAny(DisallowedPropertyValueChars) >= 0 || value.Any(char.IsControl))
            throw new ArgumentException(
                $"Global property '{name}' contains disallowed characters. Values must not contain ';', ',', '=', '\"', or control characters.",
                nameof(value));
    }

    internal static void ValidatePropertyName(string name, string paramName)
    {
        if (string.IsNullOrEmpty(name) || !IsValidPropertyNameStart(name[0]) || !name.Skip(1).All(IsValidPropertyNameChar))
            throw new ArgumentException($"'{name}' is not a valid MSBuild property or item name.", paramName);
    }

    internal static ProcessStartInfo BuildStartInfo(
        string dotnet,
        string projectPath,
        IReadOnlyDictionary<string, string> globalProperties,
        IReadOnlyList<string> properties,
        IReadOnlyList<string> items)
    {
        ValidateInputs(globalProperties, properties, items);
        var fullPath = Path.GetFullPath(projectPath);
        var distinctItems = items.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var startInfo = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("msbuild");
        startInfo.ArgumentList.Add(fullPath);
        startInfo.ArgumentList.Add("-nologo");
        foreach (var (name, value) in globalProperties)
            startInfo.ArgumentList.Add($"-property:{name}={value}");
        foreach (var property in ForceJsonOutput(properties, distinctItems))
            startInfo.ArgumentList.Add($"-getProperty:{property}");
        foreach (var item in distinctItems)
            startInfo.ArgumentList.Add($"-getItem:{item}");

        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        return startInfo;
    }

    private static string? ProbeDotnet(string? hostPath, string? pathEnv)
    {
        if (!string.IsNullOrWhiteSpace(hostPath) && File.Exists(hostPath))
            return hostPath;

        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var fromRoot = FrameworkReferenceResolver.DotnetRoots()
            .Where(root => Directory.Exists(Path.Combine(root, "sdk")))
            .Select(root => Path.Combine(root, executable))
            .FirstOrDefault(File.Exists);
        if (fromRoot is not null)
            return fromRoot;

        return (pathEnv ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, executable))
            .FirstOrDefault(File.Exists);
    }

    private static bool TryParseEvaluationObject(
        ReadOnlySpan<byte> slice,
        out ProjectEvaluationResult? result,
        out int consumed)
    {
        result = null;
        consumed = 0;
        try
        {
            var reader = new Utf8JsonReader(slice);
            if (!JsonDocument.TryParseValue(ref reader, out var document) || document is null)
                return false;

            using (document)
            {
                consumed = (int)reader.BytesConsumed;
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !HasEvaluationShape(root))
                    return true;

                result = new ProjectEvaluationResult(
                    Success: true,
                    FailureReason: null,
                    Properties: ReadProperties(root),
                    Items: ReadItems(root));
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasEvaluationShape(JsonElement root) =>
        (root.TryGetProperty("Properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        || (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Object);

    private static void ValidateInputs(
        IReadOnlyDictionary<string, string> globalProperties,
        IReadOnlyList<string> properties,
        IReadOnlyList<string> items)
    {
        foreach (var (name, value) in globalProperties)
            ValidateGlobalProperty(name, value);
        foreach (var property in properties)
            ValidatePropertyName(property, nameof(properties));
        foreach (var item in items)
            ValidatePropertyName(item, nameof(items));
    }

    private static bool IsValidPropertyNameStart(char ch) => char.IsAsciiLetter(ch) || ch == '_';

    private static bool IsValidPropertyNameChar(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-';

    private static List<string> ForceJsonOutput(IReadOnlyList<string> properties, string[] distinctItems)
    {
        var distinctProperties = properties.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var needed = 2 - (distinctProperties.Count + distinctItems.Length);
        if (needed <= 0)
            return distinctProperties;

        foreach (var sentinel in JsonOutputSentinels)
        {
            if (needed <= 0)
                break;
            if (!distinctProperties.Any(p => p.Equals(sentinel, StringComparison.OrdinalIgnoreCase)))
            {
                distinctProperties.Add(sentinel);
                needed--;
            }
        }

        return distinctProperties;
    }

    private static Dictionary<string, string> ReadProperties(JsonElement root)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("Properties", out var element) && element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                properties[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? string.Empty : property.Value.ToString();
        return properties;
    }

    private static Dictionary<string, EvaluatedItem[]> ReadItems(JsonElement root)
    {
        var items = new Dictionary<string, EvaluatedItem[]>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("Items", out var element) || element.ValueKind != JsonValueKind.Object)
            return items;

        foreach (var itemType in element.EnumerateObject())
            items[itemType.Name] = itemType.Value.ValueKind == JsonValueKind.Array
                ? itemType.Value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).Select(ReadItem).ToArray()
                : [];
        return items;
    }

    private static EvaluatedItem ReadItem(JsonElement item)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in item.EnumerateObject())
            metadata[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? string.Empty : property.Value.ToString();
        return new EvaluatedItem(metadata.GetValueOrDefault("Identity", string.Empty), metadata);
    }

    private static string FailureReason(string output, string error, int exitCode)
    {
        var lines = (error + "\n" + output)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault()
            ?? $"dotnet msbuild exited with code {exitCode}";
        return Truncate(line);
    }

    private static string Truncate(string message) =>
        message.Length <= MaxReasonLength ? message : message[..MaxReasonLength];

    private static async Task KillAndWaitAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return;
        }

        try
        {
            using var waitCts = new CancellationTokenSource(KillWaitTimeout);
            await process.WaitForExitAsync(waitCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or Win32Exception)
        {
        }
    }

    private static async Task ObserveStreamReadAsync(Task<string>? readTask)
    {
        if (readTask is null)
            return;

        try
        {
            await readTask.WaitAsync(KillWaitTimeout);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or TimeoutException)
        {
        }
    }

    private sealed record DotnetLocationCache(
        string? HostPath,
        string? DotnetRoot,
        string? PathEnv,
        string? ResolvedPath);
}
