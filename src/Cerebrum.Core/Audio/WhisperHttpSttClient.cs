using System.Net.Http.Headers;
using System.Text.Json;
using Cerebrum.Core.Config;

namespace Cerebrum.Core.Audio;

public sealed class WhisperHttpSttClient : ISpeechToTextClient
{
    private readonly CerebrumConfig _config;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;
    private readonly HttpClient _httpClient;
    private bool _disposed;

    public WhisperHttpSttClient(
        CerebrumConfig config,
        HttpMessageHandler? httpMessageHandler = null,
        Func<CerebrumConfig>? configSnapshotProvider = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _configSnapshotProvider = configSnapshotProvider ?? (() => _config);
        _httpClient = httpMessageHandler is null
            ? new HttpClient()
            : new HttpClient(httpMessageHandler, disposeHandler: false);
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<string?> TranscribeWavAsync(
        byte[] wavAudio,
        string language,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (wavAudio is null || wavAudio.Length == 0)
        {
            return null;
        }

        var cfg = _configSnapshotProvider();
        var endpoint = string.IsNullOrWhiteSpace(cfg.SttEndpointUrl)
            ? CerebrumConfig.DefaultSttEndpointUrl
            : cfg.SttEndpointUrl.Trim();
        var model = string.IsNullOrWhiteSpace(cfg.SttModel)
            ? CerebrumConfig.DefaultSttModel
            : cfg.SttModel.Trim();

        using var timeoutCts = CreateRequestTimeoutCts(cfg, cancellationToken);
        using var form = new MultipartFormDataContent();

        var fileContent = new ByteArrayContent(wavAudio);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent("json"), "response_format");

        var normalizedLang = (language ?? string.Empty).Trim();
        if (normalizedLang.Length > 0)
        {
            form.Add(new StringContent(normalizedLang), "language");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = form
        };

        if (!string.IsNullOrWhiteSpace(cfg.SttApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.SttApiKey.Trim());
        }

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string errorBody;
            try
            {
                errorBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                errorBody = string.Empty;
            }

            if (errorBody.Length > 512)
            {
                errorBody = errorBody[..512] + "...";
            }

            throw new HttpRequestException(
                $"STT endpoint returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {errorBody}".Trim(),
                inner: null,
                statusCode: response.StatusCode);
        }

        var rawBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return ParseTranscriptionBody(rawBody);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }

    private static CancellationTokenSource CreateRequestTimeoutCts(CerebrumConfig cfg, CancellationToken externalToken)
    {
        var timeoutSeconds = Math.Max(3, cfg.SttTimeoutSeconds);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        return cts;
    }

    private static string? ParseTranscriptionBody(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return null;
        }

        var trimmed = rawBody.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("text", out var textProp) &&
                    textProp.ValueKind == JsonValueKind.String)
                {
                    var extracted = (textProp.GetString() ?? string.Empty).Trim();
                    return extracted.Length > 0 ? extracted : null;
                }
            }
            catch (JsonException)
            {
                // Fall back to plain text below.
            }
        }

        return trimmed.Length > 0 ? trimmed : null;
    }
}
