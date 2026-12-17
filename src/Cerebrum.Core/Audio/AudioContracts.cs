namespace Cerebrum.Core.Audio;

public sealed record VoiceProfile(
    string VoiceId,
    string Category,
    float Speed = 1.0f);

public interface ITtsClient : IDisposable
{
    Task<byte[]?> SynthesizeWavAsync(
        string text,
        VoiceProfile voice,
        CancellationToken cancellationToken = default);
}

public interface ISpeechToTextClient : IDisposable
{
    Task<string?> TranscribeWavAsync(
        byte[] wavAudio,
        string language,
        CancellationToken cancellationToken = default);
}
