using System.Runtime.InteropServices;
using Longhouse.Core;

namespace Cerebrum.Mod;

/// <summary>
/// Thread-safe in-memory WAV playback on Windows using WinMM <c>PlaySoundW</c>.
/// Keeps the active WAV buffer pinned with <see cref="GCHandle"/> until playback is stopped or replaced.
/// </summary>
public sealed class AudioPlaybackService : IDisposable
{
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;

    private readonly ILogger _logger;
    private readonly object _sync = new();

    private GCHandle _pinnedWav;
    private bool _hasPinnedWav;
    private bool _disposed;

    public AudioPlaybackService(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool PlayWav(byte[] wavBytes)
    {
        if (_disposed || !OperatingSystem.IsWindows() || wavBytes == null || wavBytes.Length < 44)
        {
            return false;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            try
            {
                StopLocked();

                _pinnedWav = GCHandle.Alloc(wavBytes, GCHandleType.Pinned);
                _hasPinnedWav = true;

                nint ptr = _pinnedWav.AddrOfPinnedObject();
                bool ok = PlaySoundW(ptr, 0, SndMemory | SndAsync | SndNoDefault);
                if (!ok)
                {
                    _logger.Warn($"[Cerebrum][Audio] PlaySoundW returned false for WAV buffer ({wavBytes.Length} bytes).");
                    ReleasePinnedLocked();
                }

                return ok;
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][Audio] PlayWav failed: {ex.Message}");
                ReleasePinnedLocked();
                return false;
            }
        }
    }

    public void Stop()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_sync)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        try
        {
            _ = PlaySoundW(0, 0, 0);
        }
        catch
        {
            // Ignore WinMM stop failures.
        }

        ReleasePinnedLocked();
    }

    private void ReleasePinnedLocked()
    {
        if (_hasPinnedWav)
        {
            if (_pinnedWav.IsAllocated)
            {
                _pinnedWav.Free();
            }

            _hasPinnedWav = false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopLocked();
        }
    }

    [DllImport("winmm.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundW(nint pszSound, nint hmod, uint fdwSound);
}
