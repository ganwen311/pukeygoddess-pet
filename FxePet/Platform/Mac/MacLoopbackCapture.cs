using System.Runtime.InteropServices;

namespace FxePet.Platform.Mac;

/// <summary>
/// macOS system-audio capture for the BPM engine.
///
/// macOS has no WASAPI-Loopback equivalent. What *does* work without any ObjC/tap API is reading
/// the input side of the default output device when that device is a loopback driver
/// (BlackHole / Loopback / Soundflower / an Aggregate Device that includes one).
///
/// The capture path is therefore: default output device → input scope streams → AudioDeviceIOProc
/// → float32 PCM → <see cref="Native.BeatSyncEngine.FeedExternalSamples"/> (identical DSP/PLL as Windows).
///
/// If the default output is ordinary speakers (which expose no input streams), <see cref="Start"/>
/// returns false and the engine simply stays inactive — the pet still dances to audio activity,
/// it just cannot beat-lock.
/// </summary>
internal sealed class MacLoopbackCapture : IDisposable
{
    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";

    private const uint ScopeGlobal = 0x676C6F62; // 'glob'
    private const uint ScopeInput = 0x696E7074;  // 'inpt'
    private const uint ElementMain = 0;

    // AudioObjectPropertyAddress selectors used here
    private static readonly uint SelDefaultOutputDevice = FourCC("dOut");
    private static readonly uint SelNominalSampleRate = FourCC("nsrt");
    private static readonly uint SelStreamConfiguration = FourCC("slay");
    private static readonly uint SelStreamFormat = FourCC("sfmt");

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioObjectPropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatID;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AudioDeviceIOProc(
        uint device,
        IntPtr inNow,
        IntPtr inInputData,
        IntPtr inInputTime,
        IntPtr outOutputData,
        IntPtr inOutputTime,
        IntPtr inClientData);

    [DllImport(CoreAudio)]
    private static extern int AudioObjectGetPropertyData(
        uint objectId, ref AudioObjectPropertyAddress address, uint qualifierSize,
        IntPtr qualifierData, ref uint dataSize, IntPtr outData);

    [DllImport(CoreAudio)]
    private static extern int AudioDeviceCreateIOProcID(
        uint device, AudioDeviceIOProc ioProc, IntPtr clientData, out IntPtr ioProcId);

    [DllImport(CoreAudio)]
    private static extern int AudioDeviceDestroyIOProcID(uint device, IntPtr ioProcId);

    [DllImport(CoreAudio)]
    private static extern int AudioDeviceStart(uint device, IntPtr ioProcId);

    [DllImport(CoreAudio)]
    private static extern int AudioDeviceStop(uint device, IntPtr ioProcId);

    private static uint FourCC(string s) => (uint)((s[0] << 24) | (s[1] << 16) | (s[2] << 8) | s[3]);

    private uint _device;
    private IntPtr _ioProcId;
    private AudioDeviceIOProc? _ioProc;   // keep alive: the native side holds a raw pointer
    private Action<float[], int>? _onSamples;
    private float[] _mono = new float[8192];

    public double SampleRate { get; private set; } = 48000.0;
    public bool IsRunning { get; private set; }

    /// <summary>Returns false when the current output device cannot be looped back.</summary>
    public bool Start(Action<float[], int> onSamples)
    {
        if (IsRunning) return true;
        if (!OperatingSystem.IsMacOS()) return false;

        try
        {
            _device = GetDefaultOutputDevice();
            if (_device == 0) return false;

            if (GetInputChannelCount(_device) <= 0) return false; // ordinary speakers: no loopback
            if (!TryGetFloatFormat(_device, out double rate)) return false;

            SampleRate = rate > 1000 ? rate : 48000.0;
            _onSamples = onSamples;
            _ioProc = OnAudio;

            int err = AudioDeviceCreateIOProcID(_device, _ioProc, IntPtr.Zero, out _ioProcId);
            if (err != 0 || _ioProcId == IntPtr.Zero) return false;

            err = AudioDeviceStart(_device, _ioProcId);
            if (err != 0)
            {
                AudioDeviceDestroyIOProcID(_device, _ioProcId);
                _ioProcId = IntPtr.Zero;
                return false;
            }

            IsRunning = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Stop()
    {
        if (!IsRunning) return;
        IsRunning = false;
        try
        {
            AudioDeviceStop(_device, _ioProcId);
            AudioDeviceDestroyIOProcID(_device, _ioProcId);
        }
        catch { }
        _ioProcId = IntPtr.Zero;
        _ioProc = null;
        _onSamples = null;
    }

    // ── IOProc callback (real-time thread: no allocation, no strings, no locks) ──
    private int OnAudio(uint device, IntPtr inNow, IntPtr inInputData, IntPtr inInputTime,
        IntPtr outOutputData, IntPtr inOutputTime, IntPtr clientData)
    {
        try
        {
            if (inInputData == IntPtr.Zero || _onSamples == null) return 0;

            // AudioBufferList { UInt32 mNumberBuffers; <4B pad>; AudioBuffer mBuffers[]; }
            // AudioBuffer       { UInt32 mNumberChannels; UInt32 mDataByteSize; void* mData; }  (16 bytes)
            int bufferCount = Marshal.ReadInt32(inInputData, 0);
            if (bufferCount <= 0) return 0;

            int total = 0;
            for (int b = 0; b < bufferCount && b < 8; b++)
            {
                int baseOfs = 8 + b * 16;
                int channels = Marshal.ReadInt32(inInputData, baseOfs);
                int byteSize = Marshal.ReadInt32(inInputData, baseOfs + 4);
                IntPtr data = Marshal.ReadIntPtr(inInputData, baseOfs + 8);
                if (data == IntPtr.Zero || channels <= 0 || byteSize <= 0) continue;

                int frames = byteSize / (4 * channels);
                if (frames <= 0) continue;

                if (total + frames > _mono.Length)
                {
                    int needed = Math.Max(_mono.Length * 2, total + frames);
                    var bigger = new float[needed];
                    Array.Copy(_mono, bigger, total);
                    _mono = bigger;
                }

                unsafe
                {
                    float* p = (float*)data;
                    for (int f = 0; f < frames; f++)
                    {
                        float sum = 0f;
                        for (int c = 0; c < channels; c++)
                            sum += p[f * channels + c];
                        _mono[total + f] = sum / channels;
                    }
                }

                total += frames;
            }

            if (total > 0) _onSamples(_mono, total);
        }
        catch
        {
            // Never propagate into the CoreAudio real-time thread.
        }

        return 0;
    }

    private static uint GetDefaultOutputDevice()
    {
        var addr = new AudioObjectPropertyAddress
        {
            Selector = SelDefaultOutputDevice,
            Scope = ScopeGlobal,
            Element = ElementMain
        };
        uint size = sizeof(uint);
        IntPtr buf = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            if (AudioObjectGetPropertyData(1 /* kAudioObjectSystemObject */, ref addr, 0, IntPtr.Zero, ref size, buf) != 0)
                return 0;
            return (uint)Marshal.ReadInt32(buf);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static int GetInputChannelCount(uint device)
    {
        var addr = new AudioObjectPropertyAddress
        {
            Selector = SelStreamConfiguration,
            Scope = ScopeInput,
            Element = ElementMain
        };

        uint size = 0;
        if (AudioObjectGetPropertyData(device, ref addr, 0, IntPtr.Zero, ref size, IntPtr.Zero) != 0 || size == 0)
            return 0;

        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (AudioObjectGetPropertyData(device, ref addr, 0, IntPtr.Zero, ref size, buf) != 0)
                return 0;

            int bufferCount = Marshal.ReadInt32(buf, 0);
            int channels = 0;
            for (int i = 0; i < bufferCount && i < 32; i++)
                channels += Marshal.ReadInt32(buf, 8 + i * 16);
            return channels;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static bool TryGetFloatFormat(uint device, out double sampleRate)
    {
        sampleRate = 48000;
        var addr = new AudioObjectPropertyAddress
        {
            Selector = SelStreamFormat,
            Scope = ScopeInput,
            Element = ElementMain
        };

        uint size = (uint)Marshal.SizeOf<AudioStreamBasicDescription>();
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (AudioObjectGetPropertyData(device, ref addr, 0, IntPtr.Zero, ref size, buf) != 0)
                return false;

            var asbd = Marshal.PtrToStructure<AudioStreamBasicDescription>(buf);
            sampleRate = asbd.SampleRate;

            const uint FormatLinearPcm = 0x6C70636D; // 'lpcm'
            const uint FlagIsFloat = 1u << 0;
            bool isFloat = (asbd.FormatFlags & FlagIsFloat) != 0;
            bool isPcm = asbd.FormatID == FormatLinearPcm;
            bool is32Bit = asbd.BitsPerChannel == 32 || (asbd.BytesPerFrame > 0 && asbd.ChannelsPerFrame > 0
                            && asbd.BytesPerFrame / asbd.ChannelsPerFrame == 4);

            return isPcm && isFloat && is32Bit;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void Dispose() => Stop();
}
