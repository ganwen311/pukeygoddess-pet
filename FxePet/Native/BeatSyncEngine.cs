using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FxePet.Native;

public readonly record struct BeatSnapshot(
    bool IsAudioActive,
    bool IsBeatLocked,
    double RawBpm,
    double EffectiveBpm,
    double Confidence,
    double TotalBeats,
    double BeatPhase);

/// <summary>
/// Zero-dependency real-time WASAPI Loopback audio capture + Spectral Flux onset detector +
/// long-window in-memory cumulative BPM histogram (with parabolic sub-bin interpolation) +
/// Phase-Locked Loop (PLL) beat tracker. Zero disk writes, zero idle CPU when audio gate is closed.
/// </summary>
public sealed class BeatSyncEngine : IDisposable
{
    private const int ERender = 0;
    private const int EMultimedia = 1;
    private const uint ClsCtxAll = 0x17;
    private const int AudClntShareModeShared = 0;
    private const uint AudClntStreamFlagsLoopback = 0x00020000;
    private const uint AudClntBufferFlagsSilent = 0x2;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid KsDataFormatSubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort CbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort Samples;
        public uint ChannelMask;
        public Guid SubFormat;
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    // FFT & Onset Detection constants
    private const int FftSize = 1024;
    private const int HopSize = 512;
    private const int OdfHistoryLen = 560; // ~6.0 seconds at 48kHz / 512 = 93.75 Hz

    // Long-window in-memory BPM voting histogram (76.0 .. 158.0 BPM, 0.5 BPM step -> 165 bins = 1.3 KB RAM)
    private const double MinBpm = 76.0;
    private const double MaxBpm = 158.0;
    private const double BpmStep = 0.5;
    private const int BpmBins = 165;

    private readonly float[] _hannWindow = new float[FftSize];
    private readonly float[] _sampleRing = new float[FftSize];
    private int _sampleRingPos;
    private int _samplesSinceHop;

    private readonly double[] _fftReal = new double[FftSize];
    private readonly double[] _fftImag = new double[FftSize];
    private readonly double[] _prevMag = new double[FftSize / 2];

    private readonly double[] _rawFluxRing = new double[OdfHistoryLen];
    private readonly double[] _odfRing = new double[OdfHistoryLen];
    private int _odfWritePos;
    private int _odfValidCount;
    private int _hopsSinceEstimate;

    // Volatile in-RAM cumulative histogram for rock-steady per-track BPM locking
    private readonly double[] _bpmHistogram = new double[BpmBins];
    private readonly double[] _instScores = new double[BpmBins];
    private double _histogramWeight;
    private int _instMismatchCount;
    private double _lastNonSilentBlockSec = -100;

    // Synchronized shared state between capture thread and UI thread
    private readonly object _sync = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private double _sampleRate = 48000.0;
    private volatile bool _analysisGateOpen;
    private volatile bool _resetTrackPending;

    private double _estimatedBpm = 120.0;
    private double _confidence;
    private bool _isBeatLocked;

    // PLL continuous beat clock
    private double _pllTotalBeats;
    private double _pllLastUpdateSec;

    private readonly CancellationTokenSource _cts = new();
    private readonly Thread? _workerThread;
    private readonly bool _externalFeed;
    private bool _disposed;

    public BeatSyncEngine() : this(startCapture: true) { }

    /// <summary>
    /// <paramref name="startCapture"/> = false creates a DSP-only engine: no WASAPI thread is
    /// started and PCM is pushed in through <see cref="FeedExternalSamples"/>. This is how the
    /// macOS port reuses the exact same FFT / BPM-histogram / PLL code with a CoreAudio source.
    /// </summary>
    public BeatSyncEngine(bool startCapture)
    {
        _externalFeed = !startCapture;

        for (int i = 0; i < FftSize; i++)
        {
            _hannWindow[i] = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * i / (FftSize - 1)));
        }

        _pllLastUpdateSec = _clock.Elapsed.TotalSeconds;

        if (!startCapture)
            return;

        _workerThread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "WasapiBeatSyncThread",
            Priority = ThreadPriority.BelowNormal
        };
        _workerThread.Start();
    }

    /// <summary>Sample rate of the externally fed stream (macOS loopback devices are often 44100).</summary>
    public void SetExternalSampleRate(double hz)
    {
        if (hz < 4000 || hz > 384000) return;
        _sampleRate = hz;
    }

    /// <summary>
    /// Pushes externally captured mono PCM (e.g. a macOS CoreAudio loopback IOProc) into the
    /// shared FFT / spectral-flux / BPM / PLL pipeline. No-op unless the engine was built with
    /// <c>startCapture: false</c>.
    /// </summary>
    public void FeedExternalSamples(float[] mono, int count)
    {
        if (!_externalFeed || _disposed || count <= 0 || mono.Length < count) return;
        if (!_analysisGateOpen) return;

        float peak = 0f;
        for (int i = 0; i < count; i++)
        {
            float a = MathF.Abs(mono[i]);
            if (a > peak) peak = a;
        }

        try { ProcessAudioBlock(mono, count, peak, _clock.Elapsed.TotalSeconds); }
        catch { /* never let a DSP hiccup kill the capture callback */ }
    }

    /// <summary>
    /// Opens or closes DSP processing based on the external AudioSessionFilter / SMTC gate.
    /// When closed, FFT & BPM analysis consume 0% CPU.
    /// </summary>
    public void SetAnalysisGate(bool open)
    {
        bool prev = _analysisGateOpen;
        _analysisGateOpen = open;
        if (prev && !open)
        {
            // Audio stopped -> clear in-memory histogram for next song
            NotifyTrackChanged();
        }
    }

    /// <summary>
    /// Immediately resets the volatile in-RAM BPM histogram & ODF buffer (e.g., on SMTC track switch).
    /// </summary>
    public void NotifyTrackChanged()
    {
        _resetTrackPending = true;
        lock (_sync)
        {
            _isBeatLocked = false;
            _confidence = 0;
        }
    }

    public BeatSnapshot GetSnapshot()
    {
        double now = _clock.Elapsed.TotalSeconds;
        lock (_sync)
        {
            double dt = Math.Clamp(now - _pllLastUpdateSec, 0.0, 0.25);
            _pllLastUpdateSec = now;

            bool active = _analysisGateOpen;
            double effectiveBpm = FoldBpmToComfortRange(_estimatedBpm);
            if (active)
            {
                _pllTotalBeats += dt * (effectiveBpm / 60.0);
            }

            double phase = _pllTotalBeats - Math.Floor(_pllTotalBeats);
            return new BeatSnapshot(
                IsAudioActive: active,
                IsBeatLocked: active && _isBeatLocked,
                RawBpm: _estimatedBpm,
                EffectiveBpm: effectiveBpm,
                Confidence: active ? _confidence : 0.0,
                TotalBeats: _pllTotalBeats,
                BeatPhase: phase);
        }
    }

    private static double FoldBpmToComfortRange(double bpm)
    {
        if (bpm <= 1e-3) return 120.0;
        double eff = bpm;
        while (eff > 152.0) eff *= 0.5;
        while (eff < 76.0) eff *= 2.0;
        return eff;
    }

    private void CaptureLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                RunSingleDeviceSession(token);
            }
            catch
            {
                // Device unplugged/switched or no audio endpoint available; retry gently
            }

            if (!token.IsCancellationRequested)
            {
                Thread.Sleep(1000);
            }
        }
    }

    private void RunSingleDeviceSession(CancellationToken token)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr formatPtr = IntPtr.Zero;

        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (enumType == null) return;
            enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
            if (enumerator == null) return;

            if (enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out device) != 0 || device == null)
                return;

            var iidClient = IidIAudioClient;
            if (device.Activate(ref iidClient, ClsCtxAll, IntPtr.Zero, out var clientObj) != 0)
                return;
            audioClient = clientObj as IAudioClient;
            if (audioClient == null) return;

            if (audioClient.GetMixFormat(out formatPtr) != 0 || formatPtr == IntPtr.Zero)
                return;

            var wf = Marshal.PtrToStructure<WaveFormatEx>(formatPtr);
            bool isFloat = wf.FormatTag == 3;
            bool isPcm16 = wf.FormatTag == 1 && wf.BitsPerSample == 16;

            if (wf.FormatTag == 0xFFFE)
            {
                var wfx = Marshal.PtrToStructure<WaveFormatExtensible>(formatPtr);
                isFloat = wfx.SubFormat == KsDataFormatSubtypeIeeeFloat && wf.BitsPerSample == 32;
                isPcm16 = wfx.SubFormat == KsDataFormatSubtypePcm && wf.BitsPerSample == 16;
            }

            if (!isFloat && !isPcm16)
                return;

            int channels = Math.Max(1, (int)wf.Channels);
            uint sampleRate = Math.Max(8000u, wf.SamplesPerSec);
            lock (_sync) { _sampleRate = sampleRate; }

            const long bufferDuration = 1_000_000; // 100ms
            if (audioClient.Initialize(AudClntShareModeShared, AudClntStreamFlagsLoopback, bufferDuration, 0, formatPtr, IntPtr.Zero) != 0)
                return;

            var iidCapture = IidIAudioCaptureClient;
            if (audioClient.GetService(ref iidCapture, out var capObj) != 0)
                return;
            captureClient = capObj as IAudioCaptureClient;
            if (captureClient == null) return;

            if (audioClient.Start() != 0)
                return;

            var tempMono = new float[4096];
            double sessionStartSec = _clock.Elapsed.TotalSeconds;

            while (!token.IsCancellationRequested)
            {
                double nowSec = _clock.Elapsed.TotalSeconds;
                // Rebind periodically when idle in case user switched headphones / Bluetooth
                if (!_analysisGateOpen && nowSec - sessionStartSec > 10.0)
                    break;

                int hrNext = captureClient.GetNextPacketSize(out uint packetFrames);
                if (hrNext != 0) break;

                if (packetFrames == 0)
                {
                    Thread.Sleep(_analysisGateOpen ? 10 : 30);
                    continue;
                }

                while (packetFrames > 0 && !token.IsCancellationRequested)
                {
                    int hrBuf = captureClient.GetBuffer(
                        out IntPtr dataPtr,
                        out uint framesAvailable,
                        out uint flags,
                        out _,
                        out _);
                    if (hrBuf != 0) return;

                    try
                    {
                        bool silent = (flags & AudClntBufferFlagsSilent) != 0 || dataPtr == IntPtr.Zero;
                        // Skip all FFT/DSP work when the external app-filter gate is closed!
                        if (_analysisGateOpen && !silent && framesAvailable > 0)
                        {
                            if (tempMono.Length < framesAvailable)
                                tempMono = new float[framesAvailable];

                            float blockPeak = ExtractMono(dataPtr, (int)framesAvailable, channels, isFloat, tempMono);
                            ProcessAudioBlock(tempMono, (int)framesAvailable, blockPeak, _clock.Elapsed.TotalSeconds);
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(framesAvailable);
                    }

                    if (captureClient.GetNextPacketSize(out packetFrames) != 0)
                        return;
                }
            }

            audioClient.Stop();
        }
        finally
        {
            if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
            if (captureClient != null) try { Marshal.ReleaseComObject(captureClient); } catch { }
            if (audioClient != null) try { Marshal.ReleaseComObject(audioClient); } catch { }
            if (device != null) try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    private static unsafe float ExtractMono(IntPtr ptr, int frames, int channels, bool isFloat, float[] monoOut)
    {
        float peak = 0f;
        float invCh = 1.0f / channels;
        if (isFloat)
        {
            float* src = (float*)ptr;
            for (int i = 0; i < frames; i++)
            {
                float sum = 0f;
                int baseIdx = i * channels;
                for (int c = 0; c < channels; c++)
                    sum += src[baseIdx + c];
                float m = sum * invCh;
                monoOut[i] = m;
                float a = MathF.Abs(m);
                if (a > peak) peak = a;
            }
        }
        else
        {
            short* src = (short*)ptr;
            const float inv16 = 1.0f / 32768f;
            for (int i = 0; i < frames; i++)
            {
                float sum = 0f;
                int baseIdx = i * channels;
                for (int c = 0; c < channels; c++)
                    sum += src[baseIdx + c] * inv16;
                float m = sum * invCh;
                monoOut[i] = m;
                float a = MathF.Abs(m);
                if (a > peak) peak = a;
            }
        }
        return peak;
    }

    private void ProcessAudioBlock(float[] mono, int count, float blockPeak, double nowSec)
    {
        if (_resetTrackPending)
        {
            ResetDspBuffers();
        }

        // For non-SMTC players (e.g. desktop NetEase Cloud Music without SMTC), detect brief track-transition gaps (> 0.75s)
        if (blockPeak >= 0.005f)
        {
            if (_lastNonSilentBlockSec > 0 && (nowSec - _lastNonSilentBlockSec) > 0.75 && _histogramWeight > 0)
            {
                ResetDspBuffers();
                lock (_sync) { _isBeatLocked = false; }
            }
            _lastNonSilentBlockSec = nowSec;
        }

        for (int i = 0; i < count; i++)
        {
            _sampleRing[_sampleRingPos] = mono[i];
            _sampleRingPos = (_sampleRingPos + 1) & (FftSize - 1);
            _samplesSinceHop++;

            if (_samplesSinceHop >= HopSize)
            {
                _samplesSinceHop = 0;
                ComputeSpectralFluxHop(nowSec);
            }
        }
    }

    private void ResetDspBuffers()
    {
        _resetTrackPending = false;
        _odfValidCount = 0;
        _odfWritePos = 0;
        _hopsSinceEstimate = 0;
        _histogramWeight = 0;
        _instMismatchCount = 0;
        Array.Clear(_prevMag);
        Array.Clear(_bpmHistogram);
        Array.Clear(_rawFluxRing);
        Array.Clear(_odfRing);
    }

    private void ComputeSpectralFluxHop(double nowSec)
    {
        if (_resetTrackPending)
        {
            ResetDspBuffers();
        }

        int pos = _sampleRingPos;
        for (int i = 0; i < FftSize; i++)
        {
            _fftReal[i] = _sampleRing[(pos + i) & (FftSize - 1)] * _hannWindow[i];
            _fftImag[i] = 0.0;
        }

        FftInPlace(_fftReal, _fftImag);

        double sr;
        lock (_sync) { sr = _sampleRate; }
        double binHz = sr / FftSize;

        // Weighted log-magnitude spectral flux emphasizing kick drums (45..180Hz) & snare/bass (180..500Hz)
        int maxBin = Math.Min(FftSize / 2 - 1, (int)(7500.0 / binHz));
        double flux = 0.0;

        for (int k = 1; k <= maxBin; k++)
        {
            double re = _fftReal[k];
            double im = _fftImag[k];
            double mag = Math.Log(1.0 + 12.0 * Math.Sqrt(re * re + im * im));
            double diff = mag - _prevMag[k];
            _prevMag[k] = mag;

            if (diff > 0)
            {
                double freq = k * binHz;
                double weight = freq <= 180.0 ? 2.8 : (freq <= 500.0 ? 1.4 : (freq >= 1800.0 ? 0.55 : 0.4));
                flux += diff * weight;
            }
        }

        _rawFluxRing[_odfWritePos] = flux;

        const int meanWin = 28;
        double mean = 0;
        int avail = Math.Min(_odfValidCount + 1, meanWin);
        for (int j = 0; j < avail; j++)
        {
            int idx = (_odfWritePos - j + OdfHistoryLen) % OdfHistoryLen;
            mean += _rawFluxRing[idx];
        }
        mean /= Math.Max(1, avail);

        double odfVal = Math.Max(0.0, flux - mean * 1.15);
        _odfRing[_odfWritePos] = odfVal;

        _odfWritePos = (_odfWritePos + 1) % OdfHistoryLen;
        if (_odfValidCount < OdfHistoryLen)
            _odfValidCount++;

        UpdateTempoAndPhase(nowSec);
    }

    private void UpdateTempoAndPhase(double nowSec)
    {
        _hopsSinceEstimate++;
        // Evaluate roughly every ~0.32s (~30 hops at 93.75 Hz) once >= 2.3s of ODF is available
        if (_hopsSinceEstimate < 30 || _odfValidCount < 210)
            return;

        _hopsSinceEstimate = 0;
        if (!_analysisGateOpen) return;

        double sr;
        lock (_sync) { sr = _sampleRate; }
        double odfRate = sr / HopSize;

        int n = _odfValidCount;
        Span<double> odf = stackalloc double[n];
        double energySum = 0;
        for (int i = 0; i < n; i++)
        {
            int idx = (_odfWritePos - n + i + OdfHistoryLen) % OdfHistoryLen;
            double v = _odfRing[idx];
            odf[i] = v;
            energySum += v * v;
        }

        if (energySum < 1e-4)
            return;

        // 1. Instantaneous multi-harmonic autocorrelation across 76.0 .. 158.0 BPM
        double instPeak = 0;
        int instBestBin = 0;
        double instSum = 0;
        int validBins = 0;

        for (int b = 0; b < BpmBins; b++)
        {
            double bpm = MinBpm + b * BpmStep;
            double lagF = odfRate * 60.0 / bpm;
            int lag1 = (int)Math.Round(lagF);
            int lag2 = (int)Math.Round(lagF * 2.0);
            int lag3 = (int)Math.Round(lagF * 3.0);

            if (lag1 <= 1 || lag1 >= n - 20)
            {
                _instScores[b] = 0;
                continue;
            }

            double ac1 = AutocorrAt(odf, n, lag1);
            double ac2 = lag2 < n - 20 ? AutocorrAt(odf, n, lag2) : 0;
            double ac3 = lag3 < n - 20 ? AutocorrAt(odf, n, lag3) : 0;

            double logRatio = Math.Log(bpm / 118.0);
            double prior = Math.Exp(-0.5 * (logRatio / 0.48) * (logRatio / 0.48));

            double score = (ac1 * 1.0 + ac2 * 0.72 + ac3 * 0.45) * (0.76 + 0.24 * prior);
            _instScores[b] = score;
            instSum += score;
            validBins++;
            if (score > instPeak)
            {
                instPeak = score;
                instBestBin = b;
            }
        }

        double instAvg = validBins > 0 ? instSum / validBins : 1e-6;
        double instRatio = instAvg > 1e-9 ? instPeak / instAvg : 0.0;
        double instConf = Math.Clamp((instRatio - 1.32) / 1.45, 0.0, 1.0);

        // Fallback track-change detector for gapless non-SMTC players:
        // If strong rhythmic beats consistently disagree with the locked BPM for ~2.6s (8 consecutive windows), reset histogram!
        double instBestBpm = MinBpm + instBestBin * BpmStep;
        bool currentlyLocked;
        double currentLockedBpm;
        lock (_sync)
        {
            currentlyLocked = _isBeatLocked;
            currentLockedBpm = _estimatedBpm;
        }
        if (currentlyLocked && instConf >= 0.42)
        {
            if (Math.Abs(instBestBpm - currentLockedBpm) > 5.0)
            {
                _instMismatchCount++;
                if (_instMismatchCount >= 8)
                {
                    Array.Clear(_bpmHistogram);
                    _histogramWeight = 0;
                    _instMismatchCount = 0;
                    lock (_sync) { _isBeatLocked = false; }
                }
            }
            else
            {
                _instMismatchCount = 0;
            }
        }
        else if (instConf < 0.22)
        {
            _instMismatchCount = 0;
        }

        // 2. Accumulate ONLY rhythmic frames into the volatile 30-second in-RAM BPM histogram!
        //    (Slow decay 0.985 per 0.32s => ~22-30s effective memory across the song, immune to drum fills!)
        const double histDecay = 0.985;
        if (instConf >= 0.22 && instPeak > instAvg + 1e-9)
        {
            double denom = instPeak - instAvg;
            for (int b = 0; b < BpmBins; b++)
            {
                double norm = Math.Max(0.0, (_instScores[b] - instAvg) / denom);
                // Squaring sharpens the true tempo peak and suppresses spurious harmonic side-lobes
                _bpmHistogram[b] = _bpmHistogram[b] * histDecay + (norm * norm) * instConf;
            }
            _histogramWeight = _histogramWeight * histDecay + instConf;
        }

        // 3. Extract the winning BPM from the cumulative histogram with parabolic sub-bin refinement
        int bestBin = 0;
        double histPeak = 0;
        double histSum = 0;
        for (int b = 0; b < BpmBins; b++)
        {
            double v = _bpmHistogram[b];
            histSum += v;
            if (v > histPeak)
            {
                histPeak = v;
                bestBin = b;
            }
        }

        double exactBpm = MinBpm + bestBin * BpmStep;
        if (bestBin > 0 && bestBin < BpmBins - 1)
        {
            double y0 = _bpmHistogram[bestBin - 1];
            double y1 = _bpmHistogram[bestBin];
            double y2 = _bpmHistogram[bestBin + 1];
            double d = y0 - 2.0 * y1 + y2;
            if (Math.Abs(d) > 1e-9)
            {
                double offset = Math.Clamp(0.5 * (y0 - y2) / d, -0.5, 0.5);
                exactBpm = MinBpm + (bestBin + offset) * BpmStep;
            }
        }

        double histAvg = histSum / BpmBins;
        double histProminence = histAvg > 1e-9 ? histPeak / histAvg : 0.0;
        double histConf = Math.Clamp((histProminence - 2.2) / 5.5, 0.0, 1.0);

        // 4. Determine locked BPM & evaluate beat phase comb AT the locked BPM
        double lockedBpmForPhase;
        bool shouldLockNow;
        bool wasLocked;
        lock (_sync)
        {
            wasLocked = _isBeatLocked;
            _confidence = Math.Max(histConf, instConf * 0.85);
            shouldLockNow = _histogramWeight >= 1.25 && histConf >= 0.25;

            if (shouldLockNow)
            {
                if (!wasLocked)
                {
                    _estimatedBpm = exactBpm;
                    _isBeatLocked = true;
                }
                else
                {
                    // Gentle convergence toward the cumulative histogram peak (rock-steady!)
                    double diff = Math.Abs(exactBpm - _estimatedBpm);
                    double alpha = diff <= 2.5 ? 0.12 : 0.22;
                    _estimatedBpm = _estimatedBpm * (1.0 - alpha) + exactBpm * alpha;
                }
            }
            else if (_histogramWeight < 0.35 && instConf < 0.14)
            {
                _isBeatLocked = false;
            }

            lockedBpmForPhase = _estimatedBpm;
        }

        // 5. Phase comb alignment at lockedBpmForPhase (only nudge PLL when real beats are present;
        //    during quiet vocal breakdowns, let the PLL coast smoothly on the locked BPM!)
        if (!shouldLockNow || instConf < 0.22)
            return;

        double periodHops = odfRate * 60.0 / lockedBpmForPhase;
        int periodInt = Math.Max(8, (int)Math.Round(periodHops));
        double bestPhaseScore = -1;
        int bestPhaseOffset = 0;

        for (int p = 0; p < periodInt; p++)
        {
            double sum = 0;
            double weight = 1.0;
            for (int m = 0; m < 8; m++)
            {
                int idx = n - 1 - p - (int)Math.Round(m * periodHops);
                if (idx < 0) break;
                double v = odf[idx];
                if (idx > 0) v += 0.35 * odf[idx - 1];
                if (idx + 1 < n) v += 0.35 * odf[idx + 1];
                sum += v * weight;
                weight *= 0.84;
            }
            if (sum > bestPhaseScore)
            {
                bestPhaseScore = sum;
                bestPhaseOffset = p;
            }
        }

        double measuredPhase = (bestPhaseOffset / periodHops) % 1.0;

        lock (_sync)
        {
            if (!_isBeatLocked) return;

            double dt = Math.Clamp(nowSec - _pllLastUpdateSec, 0.0, 0.25);
            _pllLastUpdateSec = nowSec;
            double effBpm = FoldBpmToComfortRange(_estimatedBpm);
            _pllTotalBeats += dt * (effBpm / 60.0);

            if (!wasLocked)
            {
                // Snap initial phase on first lock
                _pllTotalBeats = Math.Floor(_pllTotalBeats) + measuredPhase;
            }
            else
            {
                double currentPhase = _pllTotalBeats - Math.Floor(_pllTotalBeats);
                double err = measuredPhase - currentPhase;
                if (err > 0.5) err -= 1.0;
                if (err < -0.5) err += 1.0;

                // Smooth PLL correction (never jumps visually)
                _pllTotalBeats += err * 0.24;
            }
        }
    }

    private static double AutocorrAt(ReadOnlySpan<double> odf, int n, int lag)
    {
        double sum = 0;
        int len = n - lag;
        for (int i = 0; i < len; i++)
            sum += odf[i] * odf[i + lag];
        return sum / len;
    }

    private static void FftInPlace(double[] real, double[] imag)
    {
        int n = real.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;

            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wLenR = Math.Cos(ang);
            double wLenI = Math.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wR = 1.0;
                double wI = 0.0;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    double tR = real[v] * wR - imag[v] * wI;
                    double tI = real[v] * wI + imag[v] * wR;

                    real[v] = real[u] - tR;
                    imag[v] = imag[u] - tI;
                    real[u] += tR;
                    imag[u] += tI;

                    double nextWR = wR * wLenR - wI * wLenI;
                    wI = wR * wLenI + wI * wLenR;
                    wR = nextWR;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _workerThread?.Join(500); } catch { }
        _cts.Dispose();
    }
}
