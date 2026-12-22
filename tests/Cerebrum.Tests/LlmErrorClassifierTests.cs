using System.Net;
using Cerebrum.Core.Llm;
using Xunit;

namespace Cerebrum.Tests;

public sealed class LlmErrorClassifierTests
{
    [Fact]
    public void Classify_Http401AndAuthMessages_ReturnsAuthErrorSeverity2()
    {
        var http401 = new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
        var classifiedEn = LlmErrorClassifier.Classify(http401, "en", "OpenRouter");
        Assert.Equal("Auth", classifiedEn.Category);
        Assert.Equal(2, classifiedEn.Severity);
        Assert.Contains("401", classifiedEn.UserMessage);
        Assert.Contains("OpenRouter", classifiedEn.UserMessage);

        var expired = new InvalidOperationException("token expired for account");
        var classifiedRu = LlmErrorClassifier.Classify(expired, "ru", "Antigravity");
        Assert.Equal("Auth", classifiedRu.Category);
        Assert.Equal(2, classifiedRu.Severity);
        Assert.Contains("401", classifiedRu.UserMessage);
        Assert.Contains("Antigravity", classifiedRu.UserMessage);
    }

    [Fact]
    public void Classify_Http402AndQuotaMessages_ReturnsQuotaErrorSeverity2()
    {
        var http402 = new HttpRequestException("Payment Required", null, HttpStatusCode.PaymentRequired);
        var classified = LlmErrorClassifier.Classify(http402, "en", "OpenRouter");
        Assert.Equal("Quota", classified.Category);
        Assert.Equal(2, classified.Severity);
        Assert.Contains("402", classified.UserMessage);

        var quotaEx = new InvalidOperationException("Error: insufficient_quota or out of credits");
        var classifiedRu = LlmErrorClassifier.Classify(quotaEx, "ru", "OpenAI");
        Assert.Equal("Quota", classifiedRu.Category);
        Assert.Equal(2, classifiedRu.Severity);
        Assert.Contains("квота", classifiedRu.UserMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Classify_Http404AndAntigravityInvalidModel_ReturnsInvalidModelSeverity2()
    {
        var http404 = new HttpRequestException("Not Found", null, HttpStatusCode.NotFound);
        var classified = LlmErrorClassifier.Classify(http404, "en", "OpenRouter");
        Assert.Equal("InvalidModel", classified.Category);
        Assert.Equal(2, classified.Severity);
        Assert.Contains("404", classified.UserMessage);

        var agyEx = new InvalidOperationException("agy stderr: invalid model selection 'gemini-99-ultra'");
        var classifiedRu = LlmErrorClassifier.Classify(agyEx, "ru", "Antigravity");
        Assert.Equal("InvalidModel", classifiedRu.Category);
        Assert.Equal(2, classifiedRu.Severity);
        Assert.Contains("Модель не найдена", classifiedRu.UserMessage);
        Assert.Contains("Antigravity", classifiedRu.UserMessage);
    }

    [Fact]
    public void Classify_Http429AndRateLimit_ReturnsRateLimitSeverity1()
    {
        var http429 = new HttpRequestException("Too Many Requests", null, HttpStatusCode.TooManyRequests);
        var classified = LlmErrorClassifier.Classify(http429, "en", "Groq");
        Assert.Equal("RateLimit", classified.Category);
        Assert.Equal(1, classified.Severity);
        Assert.Contains("429", classified.UserMessage);
    }

    [Fact]
    public void Classify_TimeoutAndConnectionRefused_ReturnsTimeoutSeverity1()
    {
        var timeoutEx = new TimeoutException("The operation has timed out.");
        var classifiedTimeout = LlmErrorClassifier.Classify(timeoutEx, "en", "Ollama");
        Assert.Equal("Timeout", classifiedTimeout.Category);
        Assert.Equal(1, classifiedTimeout.Severity);

        var refusedEx = new HttpRequestException("Connection refused (localhost:11434)");
        var classifiedRefused = LlmErrorClassifier.Classify(refusedEx, "ru", "Ollama");
        Assert.Equal("Timeout", classifiedRefused.Category);
        Assert.Equal(1, classifiedRefused.Severity);
    }

    [Fact]
    public void Classify_And_MaskSecrets_RedactsApiKeysAndBearerTokens()
    {
        string raw = "Request failed with Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.secret and key sk-proj-1234567890abcdef and AIzaSyD1234567890xyz and ?key=mySecretKey123";
        string masked = LlmErrorClassifier.MaskSecrets(raw);

        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", masked);
        Assert.DoesNotContain("sk-proj-1234567890abcdef", masked);
        Assert.DoesNotContain("AIzaSyD1234567890xyz", masked);
        Assert.DoesNotContain("mySecretKey123", masked);
        Assert.Contains("Bearer [REDACTED]", masked);
        Assert.Contains("sk-[REDACTED]", masked);
        Assert.Contains("AIza[REDACTED]", masked);
        Assert.Contains("?key=[REDACTED]", masked);

        var unknownEx = new InvalidOperationException(raw);
        var classified = LlmErrorClassifier.Classify(unknownEx, "en", "Custom");
        Assert.Equal("Unknown", classified.Category);
        Assert.Equal(2, classified.Severity);
        Assert.DoesNotContain("sk-proj-1234567890abcdef", classified.UserMessage);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", classified.UserMessage);
    }
}
