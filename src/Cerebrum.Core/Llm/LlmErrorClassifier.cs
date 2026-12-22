using System.Net;
using System.Text.RegularExpressions;
using Cerebrum.Core.Localization;

namespace Cerebrum.Core.Llm;

/// <summary>
/// User-friendly classification of an LLM failure.
/// Severity: 1 = Warning (transient/recoverable), 2 = Error (configuration/auth/model).
/// </summary>
public sealed record ClassifiedLlmError(
    string Category,
    string UserMessage,
    int Severity);

public static partial class LlmErrorClassifier
{
    public static ClassifiedLlmError Classify(Exception ex, string? language, string? providerName = null)
    {
        ArgumentNullException.ThrowIfNull(ex);

        bool ru = CerebrumStrings.IsRussian(language);
        string providerLabel = string.IsNullOrWhiteSpace(providerName) ? "LLM" : providerName.Trim();

        Exception effective = UnwrapException(ex);
        string rawMessage = MaskSecrets(effective.Message ?? string.Empty);
        string combined = CollectMessages(ex);
        string lower = combined.ToLowerInvariant();
        HttpStatusCode? status = FindHttpStatus(ex);

        if (status == HttpStatusCode.Unauthorized ||
            ContainsAny(lower, "401", "unauthorized", "token expired", "invalid api key", "invalid_api_key", "authentication", "not logged in", "auth failed"))
        {
            return new ClassifiedLlmError(
                Category: "Auth",
                UserMessage: ru
                    ? $"Ошибка авторизации {providerLabel} (401): проверьте API-ключ или войдите в аккаунт заново."
                    : $"{providerLabel} authentication error (401): check your API key or sign in again.",
                Severity: 2);
        }

        if (status == HttpStatusCode.PaymentRequired ||
            ContainsAny(lower, "402", "insufficient balance", "insufficient_quota", "quota", "credits", "payment required", "out of credits", "billing"))
        {
            return new ClassifiedLlmError(
                Category: "Quota",
                UserMessage: ru
                    ? $"Недостаточно средств или исчерпана квота {providerLabel} (402)."
                    : $"{providerLabel} quota exhausted or insufficient balance (402).",
                Severity: 2);
        }

        if (status == HttpStatusCode.NotFound ||
            ContainsAny(lower, "404", "invalid model selection", "invalid model", "model not found", "model_not_found", "unknown model", "does not exist"))
        {
            return new ClassifiedLlmError(
                Category: "InvalidModel",
                UserMessage: ru
                    ? $"Модель не найдена или указана неверно в {providerLabel} (404)."
                    : $"Model not found or invalid model selection for {providerLabel} (404).",
                Severity: 2);
        }

        if (status == HttpStatusCode.TooManyRequests ||
            ContainsAny(lower, "429", "rate limit", "too many requests", "rate_limit_exceeded"))
        {
            return new ClassifiedLlmError(
                Category: "RateLimit",
                UserMessage: ru
                    ? $"Превышен лимит запросов к {providerLabel} (429). Попробуйте чуть позже."
                    : $"{providerLabel} rate limit reached (429). Please try again shortly.",
                Severity: 1);
        }

        if (effective is TimeoutException or OperationCanceledException ||
            ContainsAny(lower, "timeout", "timed out", "connection refused", "actively refused", "no connection could be made", "name or service not known", "host is unknown", "unable to connect"))
        {
            return new ClassifiedLlmError(
                Category: "Timeout",
                UserMessage: ru
                    ? $"Не удалось связаться с {providerLabel}: таймаут или соединение отклонено."
                    : $"Could not reach {providerLabel}: request timed out or connection refused.",
                Severity: 1);
        }

        string safeSnippet = rawMessage.Length > 180 ? rawMessage[..180] + "..." : rawMessage;
        return new ClassifiedLlmError(
            Category: "Unknown",
            UserMessage: ru
                ? $"Ошибка {providerLabel}: {safeSnippet}"
                : $"{providerLabel} error: {safeSnippet}",
            Severity: 2);
    }

    public static string MaskSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string masked = BearerTokenRegex().Replace(text, "Bearer [REDACTED]");
        masked = ApiKeySkRegex().Replace(masked, "sk-[REDACTED]");
        masked = GoogleApiKeyRegex().Replace(masked, "AIza[REDACTED]");
        masked = QueryKeyParamRegex().Replace(masked, "$1[REDACTED]");
        return masked;
    }

    private static Exception UnwrapException(Exception ex)
    {
        if (ex is AggregateException agg)
        {
            AggregateException flattened = agg.Flatten();
            if (flattened.InnerExceptions.Count > 0)
            {
                return flattened.InnerExceptions[0];
            }
        }

        return ex;
    }

    private static string CollectMessages(Exception ex)
    {
        var parts = new List<string>();
        var queue = new Queue<Exception>();
        queue.Enqueue(ex);
        var seen = new HashSet<Exception>();

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(current.Message))
            {
                parts.Add(MaskSecrets(current.Message));
            }

            if (current is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    queue.Enqueue(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return string.Join(" | ", parts);
    }

    private static HttpStatusCode? FindHttpStatus(Exception ex)
    {
        var queue = new Queue<Exception>();
        queue.Enqueue(ex);
        var seen = new HashSet<Exception>();

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current))
            {
                continue;
            }

            if (current is HttpRequestException httpEx && httpEx.StatusCode.HasValue)
            {
                return httpEx.StatusCode.Value;
            }

            if (current is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    queue.Enqueue(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return null;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9\-_]{8,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeySkRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{10,}", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"([?&]key=)[^&\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QueryKeyParamRegex();
}
