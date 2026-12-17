using System.Net;
using Cerebrum.Core.Audio;
using Cerebrum.Core.Config;
using Xunit;

namespace Cerebrum.Tests;

public sealed class AudioClientsTests
{
    private sealed class HangingHttpMessageHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task LocalHttpTtsClient_CancelsHungRequestAfterTtsTimeout()
    {
        var config = new CerebrumConfig
        {
            TtsEndpointUrl = "http://127.0.0.1:18888/v1/audio/speech",
            TtsTimeoutSeconds = 1
        };

        using var handler = new HangingHttpMessageHandler();
        using var client = new LocalHttpTtsClient(config, handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SynthesizeWavAsync("hello", new VoiceProfile("alloy", "adult_male", 1.0f)));
    }

    [Fact]
    public async Task WhisperHttpSttClient_CancelsHungRequestAfterSttTimeout()
    {
        var config = new CerebrumConfig
        {
            SttEndpointUrl = "http://127.0.0.1:18888/v1/audio/transcriptions",
            SttTimeoutSeconds = 1
        };

        using var handler = new HangingHttpMessageHandler();
        using var client = new WhisperHttpSttClient(config, handler);

        byte[] fakeWav = new byte[64];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.TranscribeWavAsync(fakeWav, "en"));
    }
}
