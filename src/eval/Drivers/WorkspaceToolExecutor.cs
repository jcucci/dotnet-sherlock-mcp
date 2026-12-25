using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sherlock.MCP.Eval.Drivers;

public sealed class WorkspaceToolExecutor(string workspaceRoot)
{
    private const int MaxOutputChars = 24_000;
    private readonly string _rootFullPath = Path.GetFullPath(workspaceRoot);

    public static readonly IReadOnlyList<WorkspaceToolSpec> BuiltInToolSpecs =
    [
        new(
            "list_files",
            "List files inside the task workspace directory.",
            """{"type":"object","properties":{"relativePath":{"type":"string","description":"Optional subdirectory relative to workspace root."}},"additionalProperties":false}"""),
        new(
            "read_file",
            "Read a UTF-8 text file inside the task workspace directory.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Absolute or workspace-relative file path."},"startLine":{"type":"integer","description":"1-indexed start line (optional)."},"endLine":{"type":"integer","description":"1-indexed end line inclusive (optional)."}},"required":["path"],"additionalProperties":false}"""),
        new(
            "grep_files",
            "Search text files in the workspace for a regex pattern.",
            """{"type":"object","properties":{"pattern":{"type":"string","description":"Regular expression pattern to search for."},"fileGlob":{"type":"string","description":"Optional filename substring filter (e.g. .cs, .json)."}},"required":["pattern"],"additionalProperties":false}"""),
        new(
            "run_shell",
            "Execute a read-only shell command inside the workspace directory (30s timeout; no web access).",
            """{"type":"object","properties":{"command":{"type":"string","description":"Bash command to execute in the workspace directory."}},"required":["command"],"additionalProperties":false}""")
    ];

    public async Task<(string Output, bool IsError)> ExecuteAsync(
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        return toolName switch
        {
            "list_files" => ListFiles(arguments),
            "read_file" => ReadFile(arguments),
            "grep_files" => GrepFiles(arguments),
            "run_shell" => await RunShellAsync(arguments, cancellationToken).ConfigureAwait(false),
            _ => ($"Unknown local tool '{toolName}'.", true)
        };
    }

    public (string Output, bool IsError) ListFiles(JsonElement arguments)
    {
        var relative = TryGetString(arguments, "relativePath");
        var dir = string.IsNullOrWhiteSpace(relative) ? _rootFullPath : ResolveInsideWorkspace(relative);
        if (dir is null)
            return ("Path escapes workspace root.", true);
        if (!Directory.Exists(dir))
            return ($"Directory not found: {dir}", true);

        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p =>
            {
                var info = new FileInfo(p);
                var rel = Path.GetRelativePath(_rootFullPath, p);
                return $"{rel} ({info.Length:N0} bytes)";
            })
            .ToArray();

        return (files.Length == 0 ? "(empty directory)" : string.Join(Environment.NewLine, files), false);
    }

    public (string Output, bool IsError) ReadFile(JsonElement arguments)
    {
        var rawPath = TryGetString(arguments, "path");
        if (string.IsNullOrWhiteSpace(rawPath))
            return ("Missing required argument 'path'.", true);

        var resolved = ResolveInsideWorkspace(rawPath);
        if (resolved is null)
            return ($"Access denied: '{rawPath}' is outside workspace '{_rootFullPath}'.", true);
        if (!File.Exists(resolved))
            return ($"File not found: '{resolved}'.", true);

        var ext = Path.GetExtension(resolved);
        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase))
        {
            return ($"'{Path.GetFileName(resolved)}' is a binary file ({new FileInfo(resolved).Length:N0} bytes); cannot read as UTF-8 text.", true);
        }

        var lines = File.ReadAllLines(resolved);
        var start = TryGetInt(arguments, "startLine") ?? 1;
        var end = TryGetInt(arguments, "endLine") ?? lines.Length;
        start = Math.Clamp(start, 1, Math.Max(1, lines.Length));
        end = Math.Clamp(end, start, Math.Max(start, lines.Length));

        var sb = new StringBuilder();
        for (var i = start; i <= end && i <= lines.Length; i++)
        {
            sb.Append(i).Append(": ").AppendLine(lines[i - 1]);
            if (sb.Length >= MaxOutputChars)
            {
                sb.AppendLine("... [truncated]");
                break;
            }
        }

        return (sb.ToString(), false);
    }

    public (string Output, bool IsError) GrepFiles(JsonElement arguments)
    {
        var pattern = TryGetString(arguments, "pattern");
        if (string.IsNullOrWhiteSpace(pattern))
            return ("Missing required argument 'pattern'.", true);

        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return ($"Invalid regex '{pattern}': {ex.Message}", true);
        }

        var glob = TryGetString(arguments, "fileGlob");
        var sb = new StringBuilder();
        var matches = 0;

        foreach (var file in Directory.EnumerateFiles(_rootFullPath, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var ext = Path.GetExtension(file);
            if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(glob) && !file.Contains(glob, StringComparison.OrdinalIgnoreCase))
                continue;

            var rel = Path.GetRelativePath(_rootFullPath, file);
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!regex.IsMatch(lines[i]))
                    continue;

                sb.Append(rel).Append(':').Append(i + 1).Append(": ").AppendLine(lines[i]);
                matches++;
                if (matches >= 100 || sb.Length >= MaxOutputChars)
                {
                    sb.AppendLine("... [truncated]");
                    return (sb.ToString(), false);
                }
            }
        }

        return (matches == 0 ? "No matches found in text files." : sb.ToString(), false);
    }

    public async Task<(string Output, bool IsError)> RunShellAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var command = TryGetString(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
            return ("Missing required argument 'command'.", true);

        var isolatedHome = Path.Combine(Path.GetTempPath(), "sherlock-eval-shell-home");
        Directory.CreateDirectory(isolatedHome);

        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            WorkingDirectory = _rootFullPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.Environment["DOTNET_CLI_HOME"] = isolatedHome;
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["HTTP_PROXY"] = "http://127.0.0.1:9";
        startInfo.Environment["HTTPS_PROXY"] = "http://127.0.0.1:9";
        startInfo.Environment["ALL_PROXY"] = "http://127.0.0.1:9";
        startInfo.Environment["http_proxy"] = "http://127.0.0.1:9";
        startInfo.Environment["https_proxy"] = "http://127.0.0.1:9";
        startInfo.Environment["all_proxy"] = "http://127.0.0.1:9";
        startInfo.ArgumentList.Add("-lc");
        startInfo.ArgumentList.Add(command);

        using var process = new Process { StartInfo = startInfo };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var combined = string.IsNullOrWhiteSpace(stderr)
                ? stdout
                : $"{stdout}\n[stderr]\n{stderr}";

            if (combined.Length > MaxOutputChars)
                combined = combined[..MaxOutputChars] + "\n... [truncated]";

            return (combined, process.ExitCode != 0);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            return ("Command timed out after 30 seconds.", true);
        }
        catch (Exception ex)
        {
            return ($"Failed to execute command: {ex.Message}", true);
        }
    }

    private string? ResolveInsideWorkspace(string candidate)
    {
        var combined = Path.IsPathRooted(candidate)
            ? Path.GetFullPath(candidate)
            : Path.GetFullPath(Path.Combine(_rootFullPath, candidate));

        var normalizedRoot = _rootFullPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (combined.Equals(_rootFullPath, StringComparison.Ordinal)
            || combined.StartsWith(normalizedRoot, StringComparison.Ordinal))
        {
            return combined;
        }

        return null;
    }

    private static string? TryGetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int? TryGetInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt32(out var val)
            ? val
            : null;
}

public sealed record WorkspaceToolSpec(string Name, string Description, string InputSchemaJson);
