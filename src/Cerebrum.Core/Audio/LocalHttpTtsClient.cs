using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebrum.Core.Config;

namespace Cerebrum.Core.Audio;

public sealed class LocalHttpTtsClient : ITtsClient
{
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly CerebrumConfig _config;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;
    private readonly HttpClient _httpClient;
    private bool _disposed;

    public LocalHttpTtsClient(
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

    public async Task<byte[]?> SynthesizeWavAsync(
        string text,
        VoiceProfile voice,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(voice);

        var cleaned = (text ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        var cfg = _configSnapshotProvider();
        var endpoint = string.IsNullOrWhiteSpace(cfg.TtsEndpointUrl)
            ? CerebrumConfig.DefaultTtsEndpointUrl
            : cfg.TtsEndpointUrl.Trim();
        var model = string.IsNullOrWhiteSpace(cfg.TtsModel)
            ? CerebrumConfig.DefaultTtsModel
            : cfg.TtsModel.Trim();

        using var timeoutCts = CreateRequestTimeoutCts(cfg, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);

        if (!string.IsNullOrWhiteSpace(cfg.TtsApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.TtsApiKey.Trim());
        }

        var payload = new TtsRequestPayload(
            Model: model,
            Input: cleaned,
            Text: cleaned,
            Voice: voice.VoiceId,
            Speed: voice.Speed,
            ResponseFormat: "wav");

        var json = JsonSerializer.Serialize(payload, RequestJsonOptions);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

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
                $"TTS endpoint returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {errorBody}".Trim(),
                inner: null,
                statusCode: response.StatusCode);
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
        return bytes.Length > 0 ? bytes : null;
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
        var timeoutSeconds = Math.Max(3, cfg.TtsTimeoutSeconds);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        return cts;
    }

    private sealed record TtsRequestPayload(
        string Model,
        string Input,
        string Text,
        string Voice,
        float Speed,
        string ResponseFormat);
}
