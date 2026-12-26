using System.Runtime.InteropServices;

namespace LiquidNook.Modules.Neon;

/// <summary>
/// Ported from FocusLED/music_visualizer.py (AudioSpectrumReader):
/// - Pure native Win32 WASAPI Loopback capture on the default system audio output (zero microphone usage, zero NuGet deps).
/// - 1024-sample Hanning-windowed Radix-2 FFT split into 20 logarithmic frequency bands (45 Hz .. 13500 Hz)
///   with FocusLED's frequency weights (0.75 .. 1.55) and adaptive auto-gain (_runningPeak).
/// - Perceptual non-linear compression (pow 0.78), silence gate (rms &lt; 1e-4), and auto-reconnect on audio device change.
/// - Created ONLY when MusicReactive mode is active and disposed immediately when switched away or disabled.
/// </summary>
internal sealed class WasapiLoopbackAnalyzer : IDisposable
{
    private const int FftSize = 1024;
    private const int NumBars = 20;

    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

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

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, ref Guid AudioSessionGuid);
        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);
        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig]
        int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig]
        int Start();
        [PreserveSig]
        int Stop();
        [PreserveSig]
        int Reset();
        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);
        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig]
        int ReleaseBuffer(uint NumFramesRead);
        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    private readonly float[] _hanningWindow = new float[FftSize];
    private readonly float[] _freqWeights = new float[NumBars];

    private volatile bool _stopRequested;
    private Thread? _worker;

    private readonly object _levelsLock = new();
    private readonly float[] _publishedLevels = new float[NumBars];

    // Thread-safe outputs (0.0 .. 1.0)
    private double _overallEnergy;
    private double _bassEnergy;
    private double _midTrebleEnergy;
    private long _lastAudioTickMs;

    public const int BandCount = NumBars;
    public double OverallEnergy => Volatile.Read(ref _overallEnergy);
    public double BassEnergy => Volatile.Read(ref _bassEnergy);
    public double MidTrebleEnergy => Volatile.Read(ref _midTrebleEnergy);
    public long LastAudioTickMs => Volatile.Read(ref _lastAudioTickMs);

    public void CopyBandLevels(float[] destination)
    {
        int count = Math.Min(NumBars, destination.Length);
        lock (_levelsLock)
        {
            Array.Copy(_publishedLevels, 0, destination, 0, count);
        }
    }

    public WasapiLoopbackAnalyzer()
    {
        // Exact np.hanning(1024) window & np.linspace(0.75, 1.55, 20) frequency weights from music_visualizer.py
        for (int i = 0; i < FftSize; i++)
        {
            _hanningWindow[i] = 0.5f - 0.5f * MathF.Cos(2f * MathF.PI * i / (FftSize - 1));
        }

        for (int i = 0; i < NumBars; i++)
        {
            _freqWeights[i] = 0.75f + (1.55f - 0.75f) * i / (NumBars - 1);
        }
    }

    public void Start()
    {
        if (_worker is not null) return;
        _stopRequested = false;
        _worker = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "LiquidNook_NeonWasapiLoopback"
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    public void Dispose()
    {
        _stopRequested = true;
        if (_worker is not null)
        {
            _worker.Join(400);
            _worker = null;
        }
        Volatile.Write(ref _overallEnergy, 0.0);
        Volatile.Write(ref _bassEnergy, 0.0);
        Volatile.Write(ref _midTrebleEnergy, 0.0);
        lock (_levelsLock)
        {
            Array.Clear(_publishedLevels, 0, _publishedLevels.Length);
        }
    }

    private static (int Lo, int Hi)[] BuildBandEdges(int nFft, int sampleRate)
    {
        // Exact port of AudioSpectrumReader._build_band_edges (45 Hz .. min(13500 Hz, sampleRate * 0.45))
        int halfBins = nFft / 2 + 1;
        double binHz = (double)sampleRate / nFft;
        double fMin = 45.0;
        double fMax = Math.Min(13500.0, sampleRate * 0.45);
        double logRatio = Math.Log(fMax / fMin);

        var bins = new (int Lo, int Hi)[NumBars];
        for (int i = 0; i < NumBars; i++)
        {
            double hzLo = fMin * Math.Exp(logRatio * i / NumBars);
            double hzHi = fMin * Math.Exp(logRatio * (i + 1) / NumBars);

            int lo = Math.Clamp((int)Math.Floor(hzLo / binHz), 1, halfBins - 2);
            int hi = Math.Clamp((int)Math.Ceiling(hzHi / binHz), lo + 1, halfBins - 1);
            bins[i] = (lo, hi);
        }
        return bins;
    }

    private void CaptureLoop()
    {
        var ring = new float[FftSize];
        int ringPos = 0;
        int ringFilled = 0;

        var fftRe = new float[FftSize];
        var fftIm = new float[FftSize];
        var rawBars = new float[NumBars];
        var levels = new float[NumBars];

        // Exact auto-gain state from AudioSpectrumReader._running_peak
        double runningPeak = 0.08;

        while (!_stopRequested)
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            IntPtr mixFormatPtr = IntPtr.Zero;

            try
            {
                Type? enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumType is null) return;

                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
                // eRender (0), eConsole (0) -> default Windows playback device (loopback, never microphone)
                int hr = enumerator.GetDefaultAudioEndpoint(0, 0, out device);
                if (hr != 0 || device is null)
                {
                    DecayTowardsSilence(levels);
                    Thread.Sleep(500);
                    continue;
                }

                Guid iidClient = IID_IAudioClient;
                hr = device.Activate(ref iidClient, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object clientObj);
                if (hr != 0 || clientObj is not IAudioClient ac)
                {
                    DecayTowardsSilence(levels);
                    Thread.Sleep(500);
                    continue;
                }
                audioClient = ac;

                hr = audioClient.GetMixFormat(out mixFormatPtr);
                if (hr != 0 || mixFormatPtr == IntPtr.Zero)
                {
                    Thread.Sleep(500);
                    continue;
                }

                var wf = Marshal.PtrToStructure<WAVEFORMATEX>(mixFormatPtr);
                bool isFloat = IsFloatFormat(mixFormatPtr, wf);
                int channels = Math.Max(1, (int)wf.nChannels);
                int sampleRate = Math.Max(8000, (int)wf.nSamplesPerSec);
                var bandBins = BuildBandEdges(FftSize, sampleRate);

                Guid emptySession = Guid.Empty;
                hr = audioClient.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, 1_000_000, 0, mixFormatPtr, ref emptySession);
                if (hr != 0)
                {
                    Thread.Sleep(500);
                    continue;
                }

                Guid iidCap = IID_IAudioCaptureClient;
                hr = audioClient.GetService(ref iidCap, out object capObj);
                if (hr != 0 || capObj is not IAudioCaptureClient cc)
                {
                    Thread.Sleep(500);
                    continue;
                }
                captureClient = cc;

                hr = audioClient.Start();
                if (hr != 0)
                {
                    Thread.Sleep(500);
                    continue;
                }

                while (!_stopRequested)
                {
                    hr = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hr == AUDCLNT_E_DEVICE_INVALIDATED || hr != 0)
                        break;

                    bool receivedNonSilent = false;

                    while (packetFrames > 0 && !_stopRequested)
                    {
                        hr = captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
                        if (hr != 0) break;

                        try
                        {
                            if (numFrames > 0 && (flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0 && dataPtr != IntPtr.Zero)
                            {
                                receivedNonSilent = true;
                                AppendMonoSamples(dataPtr, (int)numFrames, channels, wf.wBitsPerSample, isFloat, ring, ref ringPos, ref ringFilled);
                            }
                        }
                        finally
                        {
                            _ = captureClient.ReleaseBuffer(numFrames);
                        }

                        hr = captureClient.GetNextPacketSize(out packetFrames);
                        if (hr != 0) break;
                    }

                    if (receivedNonSilent && ringFilled >= FftSize)
                    {
                        // Extract ordered 1024-sample frame & compute RMS silence gate
                        double sumSq = 0.0;
                        for (int i = 0; i < FftSize; i++)
                        {
                            float s = ring[(ringPos + i) & (FftSize - 1)];
                            sumSq += s * s;
                            fftRe[i] = s * _hanningWindow[i];
                            fftIm[i] = 0f;
                        }

                        double rms = Math.Sqrt(sumSq / FftSize);
                        if (rms < 1e-4)
                        {
                            DecayTowardsSilence(levels);
                        }
                        else
                        {
                            Volatile.Write(ref _lastAudioTickMs, Environment.TickCount64);
                            ComputeRadix2Fft(fftRe, fftIm);

                            float frameMax = 0f;
                            for (int b = 0; b < NumBars; b++)
                            {
                                var (lo, hi) = bandBins[b];
                                float sumMag = 0f;
                                for (int k = lo; k < hi; k++)
                                {
                                    float re = fftRe[k];
                                    float im = fftIm[k];
                                    sumMag += MathF.Sqrt(re * re + im * im);
                                }
                                float avg = (sumMag / Math.Max(1, hi - lo)) * _freqWeights[b];
                                rawBars[b] = avg;
                                if (avg > frameMax) frameMax = avg;
                            }

                            // Exact FocusLED adaptive auto-gain (music_visualizer.py lines 136-143)
                            if (frameMax > runningPeak)
                            {
                                runningPeak = runningPeak * 0.75 + frameMax * 0.25;
                            }
                            else
                            {
                                runningPeak = Math.Max(0.05, runningPeak * 0.992);
                            }

                            double invPeak = 1.0 / Math.Max(runningPeak, 1e-5);
                            for (int b = 0; b < NumBars; b++)
                            {
                                double norm = Math.Clamp(rawBars[b] * invPeak, 0.0, 1.0);
                                levels[b] = (float)Math.Pow(norm, 0.78);
                            }

                            PublishBandSummary(levels);
                        }
                    }
                    else
                    {
                        DecayTowardsSilence(levels);
                    }

                    Thread.Sleep(18);
                }
            }
            catch
            {
                DecayTowardsSilence(levels);
                if (!_stopRequested) Thread.Sleep(1200); // Device changed -> reconnect cleanly like music_visualizer.py
            }
            finally
            {
                try { audioClient?.Stop(); } catch { }
                if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
                if (captureClient is not null) Marshal.FinalReleaseComObject(captureClient);
                if (audioClient is not null) Marshal.FinalReleaseComObject(audioClient);
                if (device is not null) Marshal.FinalReleaseComObject(device);
                if (enumerator is not null) Marshal.FinalReleaseComObject(enumerator);
            }
        }
    }

    private void PublishBandSummary(float[] levels)
    {
        lock (_levelsLock)
        {
            Array.Copy(levels, 0, _publishedLevels, 0, NumBars);
        }

        // Bass: bands 0..4 (~45 Hz .. 240 Hz), Mid/Treble: bands 5..19
        double bassSum = 0.0;
        for (int i = 0; i < 5; i++) bassSum += levels[i];
        double bass = bassSum / 5.0;

        double midTrebleSum = 0.0;
        for (int i = 5; i < NumBars; i++) midTrebleSum += levels[i];
        double midTreble = midTrebleSum / (NumBars - 5);

        double overall = bass * 0.55 + midTreble * 0.45;

        Volatile.Write(ref _bassEnergy, Math.Clamp(bass, 0.0, 1.0));
        Volatile.Write(ref _midTrebleEnergy, Math.Clamp(midTreble, 0.0, 1.0));
        Volatile.Write(ref _overallEnergy, Math.Clamp(overall, 0.0, 1.0));
    }

    private void DecayTowardsSilence(float[] levels)
    {
        bool anyNonZero = false;
        for (int i = 0; i < NumBars; i++)
        {
            levels[i] *= 0.80f; // Exact silence decay factor from music_visualizer.py line 125
            if (levels[i] < 0.002f) levels[i] = 0f;
            else anyNonZero = true;
        }

        if (anyNonZero)
        {
            PublishBandSummary(levels);
        }
        else
        {
            lock (_levelsLock)
            {
                Array.Clear(_publishedLevels, 0, _publishedLevels.Length);
            }
            Volatile.Write(ref _bassEnergy, 0.0);
            Volatile.Write(ref _midTrebleEnergy, 0.0);
            Volatile.Write(ref _overallEnergy, 0.0);
        }
    }

    private static bool IsFloatFormat(IntPtr formatPtr, WAVEFORMATEX wf)
    {
        if (wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT) return true;
        if (wf.wFormatTag == WAVE_FORMAT_PCM) return false;
        if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
        {
            byte[] guidBytes = new byte[16];
            Marshal.Copy(IntPtr.Add(formatPtr, 24), guidBytes, 0, 16);
            return new Guid(guidBytes) == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
        }
        return wf.wBitsPerSample == 32;
    }

    private static void AppendMonoSamples(
        IntPtr dataPtr,
        int numFrames,
        int channels,
        ushort bitsPerSample,
        bool isFloat,
        float[] ring,
        ref int ringPos,
        ref int ringFilled)
    {
        const int mask = FftSize - 1;
        if (isFloat && bitsPerSample == 32)
        {
            int frameBytes = channels * 4;
            for (int f = 0; f < numFrames; f++)
            {
                IntPtr fp = IntPtr.Add(dataPtr, f * frameBytes);
                float mono = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(fp));
                if (channels >= 2)
                {
                    float r = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(IntPtr.Add(fp, 4)));
                    mono = (mono + r) * 0.5f;
                }
                ring[ringPos] = mono;
                ringPos = (ringPos + 1) & mask;
            }
            ringFilled = Math.Min(FftSize, ringFilled + numFrames);
        }
        else if (bitsPerSample == 16)
        {
            int frameBytes = channels * 2;
            const float inv16 = 1f / 32768f;
            for (int f = 0; f < numFrames; f++)
            {
                IntPtr fp = IntPtr.Add(dataPtr, f * frameBytes);
                float mono = Marshal.ReadInt16(fp) * inv16;
                if (channels >= 2)
                {
                    float r = Marshal.ReadInt16(IntPtr.Add(fp, 2)) * inv16;
                    mono = (mono + r) * 0.5f;
                }
                ring[ringPos] = mono;
                ringPos = (ringPos + 1) & mask;
            }
            ringFilled = Math.Min(FftSize, ringFilled + numFrames);
        }
    }

    /// <summary>
    /// In-place iterative Cooley-Tukey Radix-2 FFT (zero heap allocations).
    /// </summary>
    private static void ComputeRadix2Fft(float[] re, float[] im)
    {
        int n = re.Length;

        // Bit-reversal permutation
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;

            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        // Butterfly stages
        for (int len = 2; len <= n; len <<= 1)
        {
            float ang = -2f * MathF.PI / len;
            float wLenRe = MathF.Cos(ang);
            float wLenIm = MathF.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                float wRe = 1f;
                float wIm = 0f;
                for (int k = 0; k < half; k++)
                {
                    int idx0 = i + k;
                    int idx1 = idx0 + half;

                    float uRe = re[idx0];
                    float uIm = im[idx0];
                    float vRe = re[idx1] * wRe - im[idx1] * wIm;
                    float vIm = re[idx1] * wIm + im[idx1] * wRe;

                    re[idx0] = uRe + vRe;
                    im[idx0] = uIm + vIm;
                    re[idx1] = uRe - vRe;
                    im[idx1] = uIm - vIm;

                    float nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
    }
}
