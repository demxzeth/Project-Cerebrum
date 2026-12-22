using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Llm;

public delegate Task<string> AntigravityCliProcessRunner(
    string cliPath,
    string arguments,
    string prompt,
    Action<string>? onOutputChunk,
    CancellationToken cancellationToken);

public sealed partial class AntigravityCliTransport : ILlmClient
{
    public const int MinimumTimeoutSeconds = 10;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly CerebrumConfig _config;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;
    private readonly AntigravityCliProcessRunner _processRunner;
    private bool _disposed;

    public AntigravityCliTransport(
        CerebrumConfig config,
        AntigravityCliProcessRunner? processRunner = null,
        Func<CerebrumConfig>? configSnapshotProvider = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _configSnapshotProvider = configSnapshotProvider ?? (() => _config);
        _processRunner = processRunner ?? RunCliProcessAsync;
    }

    public async Task<LlmCompletionResult> CompleteChatAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(messages);

        var cfg = _configSnapshotProvider();
        using var timeoutCts = CreateRequestTimeoutCts(cfg, cancellationToken);
        var cliPath = ResolveCliPath(cfg.AntigravityCliPath);
        var model = NormalizeModelName(cfg.Model);
        var arguments = BuildArguments(model, cfg.AntigravitySkipPermissions);
        var prompt = BuildPrompt(messages);

        var rawReply = await _processRunner(cliPath, arguments, prompt, null, timeoutCts.Token)
            .ConfigureAwait(false);

        var cleaned = ParseReply(rawReply);
        return new LlmCompletionResult(
            Content: cleaned,
            FinishReason: "stop");
    }

    public async Task<LlmCompletionResult> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        Action<string> onDelta,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(onDelta);

        var cfg = _configSnapshotProvider();
        using var timeoutCts = CreateRequestTimeoutCts(cfg, cancellationToken);
        var cliPath = ResolveCliPath(cfg.AntigravityCliPath);
        var model = NormalizeModelName(cfg.Model);
        var arguments = BuildArguments(model, cfg.AntigravitySkipPermissions);
        var prompt = BuildPrompt(messages);

        var emittedAnyDelta = false;
        var rawReply = await _processRunner(
                cliPath,
                arguments,
                prompt,
                chunk =>
                {
                    if (!string.IsNullOrEmpty(chunk))
                    {
                        emittedAnyDelta = true;
                        onDelta(chunk);
                    }
                },
                timeoutCts.Token)
            .ConfigureAwait(false);

        var cleaned = ParseReply(rawReply);
        if (!emittedAnyDelta && !string.IsNullOrEmpty(cleaned))
        {
            onDelta(cleaned);
        }

        return new LlmCompletionResult(
            Content: cleaned,
            FinishReason: "stop");
    }

    public void Dispose()
    {
        _disposed = true;
    }

    public static string ResolveCliPath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var trimmed = configuredPath.Trim().Trim('"');
            if (File.Exists(trimmed))
            {
                return trimmed;
            }

            if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var withExe = trimmed + ".exe";
                if (File.Exists(withExe))
                {
                    return withExe;
                }
            }

            if (Directory.Exists(trimmed))
            {
                var inDir = Path.Combine(trimmed, "agy.exe");
                if (File.Exists(inDir))
                {
                    return inDir;
                }
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var defaultCandidate = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            if (File.Exists(defaultCandidate))
            {
                return defaultCandidate;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var trimmedSegment = segment.Trim('"');
                    if (string.IsNullOrWhiteSpace(trimmedSegment))
                    {
                        continue;
                    }

                    var candidateExe = Path.Combine(trimmedSegment, "agy.exe");
                    if (File.Exists(candidateExe))
                    {
                        return candidateExe;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        return "agy";
    }

    public static string NormalizeModelName(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return CerebrumConfig.DefaultAntigravityModel;
        }

        var normalized = model.Trim().ToLowerInvariant();
        normalized = WhitespaceRegex().Replace(normalized, "-");

        if (normalized.StartsWith("claude", StringComparison.Ordinal) ||
            normalized.StartsWith("gemini-4", StringComparison.Ordinal))
        {
            normalized = normalized.Replace('.', '-');
        }

        normalized = MultiHyphenRegex().Replace(normalized, "-").Trim('-');
        return string.IsNullOrEmpty(normalized) ? CerebrumConfig.DefaultAntigravityModel : normalized;
    }

    public static string BuildArguments(string model) => BuildArguments(model, skipPermissions: true);

    public static string BuildArguments(string model, bool skipPermissions)
    {
        var normalizedModel = NormalizeModelName(model);
        var escapedModel = EscapeArgument(normalizedModel);
        var prefix = skipPermissions ? "--dangerously-skip-permissions " : string.Empty;
        return $"{prefix}--input-format text --model {escapedModel} --disable-slash-commands";
    }

    public static string BuildPrompt(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var sb = new StringBuilder();
        var systemParts = new List<string>();
        var conversationParts = new List<string>();

        foreach (var message in messages)
        {
            var content = (message.Content ?? string.Empty).Trim();
            if (content.Length == 0)
            {
                continue;
            }

            switch (message.Role)
            {
                case ChatRole.System:
                    systemParts.Add(content);
                    break;
                case ChatRole.User:
                    conversationParts.Add($"User: {content}");
                    break;
                case ChatRole.Assistant:
                    conversationParts.Add($"Assistant: {content}");
                    break;
            }
        }

        if (systemParts.Count > 0)
        {
            sb.AppendLine("[System]");
            sb.AppendLine(string.Join("\n\n", systemParts));
        }

        if (conversationParts.Count > 0)
        {
            if (sb.Length > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine(string.Join("\n\n", conversationParts));
        }

        return sb.ToString().Trim();
    }

    public static string ParseReply(string? rawReply)
    {
        if (string.IsNullOrWhiteSpace(rawReply))
        {
            return string.Empty;
        }

        var trimmed = rawReply.Trim();
        var fenceMatch = OuterMarkdownFenceRegex().Match(trimmed);
        if (fenceMatch.Success)
        {
            return fenceMatch.Groups["inner"].Value.Trim();
        }

        return trimmed;
    }

    private static CancellationTokenSource CreateRequestTimeoutCts(CerebrumConfig cfg, CancellationToken externalToken)
    {
        var timeoutSeconds = Math.Max(MinimumTimeoutSeconds, cfg.TimeoutSeconds);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        return cts;
    }

    private static async Task<string> RunCliProcessAsync(
        string cliPath,
        string arguments,
        string prompt,
        Action<string>? onOutputChunk,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = cliPath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.Environment["AGY_CLI_NONINTERACTIVE_HEADLESS"] = "true";
        startInfo.Environment["AGY_CLI_INTERACTIVE_HEADLESS"] = "true";

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start Antigravity CLI process '{cliPath}'.");
        }

        using var cancellationRegistration = cancellationToken.Register(() => TryKillProcessTree(process));

        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        // Write stdin and read stdout in parallel to avoid pipe deadlocks on large prompts.
        var stdinTask = WriteStdinSafeAsync(process, prompt, cancellationToken);

        var stdoutBuilder = new StringBuilder();
        var firstLine = true;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            var chunk = firstLine ? line : "\n" + line;
            firstLine = false;
            stdoutBuilder.Append(chunk);
            onOutputChunk?.Invoke(chunk);
        }

        await stdinTask.ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var stdout = stdoutBuilder.ToString();

        if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
        {
            var errText = string.IsNullOrWhiteSpace(stderr)
                ? $"Antigravity CLI exited with code {process.ExitCode}."
                : $"Antigravity CLI exited with code {process.ExitCode}: {stderr.Trim()}";
            throw new InvalidOperationException(errText);
        }

        if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
        {
            var errText = $"Antigravity CLI exited with code {process.ExitCode}: {stderr.Trim()}";
            throw new InvalidOperationException(errText);
        }

        return stdout;
    }

    private static async Task WriteStdinSafeAsync(Process process, string prompt, CancellationToken cancellationToken)
    {
        try
        {
            await process.StandardInput.WriteAsync(prompt.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // CLI may close stdin early on immediate error (e.g. invalid model selection or auth error).
        }
        catch (ObjectDisposedException)
        {
            // Process input stream already closed.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch
            {
                // Best-effort close.
            }
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may have already exited or cannot be killed.
        }
    }

    private static string EscapeArgument(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        var needsQuotes = value.Any(c => char.IsWhiteSpace(c) || c == '"' || c == '\\');
        if (!needsQuotes)
        {
            return value;
        }

        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"-{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiHyphenRegex();

    [GeneratedRegex(@"^```[^\r\n]*\r?\n(?<inner>[\s\S]*?)\r?\n```$", RegexOptions.CultureInvariant)]
    private static partial Regex OuterMarkdownFenceRegex();
}
