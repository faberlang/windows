using System.Runtime.InteropServices;

namespace Faber.Windows;

/// <summary>
/// Dependency-free Win32 <c>winmm.dll</c> (<c>waveIn*</c>) 16 kHz mono 16-bit PCM microphone capture
/// with live RMS level metering (Windows counterpart to Apple's <c>AVAudioEngine</c> dictation capture).
/// </summary>
public sealed class FaberWindowsAudioIn : IDisposable
{
    private const int SampleRate = 16_000;
    private const ushort Channels = 1;
    private const ushort BitsPerSample = 16;
    private const int BufferCount = 4;
    private const int BufferMillis = 50; // 800 samples = 1600 bytes per chunk
    private const int BufferBytes = (SampleRate * Channels * (BitsPerSample / 8) * BufferMillis) / 1000;

    private const uint CallbackFunction = 0x00030000;
    private const uint WimData = 0x3C0;
    private const uint WaveMapper = 0xFFFFFFFF;
    private const ushort WaveFormatPcm = 1;

    private readonly object _gate = new();
    private readonly List<short> _capturedSamples = [];
    private readonly WaveInProc _callback; // pinned delegate instance
    private IntPtr _waveInHandle;
    private GCHandle[]? _bufferPins;
    private GCHandle[]? _headerPins;
    private byte[][]? _buffers;
    private WAVEHDR[]? _headers;
    private volatile bool _recording;
    private double _latestRms;

    public event Action<double>? LevelChanged;

    public bool IsRecording => _recording;
    public double LatestRms => Volatile.Read(ref _latestRms);

    public FaberWindowsAudioIn()
    {
        _callback = OnWaveInMessage;
    }

    /// <summary>Start recording 16 kHz mono PCM16 audio from the default Windows microphone.</summary>
    public string? Start()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "Windows waveIn capture requires Windows.";
        }
        lock (_gate)
        {
            if (_recording) return null;
            _capturedSamples.Clear();
            Volatile.Write(ref _latestRms, 0.0);

            var format = new WAVEFORMATEX
            {
                wFormatTag = WaveFormatPcm,
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = (ushort)(Channels * (BitsPerSample / 8)),
                nAvgBytesPerSec = SampleRate * Channels * (BitsPerSample / 8),
                cbSize = 0,
            };

            var openRc = waveInOpen(out _waveInHandle, WaveMapper, ref format, _callback, IntPtr.Zero, CallbackFunction);
            if (openRc != 0)
            {
                return $"waveInOpen failed with MMRESULT {openRc} (check microphone availability/permissions).";
            }

            _buffers = new byte[BufferCount][];
            _headers = new WAVEHDR[BufferCount];
            _bufferPins = new GCHandle[BufferCount];
            _headerPins = new GCHandle[BufferCount];

            for (var i = 0; i < BufferCount; i++)
            {
                _buffers[i] = new byte[BufferBytes];
                _bufferPins[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);
                _headers[i] = new WAVEHDR
                {
                    lpData = _bufferPins[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)BufferBytes,
                    dwUser = (IntPtr)i,
                };
                _headerPins[i] = GCHandle.Alloc(_headers[i], GCHandleType.Pinned);
                var hdrPtr = _headerPins[i].AddrOfPinnedObject();
                waveInPrepareHeader(_waveInHandle, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>());
                waveInAddBuffer(_waveInHandle, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>());
            }

            _recording = true;
            var startRc = waveInStart(_waveInHandle);
            if (startRc != 0)
            {
                StopAndCleanupLocked();
                return $"waveInStart failed with MMRESULT {startRc}.";
            }
            return null;
        }
    }

    /// <summary>Stop recording and return the captured 16 kHz mono PCM16 samples.</summary>
    public short[] Stop()
    {
        lock (_gate)
        {
            StopAndCleanupLocked();
            var samples = _capturedSamples.ToArray();
            _capturedSamples.Clear();
            return samples;
        }
    }

    /// <summary>Cancel recording and discard captured samples.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            StopAndCleanupLocked();
            _capturedSamples.Clear();
        }
    }

    private void OnWaveInMessage(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
    {
        if (uMsg != WimData || !_recording) return;
        var hdr = Marshal.PtrToStructure<WAVEHDR>(dwParam1);
        var recorded = (int)hdr.dwBytesRecorded;
        if (recorded >= 2)
        {
            var sampleCount = recorded / 2;
            var chunk = new short[sampleCount];
            Marshal.Copy(hdr.lpData, chunk, 0, sampleCount);

            double sumSq = 0;
            for (var i = 0; i < sampleCount; i++)
            {
                var norm = chunk[i] / 32768.0;
                sumSq += norm * norm;
            }
            var rms = Math.Sqrt(sumSq / sampleCount);
            Volatile.Write(ref _latestRms, rms);
            LevelChanged?.Invoke(rms);

            lock (_gate)
            {
                if (_recording)
                {
                    _capturedSamples.AddRange(chunk);
                    waveInAddBuffer(hwi, dwParam1, (uint)Marshal.SizeOf<WAVEHDR>());
                }
            }
        }
    }

    private void StopAndCleanupLocked()
    {
        _recording = false;
        Volatile.Write(ref _latestRms, 0.0);
        if (_waveInHandle != IntPtr.Zero)
        {
            waveInStop(_waveInHandle);
            waveInReset(_waveInHandle);
            if (_headerPins is not null)
            {
                for (var i = 0; i < _headerPins.Length; i++)
                {
                    if (_headerPins[i].IsAllocated)
                    {
                        waveInUnprepareHeader(_waveInHandle, _headerPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                        _headerPins[i].Free();
                    }
                }
            }
            if (_bufferPins is not null)
            {
                for (var i = 0; i < _bufferPins.Length; i++)
                {
                    if (_bufferPins[i].IsAllocated) _bufferPins[i].Free();
                }
            }
            waveInClose(_waveInHandle);
            _waveInHandle = IntPtr.Zero;
        }
        _headerPins = null;
        _bufferPins = null;
        _headers = null;
        _buffers = null;
    }

    public void Dispose()
    {
        Cancel();
    }

    private delegate void WaveInProc(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(out IntPtr phwi, uint uDeviceID, ref WAVEFORMATEX pwfx, WaveInProc dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInStop(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(IntPtr hwi);
}
