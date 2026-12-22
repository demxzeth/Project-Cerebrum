using Longhouse.Butter;
using Longhouse.Core;

namespace Cerebrum.Mod;

/// <summary>
/// Thread-safe one-shot WAV playback delegating to <see cref="IAudioService"/> in <c>Longhouse.Butter</c>.
/// Contains zero direct P/Invoke calls.
/// </summary>
public sealed class AudioPlaybackService : IDisposable
{
    private readonly IAudioService? _audioService;
    private readonly ILogger _logger;
    private bool _disposed;

    public AudioPlaybackService(ILogger logger, IAudioService? audioService = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _audioService = audioService;
    }

    public bool PlayWav(byte[] wavBytes)
    {
        if (_disposed || _audioService is null || wavBytes is null || wavBytes.Length < 44)
        {
            return false;
        }

        try
        {
            bool ok = _audioService.PlayWavBytes(wavBytes);
            if (!ok)
            {
                _logger.Warn($"[Cerebrum][Audio] IAudioService.PlayWavBytes returned false ({wavBytes.Length} bytes).");
            }

            return ok;
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Audio] PlayWav failed: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        if (_disposed || _audioService is null)
        {
            return;
        }

        try
        {
            _audioService.StopAllPlayback();
        }
        catch
        {
            // Ignore audio stop failures.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }
}
