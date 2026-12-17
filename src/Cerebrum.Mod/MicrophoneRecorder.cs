using System.Runtime.InteropServices;
using System.Text;
using Longhouse.Core;

namespace Cerebrum.Mod;

/// <summary>
/// Zero-dependency Windows microphone recorder capturing 16 kHz / 16-bit / mono PCM via <c>winmm.dll</c>
/// and producing standard RIFF/WAVE byte arrays for local Whisper STT.
/// Never holds locks across WinMM stop/reset/unprepare/close calls to avoid deadlocks with audio callbacks.
/// </summary>
public sealed class MicrophoneRecorder : IDisposable
{
    private const int SampleRate = 16000;
    private const short BitsPerSample = 16;
    private const short Channels = 1;
    private const short BlockAlign = Channels * (BitsPerSample / 8);
    private const int AvgBytesPerSec = SampleRate * BlockAlign;

    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint CallbackFunction = 0x00030000;
    private const uint WimData = 0x000003C0;
    private const int BufferCount = 4;
    private const int BufferSizeBytes = 6400; // 200ms at 16kHz 16-bit mono
    private const int MaxRecordingBytes = AvgBytesPerSec * 60; // 60s safety cap
    private const int CallbackDrainTimeoutMs = 1000;

    private delegate void WaveInProcDelegate(
        nint hwi,
        uint uMsg,
        nuint dwInstance,
        nint dwParam1,
        nint dwParam2);

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveInCapsW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;

        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nuint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nuint reserved;
    }

    private sealed class PinnedAudioBuffer
    {
        public byte[] Data { get; }
        public GCHandle DataHandle { get; private set; }
        public nint HeaderPtr { get; private set; }

        public PinnedAudioBuffer(int size)
        {
            Data = new byte[size];
            DataHandle = GCHandle.Alloc(Data, GCHandleType.Pinned);
            HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHdr>());

            var hdr = new WaveHdr
            {
                lpData = DataHandle.AddrOfPinnedObject(),
                dwBufferLength = (uint)size
            };
            Marshal.StructureToPtr(hdr, HeaderPtr, fDeleteOld: false);
        }

        public void Free()
        {
            if (HeaderPtr != 0)
            {
                Marshal.FreeHGlobal(HeaderPtr);
                HeaderPtr = 0;
            }

            if (DataHandle.IsAllocated)
            {
                DataHandle.Free();
            }
        }
    }

    private readonly ILogger _logger;
    private readonly object _sync = new();
    private readonly MemoryStream _pcmBuffer = new();
    private readonly List<PinnedAudioBuffer> _buffers = new(BufferCount);
    private readonly ManualResetEventSlim _noActiveCallbacks = new(initialState: true);

    private WaveInProcDelegate? _waveInCallback;
    private nint _hWaveIn;
    private int _activeCallbacks;
    private volatile bool _isRecording;
    private volatile bool _disposed;

    public bool IsRecording => _isRecording;

    public MicrophoneRecorder(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Enumerates Windows audio input devices for MCM dropdown selection.
    /// Index 0 is always the default Windows mapper (corresponding to deviceIndex = -1).
    /// </summary>
    public static IReadOnlyList<string> EnumerateInputDevices(string defaultLabel = "Default (Windows)")
    {
        var devices = new List<string> { defaultLabel };
        if (!OperatingSystem.IsWindows())
        {
            return devices;
        }

        try
        {
            uint count = waveInGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf<WaveInCapsW>();
            for (uint i = 0; i < count; i++)
            {
                if (waveInGetDevCapsW(i, out WaveInCapsW caps, capsSize) == 0 &&
                    !string.IsNullOrWhiteSpace(caps.szPname))
                {
                    devices.Add(caps.szPname.Trim());
                }
                else
                {
                    devices.Add($"Microphone #{i + 1}");
                }
            }
        }
        catch
        {
            // Return at least the default Windows option.
        }

        return devices;
    }

    public bool StartRecording(int deviceIndex = -1)
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            return false;
        }

        nint failedHandle = 0;
        PinnedAudioBuffer[]? failedBuffers = null;

        lock (_sync)
        {
            if (_isRecording || _disposed || _hWaveIn != 0)
            {
                return false;
            }

            try
            {
                _pcmBuffer.SetLength(0);
                _waveInCallback = OnWaveInMessage;

                var format = new WaveFormatEx
                {
                    wFormatTag = 1, // WAVE_FORMAT_PCM
                    nChannels = (ushort)Channels,
                    nSamplesPerSec = (uint)SampleRate,
                    nAvgBytesPerSec = (uint)AvgBytesPerSec,
                    nBlockAlign = (ushort)BlockAlign,
                    wBitsPerSample = (ushort)BitsPerSample,
                    cbSize = 0
                };

                uint deviceId = deviceIndex < 0 ? WaveMapper : (uint)deviceIndex;
                int openRes = waveInOpen(out _hWaveIn, deviceId, ref format, _waveInCallback, 0, CallbackFunction);
                if (openRes != 0 || _hWaveIn == 0)
                {
                    _logger.Warn($"[Cerebrum][STT] waveInOpen(device={deviceIndex}) failed with code {openRes} (no microphone or device busy).");
                    _hWaveIn = 0;
                    _waveInCallback = null;
                    return false;
                }

                int hdrSize = Marshal.SizeOf<WaveHdr>();
                for (int i = 0; i < BufferCount; i++)
                {
                    var buf = new PinnedAudioBuffer(BufferSizeBytes);
                    _buffers.Add(buf);

                    int prepRes = waveInPrepareHeader(_hWaveIn, buf.HeaderPtr, hdrSize);
                    if (prepRes != 0)
                    {
                        _logger.Warn($"[Cerebrum][STT] waveInPrepareHeader failed with code {prepRes}.");
                        failedHandle = _hWaveIn;
                        failedBuffers = _buffers.ToArray();
                        _hWaveIn = 0;
                        _buffers.Clear();
                        _waveInCallback = null;
                        break;
                    }

                    int addRes = waveInAddBuffer(_hWaveIn, buf.HeaderPtr, hdrSize);
                    if (addRes != 0)
                    {
                        _logger.Warn($"[Cerebrum][STT] waveInAddBuffer failed with code {addRes}.");
                        failedHandle = _hWaveIn;
                        failedBuffers = _buffers.ToArray();
                        _hWaveIn = 0;
                        _buffers.Clear();
                        _waveInCallback = null;
                        break;
                    }
                }

                if (failedHandle == 0)
                {
                    _isRecording = true;
                    int startRes = waveInStart(_hWaveIn);
                    if (startRes != 0)
                    {
                        _logger.Warn($"[Cerebrum][STT] waveInStart failed with code {startRes}.");
                        _isRecording = false;
                        failedHandle = _hWaveIn;
                        failedBuffers = _buffers.ToArray();
                        _hWaveIn = 0;
                        _buffers.Clear();
                        _waveInCallback = null;
                    }
                    else
                    {
                        _logger.Info($"[Cerebrum][STT] Microphone recording started (device={deviceIndex}, 16kHz 16-bit mono PCM).");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][STT] StartRecording failed: {ex.Message}");
                _isRecording = false;
                failedHandle = _hWaveIn;
                failedBuffers = _buffers.ToArray();
                _hWaveIn = 0;
                _buffers.Clear();
                _waveInCallback = null;
            }
        }

        if (failedHandle != 0 || failedBuffers != null)
        {
            TeardownAudioDeviceOutsideLock(failedHandle, failedBuffers ?? Array.Empty<PinnedAudioBuffer>(), keepCallbackDelegate: null);
        }

        return false;
    }

    public byte[]? StopAndBuildWav()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        nint hWaveIn;
        PinnedAudioBuffer[] buffers;
        WaveInProcDelegate? callbackRef;

        lock (_sync)
        {
            if (!_isRecording && _hWaveIn == 0)
            {
                return null;
            }

            _isRecording = false;
            hWaveIn = _hWaveIn;
            buffers = _buffers.ToArray();
            callbackRef = _waveInCallback;
            _hWaveIn = 0;
            _buffers.Clear();
        }

        // Release _sync BEFORE stopping/resetting/closing WinMM to prevent deadlocks with OnWaveInMessage.
        TeardownAudioDeviceOutsideLock(hWaveIn, buffers, callbackRef);

        byte[] pcmBytes;
        lock (_sync)
        {
            _waveInCallback = null;
            pcmBytes = _pcmBuffer.ToArray();
            _pcmBuffer.SetLength(0);
        }

        if (pcmBytes.Length == 0)
        {
            _logger.Info("[Cerebrum][STT] Recording stopped with 0 PCM bytes.");
            return null;
        }

        byte[] wav = BuildWavFile(pcmBytes);
        _logger.Info($"[Cerebrum][STT] Recording stopped: {pcmBytes.Length} PCM bytes -> {wav.Length} WAV bytes.");
        return wav;
    }

    private void OnWaveInMessage(nint hwi, uint uMsg, nuint dwInstance, nint dwParam1, nint dwParam2)
    {
        if (_disposed || uMsg != WimData || dwParam1 == 0)
        {
            return;
        }

        try
        {
            if (Interlocked.Increment(ref _activeCallbacks) == 1)
            {
                try
                {
                    _noActiveCallbacks.Reset();
                }
                catch (ObjectDisposedException)
                {
                    // Recorder is already disposing.
                }
            }

            WaveHdr hdr = Marshal.PtrToStructure<WaveHdr>(dwParam1);
            int recorded = (int)hdr.dwBytesRecorded;

            if (recorded > 0 && hdr.lpData != 0)
            {
                byte[] chunk = new byte[recorded];
                Marshal.Copy(hdr.lpData, chunk, 0, recorded);

                lock (_sync)
                {
                    if (_isRecording && _pcmBuffer.Length + recorded <= MaxRecordingBytes)
                    {
                        _pcmBuffer.Write(chunk, 0, recorded);
                    }
                }
            }

            if (_isRecording && !_disposed && hwi != 0)
            {
                _ = waveInAddBuffer(hwi, dwParam1, Marshal.SizeOf<WaveHdr>());
            }
        }
        catch
        {
            // Never throw inside a WinMM audio callback thread.
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeCallbacks) == 0)
            {
                try
                {
                    _noActiveCallbacks.Set();
                }
                catch (ObjectDisposedException)
                {
                    // Recorder is already disposing.
                }
            }
        }
    }

    private void TeardownAudioDeviceOutsideLock(nint hWaveIn, PinnedAudioBuffer[] buffers, WaveInProcDelegate? keepCallbackDelegate)
    {
        if (hWaveIn != 0)
        {
            try
            {
                _ = waveInStop(hWaveIn);
                _ = waveInReset(hWaveIn);
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][STT] Error stopping waveIn: {ex.Message}");
            }

            // Wait for any in-flight OnWaveInMessage callback to finish before unpreparing/freeing buffers.
            _noActiveCallbacks.Wait(CallbackDrainTimeoutMs);

            int hdrSize = Marshal.SizeOf<WaveHdr>();
            foreach (PinnedAudioBuffer buf in buffers)
            {
                try
                {
                    _ = waveInUnprepareHeader(hWaveIn, buf.HeaderPtr, hdrSize);
                }
                catch
                {
                    // Ignore unprepare errors.
                }
            }

            try
            {
                _ = waveInClose(hWaveIn);
            }
            catch
            {
                // Ignore close errors.
            }
        }

        foreach (PinnedAudioBuffer buf in buffers)
        {
            try
            {
                buf.Free();
            }
            catch
            {
                // Ignore free errors.
            }
        }

        GC.KeepAlive(keepCallbackDelegate);
    }

    internal static byte[] BuildWavFile(byte[] pcmData)
    {
        using var ms = new MemoryStream(44 + pcmData.Length);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + pcmData.Length);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // AudioFormat = PCM
        bw.Write(Channels);
        bw.Write(SampleRate);
        bw.Write(AvgBytesPerSec);
        bw.Write(BlockAlign);
        bw.Write(BitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(pcmData.Length);
        bw.Write(pcmData);

        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _isRecording = false;

        nint hWaveIn;
        PinnedAudioBuffer[] buffers;
        WaveInProcDelegate? callbackRef;

        lock (_sync)
        {
            hWaveIn = _hWaveIn;
            buffers = _buffers.ToArray();
            callbackRef = _waveInCallback;
            _hWaveIn = 0;
            _buffers.Clear();
        }

        TeardownAudioDeviceOutsideLock(hWaveIn, buffers, callbackRef);

        lock (_sync)
        {
            _waveInCallback = null;
            _pcmBuffer.Dispose();
        }

        _noActiveCallbacks.Dispose();
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveInGetDevCapsW(nuint uDeviceID, out WaveInCapsW pwic, uint cbwic);

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(
        out nint phwi,
        uint uDeviceID,
        ref WaveFormatEx pwfx,
        WaveInProcDelegate dwCallback,
        nuint dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(nint hwi, nint pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(nint hwi, nint pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(nint hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInStop(nint hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(nint hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(nint hwi, nint pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(nint hwi);
}
