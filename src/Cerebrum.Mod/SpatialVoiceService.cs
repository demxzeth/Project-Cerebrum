using System.Buffers.Binary;
using Cerebrum.Core.Contracts;
using Cerebrum.Mod.Gameplay;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Game;

namespace Cerebrum.Mod;

/// <summary>
/// Plays WAV/PCM16 NPC speech through <see cref="IAudioService.CreatePcmStream"/> with real-time
/// distance attenuation computed by <see cref="SpatialVoiceAttenuation.ComputeVolume"/>.
/// Works for both standard TTS output and Gemini Live native audio turns.
/// </summary>
public sealed class SpatialVoiceService : IDisposable
{
    private const int DefaultSampleRate = 24000;
    private const int ChunkBytes = 19200; // ~400ms at 24kHz 16-bit mono
    private const int PrebufferChunks = 2;
    private const long MaxLeadTimeMs = 450;
    private const long SpatialRefreshIntervalMs = 300;

    private readonly IAudioService? _audioService;
    private readonly LonghouseGameplayHub? _hub;
    private readonly IGameThreadDispatcher? _dispatcher;
    private readonly ILogger _logger;
    private readonly object _sync = new();

    private CancellationTokenSource? _activeCts;
    private IPcmStreamPlayer? _activePlayer;
    private float _lastVolume = 1f;
    private float _lastPan;
    private bool _disposed;

    public SpatialVoiceService(
        IAudioService? audioService,
        LonghouseGameplayHub? hub,
        ILogger logger,
        IGameThreadDispatcher? dispatcher = null)
    {
        _audioService = audioService;
        _hub = hub;
        _dispatcher = dispatcher;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsAvailable => _audioService is not null && !_disposed;

    public bool PlayWavForNpc(
        nint npcActorPtr,
        byte[] wavBytes,
        float fullVolumeRadius = 3f,
        float maxRadius = 25f,
        CancellationToken externalCt = default)
    {
        if (_disposed || _audioService is null || wavBytes is null || wavBytes.Length < 44)
        {
            return false;
        }

        if (!TryParseWavPcm16(wavBytes, out int sampleRate, out int channels, out int dataOffset, out int dataLength))
        {
            _logger.Warn($"[Cerebrum][SpatialVoice] Unsupported or corrupt WAV payload ({wavBytes.Length} bytes).");
            return false;
        }

        byte[] pcm = new byte[dataLength];
        Buffer.BlockCopy(wavBytes, dataOffset, pcm, 0, dataLength);
        return PlayPcmForNpc(npcActorPtr, pcm, sampleRate, channels, fullVolumeRadius, maxRadius, externalCt);
    }

    public bool PlayPcmForNpc(
        nint npcActorPtr,
        byte[] pcm16Bytes,
        int sampleRate = DefaultSampleRate,
        int channels = 1,
        float fullVolumeRadius = 3f,
        float maxRadius = 25f,
        CancellationToken externalCt = default)
    {
        if (_disposed || _audioService is null || pcm16Bytes is null || pcm16Bytes.Length < 2)
        {
            return false;
        }

        sampleRate = sampleRate > 0 ? sampleRate : DefaultSampleRate;
        bool upmixMonoToStereo = channels == 1;
        int inputChannels = channels is 1 or 2 ? channels : 1;
        int outputChannels = 2;

        CancellationTokenSource cts;
        IPcmStreamPlayer player;
        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            StopLocked();

            (float initialVol, float initialPan, float initialDist) = ComputeCurrentVolumePanDist(npcActorPtr, fullVolumeRadius, maxRadius);
            _logger.Info(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"[Cerebrum][SpatialVoice] Start npc=0x{npcActorPtr:X}: dist={initialDist:0.0}m, vol={initialVol:0.00}, pan={initialPan:0.00}, maxR={maxRadius:0}m"));
            try
            {
                player = _audioService.CreatePcmStream(sampleRate, outputChannels);
                player.Volume = upmixMonoToStereo ? 1f : initialVol;
                player.Pan = upmixMonoToStereo ? 0f : initialPan;
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][SpatialVoice] CreatePcmStream failed: {ex.Message}");
                return false;
            }

            cts = externalCt.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalCt)
                : new CancellationTokenSource();
            _activePlayer = player;
            _activeCts = cts;
        }

        _ = Task.Run(() => StreamLoopAsync(player, pcm16Bytes, npcActorPtr, sampleRate, inputChannels, upmixMonoToStereo, fullVolumeRadius, maxRadius, cts));
        return true;
    }

    public void Stop()
    {
        lock (_sync)
        {
            StopLocked();
        }
    }

    private async Task StreamLoopAsync(
        IPcmStreamPlayer player,
        byte[] pcm16Bytes,
        nint npcActorPtr,
        int sampleRate,
        int inputChannels,
        bool upmixMonoToStereo,
        float fullVolumeRadius,
        float maxRadius,
        CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        int bytesPerSecond = Math.Max(1, sampleRate * inputChannels * 2);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long nextSpatialRefreshMs = 0;
        (float vol, float pan) = ComputeCurrentVolumeAndPan(npcActorPtr, fullVolumeRadius, maxRadius);
        nextSpatialRefreshMs = clock.ElapsedMilliseconds + SpatialRefreshIntervalMs;
        int chunkIndex = 0;
        long totalBytesWritten = 0;
        try
        {
            int offset = 0;
            while (offset < pcm16Bytes.Length && !ct.IsCancellationRequested && !_disposed)
            {
                long elapsedMs = clock.ElapsedMilliseconds;
                if (chunkIndex >= PrebufferChunks && elapsedMs >= nextSpatialRefreshMs)
                {
                    (vol, pan) = ComputeCurrentVolumeAndPan(npcActorPtr, fullVolumeRadius, maxRadius);
                    nextSpatialRefreshMs = elapsedMs + SpatialRefreshIntervalMs;
                }

                int remaining = pcm16Bytes.Length - offset;
                int count = Math.Min(ChunkBytes, remaining) & ~1;
                if (count <= 0)
                {
                    break;
                }

                if (upmixMonoToStereo)
                {
                    player.Volume = 1f;
                    player.Pan = 0f;
                    byte[] stereo = WindowsAudioService.ScaleAndPanMonoToStereoPcm16(pcm16Bytes.AsSpan(offset, count), vol, pan);
                    player.WritePcmChunk(stereo);
                }
                else
                {
                    player.Volume = vol;
                    player.Pan = pan;
                    player.WritePcmChunk(pcm16Bytes.AsSpan(offset, count));
                }

                offset += count;
                totalBytesWritten += count;
                chunkIndex++;

                // Prebuffer first 2 chunks immediately; afterwards pace via wall-clock so waveOut never starves.
                if (chunkIndex > PrebufferChunks)
                {
                    long audioWrittenMs = (totalBytesWritten * 1000L) / bytesPerSecond;
                    long leadMs = audioWrittenMs - clock.ElapsedMilliseconds;
                    if (leadMs > MaxLeadTimeMs)
                    {
                        int sleepMs = (int)Math.Min(leadMs - MaxLeadTimeMs, 120);
                        if (sleepMs > 0)
                        {
                            await Task.Delay(sleepMs, ct).ConfigureAwait(false);
                        }
                    }
                }
            }

            // Wait for waveOut to finish draining all queued PCM before disposing the stream.
            if (!ct.IsCancellationRequested && !_disposed)
            {
                long totalAudioMs = (long)((pcm16Bytes.Length / (double)bytesPerSecond) * 1000.0);
                long remainingMs = totalAudioMs - clock.ElapsedMilliseconds;
                if (remainingMs > 0)
                {
                    int drainMs = (int)Math.Min(remainingMs + 250, 30_000);
                    await Task.Delay(drainMs, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation when interrupted or disposed.
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][SpatialVoice] Stream error: {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _activeCts = null;
                    _activePlayer = null;
                }
            }

            try
            {
                player.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }

            try
            {
                cts.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }
        }
    }

    private (float Volume, float Pan) ComputeCurrentVolumeAndPan(nint npcActorPtr, float fullVolumeRadius, float maxRadius)
    {
        var res = ComputeCurrentVolumePanDist(npcActorPtr, fullVolumeRadius, maxRadius);
        return (res.Volume, res.Pan);
    }

    private (float Volume, float Pan, float DistMeters) ComputeCurrentVolumePanDist(nint npcActorPtr, float fullVolumeRadius, float maxRadius)
    {
        if (npcActorPtr == 0 || _hub?.Player is null || _hub.Npc is null)
        {
            return (1f, 0f, 0f);
        }

        if (_dispatcher is null)
        {
            var res = ReadVolumeAndPanOnGameThread(npcActorPtr, fullVolumeRadius, maxRadius);
            _lastVolume = res.Volume;
            _lastPan = res.Pan;
            return res;
        }

        try
        {
            Task<(float Volume, float Pan, float DistMeters)> task = _dispatcher.InvokeAsync(
                () => ReadVolumeAndPanOnGameThread(npcActorPtr, fullVolumeRadius, maxRadius));
            if (task.Wait(250))
            {
                var res = task.Result;
                _lastVolume = res.Volume;
                _lastPan = res.Pan;
                return res;
            }
        }
        catch
        {
            // Return last cached spatial state on transient dispatcher failure.
        }

        return (_lastVolume, _lastPan, -1f);
    }

    private (float Volume, float Pan, float DistMeters) ReadVolumeAndPanOnGameThread(nint npcActorPtr, float fullVolumeRadius, float maxRadius)
    {
        if (npcActorPtr == 0 || _hub?.Player is null || _hub.Npc is null)
        {
            return (1f, 0f, 0f);
        }

        try
        {
            Longhouse.UE5.UObject? playerObj = _hub.Player.GetPlayerCharacter();
            GameVector3? playerLoc = playerObj is not null && playerObj.IsValid
                ? _hub.Npc.GetActorLocation(playerObj.Address)
                : null;
            GameVector3? npcLoc = _hub.Npc.GetActorLocation(npcActorPtr);
            if (!playerLoc.HasValue || !npcLoc.HasValue)
            {
                return (_lastVolume, _lastPan, -1f);
            }

            float distanceMeters = playerLoc.Value.DistanceMetersTo(npcLoc.Value);
            float volume = SpatialVoiceAttenuation.ComputeVolume(distanceMeters, fullVolumeRadius, maxRadius);
            if (distanceMeters >= maxRadius || volume <= 0.005f)
            {
                volume = 0f;
            }

            float playerYawDeg = TryReadPlayerYawDegrees();
            float pan = SpatialVoiceAttenuation.ComputeStereoPan(
                playerLoc.Value.X,
                playerLoc.Value.Y,
                playerYawDeg,
                npcLoc.Value.X,
                npcLoc.Value.Y);
            return (volume, pan, distanceMeters);
        }
        catch
        {
            return (_lastVolume, _lastPan, -1f);
        }
    }

    public static int EstimateWavDurationMs(byte[]? wavBytes)
    {
        if (wavBytes is null || wavBytes.Length < 44)
        {
            return 0;
        }

        if (!TryParseWavPcm16(wavBytes, out int sampleRate, out int channels, out _, out int dataLength))
        {
            return 0;
        }

        int bytesPerSec = Math.Max(1, sampleRate * Math.Max(1, channels) * 2);
        return (int)Math.Clamp((dataLength * 1000L) / bytesPerSec, 0, 60_000);
    }

    private float TryReadPlayerYawDegrees()
    {
        try
        {
            Longhouse.UE5.UObject? playerObj = _hub?.Player?.GetPlayerCharacter();
            if (playerObj is null || !playerObj.IsValid)
            {
                return 0f;
            }

            Longhouse.UE5.UFunction? fn = playerObj.GetClass()?.FindFunction("K2_GetActorRotation");
            if (fn is null || !fn.IsValid)
            {
                return 0f;
            }

            using var call = Longhouse.UE5.UFunctionCall.Create(playerObj, fn);
            if (!call.IsValid || !call.TryInvoke())
            {
                return 0f;
            }

            if (call.TryGetResult<UeRotator>(out var rot, "ReturnValue") && float.IsFinite(rot.Yaw))
            {
                return rot.Yaw;
            }
        }
        catch
        {
            // Default to center pan if yaw lookup is unavailable.
        }

        return 0f;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct UeRotator
    {
        public float Pitch;
        public float Yaw;
        public float Roll;
    }

    private void StopLocked()
    {
        if (_activeCts is not null)
        {
            try
            {
                _activeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            _activeCts = null;
        }

        if (_activePlayer is not null)
        {
            try
            {
                _activePlayer.Stop();
            }
            catch
            {
                // Ignore stop errors.
            }

            _activePlayer = null;
        }
    }

    public static bool TryParseWavPcm16(
        byte[] wavBytes,
        out int sampleRate,
        out int channels,
        out int dataOffset,
        out int dataLength)
    {
        sampleRate = DefaultSampleRate;
        channels = 1;
        dataOffset = 0;
        dataLength = 0;

        if (wavBytes is null || wavBytes.Length < 44)
        {
            return false;
        }

        ReadOnlySpan<byte> span = wavBytes;
        if (span[0] != (byte)'R' || span[1] != (byte)'I' || span[2] != (byte)'F' || span[3] != (byte)'F' ||
            span[8] != (byte)'W' || span[9] != (byte)'A' || span[10] != (byte)'V' || span[11] != (byte)'E')
        {
            return false;
        }

        int bitsPerSample = 16;
        bool hasFmt = false;
        long pos = 12;

        while (pos + 8 <= span.Length)
        {
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice((int)pos + 4, 4));
            if (chunkSize == 0)
            {
                break;
            }

            bool isFmt = span[(int)pos] == 'f' && span[(int)pos + 1] == 'm' && span[(int)pos + 2] == 't' && span[(int)pos + 3] == ' ';
            bool isData = span[(int)pos] == 'd' && span[(int)pos + 1] == 'a' && span[(int)pos + 2] == 't' && span[(int)pos + 3] == 'a';

            long bodyStart = pos + 8L;
            long nextPos = bodyStart + chunkSize + (chunkSize & 1L);
            if (nextPos < bodyStart || bodyStart > span.Length)
            {
                break;
            }

            if (isFmt && chunkSize >= 16 && bodyStart + 16 <= span.Length)
            {
                channels = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice((int)bodyStart + 2, 2));
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice((int)bodyStart + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice((int)bodyStart + 14, 2));
                hasFmt = true;
            }
            else if (isData)
            {
                dataOffset = (int)bodyStart;
                dataLength = (int)Math.Min(chunkSize, (long)(span.Length - dataOffset));
                if (hasFmt && bitsPerSample != 16)
                {
                    return false;
                }

                return dataLength >= 2;
            }

            if (nextPos <= pos || nextPos > span.Length)
            {
                break;
            }

            pos = nextPos;
        }

        return false;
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
}
