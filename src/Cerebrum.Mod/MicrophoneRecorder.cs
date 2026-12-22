using Longhouse.Butter;
using Longhouse.Core;

namespace Cerebrum.Mod;

/// <summary>
/// Microphone recorder delegating capture and device enumeration to <see cref="IAudioService"/>
/// and <see cref="IMicrophoneCapture"/> in <c>Longhouse.Butter</c>. Contains zero direct P/Invoke calls.
/// </summary>
public sealed class MicrophoneRecorder : IDisposable
{
    private const int SampleRate = 16000;
    private const int Channels = 1;

    private readonly IAudioService? _audioService;
    private readonly ILogger _logger;
    private readonly object _sync = new();

    private IMicrophoneCapture? _capture;
    private volatile bool _disposed;

    public bool IsRecording
    {
        get
        {
            lock (_sync)
            {
                return _capture?.IsRecording == true;
            }
        }
    }

    public MicrophoneRecorder(ILogger logger, IAudioService? audioService = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _audioService = audioService;
    }

    public static IReadOnlyList<string> EnumerateInputDevices(
        string defaultLabel = "Default (Windows)",
        IAudioService? audioService = null)
    {
        var devices = new List<string> { defaultLabel };
        if (audioService is null)
        {
            return devices;
        }

        try
        {
            foreach (AudioInputDevice dev in audioService.GetInputDevices())
            {
                devices.Add(string.IsNullOrWhiteSpace(dev.Name) ? $"Microphone #{dev.Index + 1}" : dev.Name.Trim());
            }
        }
        catch
        {
            // Return at least the default option.
        }

        return devices;
    }

    public bool StartRecording(int deviceIndex = -1)
    {
        if (_disposed || _audioService is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _capture?.IsRecording == true)
            {
                return false;
            }

            try
            {
                _capture?.Dispose();
                _capture = _audioService.CreateMicrophoneCapture();
                _capture.Start(deviceIndex, SampleRate, Channels);
                bool started = _capture.IsRecording;
                if (started)
                {
                    _logger.Info($"[Cerebrum][STT] Microphone recording started (device={deviceIndex}, 16kHz 16-bit mono PCM).");
                }
                else
                {
                    _logger.Warn($"[Cerebrum][STT] Microphone capture did not enter recording state (device={deviceIndex}).");
                }

                return started;
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][STT] StartRecording failed: {ex.Message}");
                try
                {
                    _capture?.Dispose();
                }
                catch
                {
                    // Ignore dispose error.
                }

                _capture = null;
                return false;
            }
        }
    }

    public byte[]? StopAndBuildWav()
    {
        IMicrophoneCapture? capture;
        lock (_sync)
        {
            capture = _capture;
            _capture = null;
        }

        if (capture is null)
        {
            return null;
        }

        try
        {
            byte[] wav = capture.StopAndGetWav();
            if (wav is null || wav.Length <= 44)
            {
                _logger.Info("[Cerebrum][STT] Recording stopped with empty WAV.");
                return null;
            }

            _logger.Info($"[Cerebrum][STT] Recording stopped: {wav.Length} WAV bytes.");
            return wav;
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][STT] StopAndBuildWav failed: {ex.Message}");
            return null;
        }
        finally
        {
            try
            {
                capture.Dispose();
            }
            catch
            {
                // Ignore dispose error.
            }
        }
    }

    internal static byte[] BuildWavFile(byte[] pcmData)
        => WindowsAudioService.BuildWavBytes(pcmData, SampleRate, Channels);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IMicrophoneCapture? capture;
        lock (_sync)
        {
            capture = _capture;
            _capture = null;
        }

        if (capture is not null)
        {
            try
            {
                capture.Dispose();
            }
            catch
            {
                // Ignore dispose error.
            }
        }
    }
}
