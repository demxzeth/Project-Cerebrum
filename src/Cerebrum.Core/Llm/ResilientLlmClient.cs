using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Llm;

public sealed class ResilientLlmClient : ILlmClient
{
    private readonly ILlmClient _primaryClient;
    private readonly ILlmClient? _fallbackClient;
    private readonly Func<string, ILlmClient>? _modelClientFactory;
    private readonly CerebrumConfig _config;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;
    private readonly Action<string>? _logInfo;
    private readonly Action<string>? _logWarn;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly bool _disposeClients;
    private bool _disposed;

    public ResilientLlmClient(
        ILlmClient primaryClient,
        CerebrumConfig config,
        ILlmClient? fallbackClient = null,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        bool disposeClients = true,
        Func<CerebrumConfig>? configSnapshotProvider = null,
        Func<string, ILlmClient>? modelClientFactory = null)
    {
        _primaryClient = primaryClient ?? throw new ArgumentNullException(nameof(primaryClient));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _configSnapshotProvider = configSnapshotProvider ?? (() => _config);
        _fallbackClient = fallbackClient;
        _modelClientFactory = modelClientFactory;
        _logInfo = logInfo;
        _logWarn = logWarn;
        _delayAsync = delayAsync ?? Task.Delay;
        _disposeClients = disposeClients;
    }

    public Task<LlmCompletionResult> CompleteChatAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default) =>
        CompleteChatAsync(messages, includeTools: false, cancellationToken);

    public async Task<LlmCompletionResult> CompleteChatAsync(
        IReadOnlyList<ChatMessage> messages,
        bool includeTools,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(messages);

        var cfg = _configSnapshotProvider();
        var overallStopwatch = Stopwatch.StartNew();
        var primaryProviderName = ResolvePrimaryProviderName(cfg);

        Exception? lastException = null;
        var maxRetries = Math.Clamp(cfg.MaxRetries, 0, 10);

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var result = await _primaryClient
                    .CompleteChatAsync(messages, includeTools, cancellationToken)
                    .ConfigureAwait(false);

                overallStopwatch.Stop();
                var enriched = result with
                {
                    TotalDuration = overallStopwatch.Elapsed,
                    ProviderUsed = primaryProviderName,
                    UsedFallback = false
                };

                LogTelemetry(enriched, streaming: false, attempt);
                return enriched;
            }
            catch (Exception ex) when (IsTransientException(ex, cancellationToken) && attempt < maxRetries)
            {
                lastException = ex;
                var delay = ComputeRetryDelay(cfg, attempt);
                _logWarn?.Invoke(
                    $"LLM primary ({primaryProviderName}) attempt {attempt + 1}/{maxRetries + 1} failed with transient error ({ex.GetType().Name}: {ex.Message}). Retrying in {delay.TotalMilliseconds:0}ms.");
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lastException = ex;
                break;
            }
        }

        if (_modelClientFactory is not null && cfg.FallbackModels is { Count: > 0 } && !cancellationToken.IsCancellationRequested)
        {
            foreach (var fallbackModel in cfg.FallbackModels)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(fallbackModel) ||
                    string.Equals(fallbackModel.Trim(), cfg.Model?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _logWarn?.Invoke(
                    $"LLM primary model '{cfg.Model}' failed ({lastException?.GetType().Name}: {lastException?.Message}). Trying fallback model '{fallbackModel}'.");

                try
                {
                    using var altClient = _modelClientFactory(fallbackModel.Trim());
                    var altResult = await altClient
                        .CompleteChatAsync(messages, includeTools, cancellationToken)
                        .ConfigureAwait(false);

                    overallStopwatch.Stop();
                    var enrichedAlt = altResult with
                    {
                        TotalDuration = overallStopwatch.Elapsed,
                        ProviderUsed = $"{primaryProviderName}:{fallbackModel.Trim()}",
                        UsedFallback = true
                    };
                    LogTelemetry(enrichedAlt, streaming: false, retriesUsed: maxRetries);
                    return enrichedAlt;
                }
                catch (Exception altEx)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    lastException = altEx;
                }
            }
        }

        if (CanUseFallback(cfg, cancellationToken))
        {
            var fallbackProviderName = cfg.FallbackProvider.ToString();
            _logWarn?.Invoke(
                $"LLM primary ({primaryProviderName}) exhausted retries ({lastException?.GetType().Name}: {lastException?.Message}). Falling back to {fallbackProviderName}.");

            try
            {
                var fallbackResult = await _fallbackClient!
                    .CompleteChatAsync(messages, includeTools, cancellationToken)
                    .ConfigureAwait(false);

                overallStopwatch.Stop();
                var enrichedFallback = fallbackResult with
                {
                    TotalDuration = overallStopwatch.Elapsed,
                    ProviderUsed = fallbackProviderName,
                    UsedFallback = true
                };

                LogTelemetry(enrichedFallback, streaming: false, retriesUsed: maxRetries);
                return enrichedFallback;
            }
            catch (Exception fallbackEx)
            {
                if (lastException is not null)
                {
                    throw new AggregateException(
                        $"Both primary ({primaryProviderName}) and fallback ({fallbackProviderName}) LLM requests failed. " +
                        $"Primary: {lastException.Message} | Fallback: {fallbackEx.Message}",
                        lastException,
                        fallbackEx);
                }

                throw;
            }
        }

        ExceptionDispatchInfo.Capture(lastException!).Throw();
        throw lastException!;
    }

    public Task<LlmCompletionResult> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        Action<string> onDelta,
        CancellationToken cancellationToken = default) =>
        StreamChatAsync(messages, onDelta, includeTools: false, cancellationToken);

    public async Task<LlmCompletionResult> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        Action<string> onDelta,
        bool includeTools,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(onDelta);

        var cfg = _configSnapshotProvider();
        var overallStopwatch = Stopwatch.StartNew();
        var primaryProviderName = ResolvePrimaryProviderName(cfg);

        Exception? lastException = null;
        var maxRetries = Math.Clamp(cfg.MaxRetries, 0, 10);
        var anyDeltaSent = false;

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TimeSpan? ttft = null;
            var attemptStopwatch = Stopwatch.StartNew();

            void TrackedOnDelta(string delta)
            {
                if (!string.IsNullOrEmpty(delta))
                {
                    if (!anyDeltaSent)
                    {
                        anyDeltaSent = true;
                        ttft = attemptStopwatch.Elapsed;
                    }

                    onDelta(delta);
                }
            }

            try
            {
                var result = await _primaryClient
                    .StreamChatAsync(messages, TrackedOnDelta, includeTools, cancellationToken)
                    .ConfigureAwait(false);

                overallStopwatch.Stop();
                var enriched = result with
                {
                    TimeToFirstToken = ttft ?? result.TimeToFirstToken,
                    TotalDuration = overallStopwatch.Elapsed,
                    ProviderUsed = primaryProviderName,
                    UsedFallback = false
                };

                LogTelemetry(enriched, streaming: true, attempt);
                return enriched;
            }
            catch (Exception ex) when (!anyDeltaSent && IsTransientException(ex, cancellationToken) && attempt < maxRetries)
            {
                lastException = ex;
                var delay = ComputeRetryDelay(cfg, attempt);
                _logWarn?.Invoke(
                    $"LLM stream primary ({primaryProviderName}) attempt {attempt + 1}/{maxRetries + 1} failed before first token ({ex.GetType().Name}: {ex.Message}). Retrying in {delay.TotalMilliseconds:0}ms.");
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lastException = ex;
                break;
            }
        }

        if (!anyDeltaSent && _modelClientFactory is not null && cfg.FallbackModels is { Count: > 0 } && !cancellationToken.IsCancellationRequested)
        {
            foreach (var fallbackModel in cfg.FallbackModels)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(fallbackModel) ||
                    string.Equals(fallbackModel.Trim(), cfg.Model?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _logWarn?.Invoke(
                    $"LLM stream primary model '{cfg.Model}' failed before first token ({lastException?.GetType().Name}: {lastException?.Message}). Trying fallback model '{fallbackModel}'.");

                TimeSpan? altTtft = null;
                var altStopwatch = Stopwatch.StartNew();

                void TrackedAltOnDelta(string delta)
                {
                    if (!string.IsNullOrEmpty(delta))
                    {
                        if (!anyDeltaSent)
                        {
                            anyDeltaSent = true;
                            altTtft = altStopwatch.Elapsed;
                        }

                        onDelta(delta);
                    }
                }

                try
                {
                    using var altClient = _modelClientFactory(fallbackModel.Trim());
                    var altResult = await altClient
                        .StreamChatAsync(messages, TrackedAltOnDelta, includeTools, cancellationToken)
                        .ConfigureAwait(false);

                    overallStopwatch.Stop();
                    var enrichedAlt = altResult with
                    {
                        TimeToFirstToken = altTtft ?? altResult.TimeToFirstToken,
                        TotalDuration = overallStopwatch.Elapsed,
                        ProviderUsed = $"{primaryProviderName}:{fallbackModel.Trim()}",
                        UsedFallback = true
                    };
                    LogTelemetry(enrichedAlt, streaming: true, retriesUsed: maxRetries);
                    return enrichedAlt;
                }
                catch (Exception altEx)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    lastException = altEx;
                    if (anyDeltaSent)
                    {
                        break;
                    }
                }
            }
        }

        if (!anyDeltaSent && CanUseFallback(cfg, cancellationToken))
        {
            var fallbackProviderName = cfg.FallbackProvider.ToString();
            _logWarn?.Invoke(
                $"LLM stream primary ({primaryProviderName}) failed before first token ({lastException?.GetType().Name}: {lastException?.Message}). Falling back to {fallbackProviderName}.");

            TimeSpan? fallbackTtft = null;
            var fallbackStopwatch = Stopwatch.StartNew();

            void TrackedFallbackOnDelta(string delta)
            {
                if (!string.IsNullOrEmpty(delta))
                {
                    fallbackTtft ??= fallbackStopwatch.Elapsed;
                    onDelta(delta);
                }
            }

            try
            {
                var fallbackResult = await _fallbackClient!
                    .StreamChatAsync(messages, TrackedFallbackOnDelta, includeTools, cancellationToken)
                    .ConfigureAwait(false);

                overallStopwatch.Stop();
                var enrichedFallback = fallbackResult with
                {
                    TimeToFirstToken = fallbackTtft ?? fallbackResult.TimeToFirstToken,
                    TotalDuration = overallStopwatch.Elapsed,
                    ProviderUsed = fallbackProviderName,
                    UsedFallback = true
                };

                LogTelemetry(enrichedFallback, streaming: true, retriesUsed: maxRetries);
                return enrichedFallback;
            }
            catch (Exception fallbackEx)
            {
                if (lastException is not null)
                {
                    throw new AggregateException(
                        $"Both primary ({primaryProviderName}) and fallback ({fallbackProviderName}) LLM stream requests failed. " +
                        $"Primary: {lastException.Message} | Fallback: {fallbackEx.Message}",
                        lastException,
                        fallbackEx);
                }

                throw;
            }
        }

        ExceptionDispatchInfo.Capture(lastException!).Throw();
        throw lastException!;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_disposeClients)
        {
            _primaryClient.Dispose();
            _fallbackClient?.Dispose();
        }
    }

    public static bool IsTransientException(Exception exception, CancellationToken externalToken)
    {
        if (externalToken.IsCancellationRequested)
        {
            return false;
        }

        return exception switch
        {
            HttpRequestException httpEx => IsTransientHttpStatus(httpEx.StatusCode),
            TimeoutException => true,
            OperationCanceledException => !externalToken.IsCancellationRequested,
            IOException => true,
            _ => false
        };
    }

    private static bool IsTransientHttpStatus(HttpStatusCode? statusCode)
    {
        if (!statusCode.HasValue)
        {
            // Network-level failure (DNS, connection refused/reset, etc.)
            return true;
        }

        return statusCode.Value is
            HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;
    }

    private static TimeSpan ComputeRetryDelay(CerebrumConfig cfg, int attempt)
    {
        var baseMs = Math.Max(0, cfg.RetryBaseDelayMs);
        if (baseMs == 0)
        {
            return TimeSpan.Zero;
        }

        var shift = Math.Clamp(attempt, 0, 10);
        var delayMs = Math.Min(60_000L, (long)baseMs * (1L << shift));
        return TimeSpan.FromMilliseconds(delayMs);
    }

    private bool CanUseFallback(CerebrumConfig cfg, CancellationToken externalToken) =>
        _fallbackClient is not null &&
        cfg.EnableFallbackProvider &&
        !externalToken.IsCancellationRequested;

    private static string ResolvePrimaryProviderName(CerebrumConfig cfg) =>
        cfg.IsAntigravityProvider()
            ? LlmProviderPreset.Antigravity.ToString()
            : cfg.Provider.ToString();

    private void LogTelemetry(LlmCompletionResult result, bool streaming, int retriesUsed)
    {
        if (_logInfo is null)
        {
            return;
        }

        var ttftPart = result.TimeToFirstToken.HasValue
            ? $", ttft={result.TimeToFirstToken.Value.TotalMilliseconds:0}ms"
            : string.Empty;
        var totalPart = result.TotalDuration.HasValue
            ? $"{result.TotalDuration.Value.TotalMilliseconds:0}ms"
            : "n/a";
        var tokensPart = result.PromptTokens.HasValue || result.CompletionTokens.HasValue
            ? $", tokens={result.PromptTokens ?? 0}/{result.CompletionTokens ?? 0}"
            : string.Empty;
        var cachedPart = result.CachedPromptTokens.HasValue
            ? $", cached={result.CachedPromptTokens.Value}"
            : string.Empty;

        _logInfo(
            $"LLM {(streaming ? "stream" : "complete")} via {result.ProviderUsed} " +
            $"(fallback={result.UsedFallback}, retries={retriesUsed}, total={totalPart}{ttftPart}{tokensPart}{cachedPart}).");
    }
}
