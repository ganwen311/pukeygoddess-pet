using System.Runtime.InteropServices;

namespace FxePet.Native;

/// <summary>
/// Lightweight, zero-dependency Windows Core Audio (WASAPI) peak meter detector.
/// Detects sustained audio/music playback on the default render endpoint while ignoring short notification chimes,
/// and automatically recovers if the user switches audio devices (e.g., headphones / Bluetooth).
/// </summary>
public sealed class AudioActivityDetector : IDisposable
{
    private const int ERender = 0;
    private const int EMultimedia = 1;
    private const uint ClsCtxAll = 0x17;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        int GetPeakValue(out float pfPeak);
    }

    private IMMDeviceEnumerator? _enumerator;
    private IAudioMeterInformation? _meter;
    private double _lastRebindSec = -100;
    private double _lastPollSec = -100;

    private double _activeAccumSec;
    private double _silentAccumSec;

    public bool IsMusicPlaying { get; private set; }
    public float LastPeak { get; private set; }

    public bool Poll(double nowSec)
    {
        // Poll at ~5 Hz to keep CPU negligible
        double dt = nowSec - _lastPollSec;
        if (dt < 0.20)
            return IsMusicPlaying;
        _lastPollSec = nowSec;
        dt = Math.Clamp(dt, 0.05, 0.5);

        // Periodically refresh default endpoint in case user plugged/switched headphones
        if (_meter == null || nowSec - _lastRebindSec > 8.0)
        {
            RebindEndpoint(nowSec);
        }

        float peak = 0f;
        if (_meter != null)
        {
            try
            {
                int hr = _meter.GetPeakValue(out peak);
                if (hr != 0)
                {
                    ReleaseMeter();
                    peak = 0f;
                }
            }
            catch
            {
                ReleaseMeter();
                peak = 0f;
            }
        }

        LastPeak = peak;

        const float activeThreshold = 0.003f;
        const float silentThreshold = 0.0015f;

        if (peak >= activeThreshold)
        {
            _silentAccumSec = 0;
            _activeAccumSec += dt;
            // Require >= 1.5s of sustained audio so brief Windows notification chimes don't trigger dancing
            if (_activeAccumSec >= 1.5)
            {
                IsMusicPlaying = true;
            }
        }
        else if (peak <= silentThreshold)
        {
            _silentAccumSec += dt;
            if (!IsMusicPlaying)
            {
                // Allow brief quiet beat gaps up to 0.5s while ramping up
                if (_silentAccumSec > 0.5)
                    _activeAccumSec = 0;
            }
            else
            {
                // Hold dancing for ~2.6s of silence (handles quiet song transitions/pauses cleanly)
                if (_silentAccumSec >= 2.6)
                {
                    IsMusicPlaying = false;
                    _activeAccumSec = 0;
                }
            }
        }

        return IsMusicPlaying;
    }

    private void RebindEndpoint(double nowSec)
    {
        _lastRebindSec = nowSec;
        ReleaseMeter();

        try
        {
            if (_enumerator == null)
            {
                var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
                if (type != null)
                {
                    _enumerator = Activator.CreateInstance(type) as IMMDeviceEnumerator;
                }
            }

            if (_enumerator != null &&
                _enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out var device) == 0 &&
                device != null)
            {
                try
                {
                    var iid = IidIAudioMeterInformation;
                    if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var obj) == 0)
                    {
                        _meter = obj as IAudioMeterInformation;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(device);
                }
            }
        }
        catch
        {
            ReleaseMeter();
        }
    }

    private void ReleaseMeter()
    {
        if (_meter != null)
        {
            try { Marshal.ReleaseComObject(_meter); } catch { }
            _meter = null;
        }
    }

    public void Dispose()
    {
        ReleaseMeter();
        if (_enumerator != null)
        {
            try { Marshal.ReleaseComObject(_enumerator); } catch { }
            _enumerator = null;
        }
    }
}
