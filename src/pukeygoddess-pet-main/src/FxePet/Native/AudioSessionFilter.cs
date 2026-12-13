using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FxePet.Native;

public readonly record struct AudioSessionApp(
    string ProcessName,
    float PeakLevel,
    bool IsActive);

public readonly record struct AudioFilterStatus(
    bool IsAudioActive,
    string? ActiveProcessName,
    float MaxPeak);

/// <summary>
/// Per-process Windows Core Audio (WASAPI) session monitor using IAudioSessionManager2.
/// Inspects individual applications in the Windows Volume Mixer so the pet can react only to
/// whitelisted music players while ignoring games, voice chats, and background sound-card hum.
/// </summary>
public sealed class AudioSessionFilter : IDisposable
{
    private const int ERender = 0;
    private const int EMultimedia = 1;
    private const uint ClsCtxAll = 0x17;
    private const int AudioSessionStateActive = 1;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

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
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionCount, out IAudioSessionControl session);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl methods (vtable slots 3..11)
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);

        // IAudioSessionControl2 methods
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
    }

    private readonly uint _currentPid = (uint)Environment.ProcessId;
    private IMMDeviceEnumerator? _enumerator;
    private IAudioSessionManager2? _sessionManager;
    private readonly Dictionary<uint, string> _pidNameCache = new();
    private double _lastRebindSec = -100;
    private double _lastPollSec = -100;
    private double _lastCacheCleanSec;

    private double _activeAccumSec;
    private double _silentAccumSec;
    private bool _debouncedActive;
    private string? _lastActiveProc;
    private float _lastMaxPeak;

    public AudioFilterStatus Poll(
        double nowSec,
        bool whitelistEnabled,
        IReadOnlyCollection<string> whitelistNames,
        float peakThreshold = 0.008f)
    {
        double dt = nowSec - _lastPollSec;
        if (dt < 0.22)
            return new AudioFilterStatus(_debouncedActive, _lastActiveProc, _lastMaxPeak);
        _lastPollSec = nowSec;
        dt = Math.Clamp(dt, 0.05, 0.5);

        if (_sessionManager == null || nowSec - _lastRebindSec > 10.0)
        {
            RebindManager(nowSec);
        }

        if (nowSec - _lastCacheCleanSec > 30.0)
        {
            _lastCacheCleanSec = nowSec;
            _pidNameCache.Clear();
        }

        var apps = EnumerateCurrentSessions();
        float maxPeak = 0f;
        string? bestProc = null;

        foreach (var app in apps)
        {
            if (whitelistEnabled && !IsWhitelisted(app.ProcessName, whitelistNames))
                continue;

            if (app.PeakLevel > maxPeak)
            {
                maxPeak = app.PeakLevel;
                bestProc = app.ProcessName;
            }
        }

        _lastMaxPeak = maxPeak;
        float silentThreshold = peakThreshold * 0.45f;

        if (maxPeak >= peakThreshold)
        {
            _silentAccumSec = 0;
            _activeAccumSec += dt;
            _lastActiveProc = bestProc;
            if (_activeAccumSec >= 1.35)
            {
                _debouncedActive = true;
            }
        }
        else if (maxPeak <= silentThreshold)
        {
            _silentAccumSec += dt;
            if (!_debouncedActive)
            {
                if (_silentAccumSec > 0.5)
                    _activeAccumSec = 0;
            }
            else if (_silentAccumSec >= 2.4)
            {
                _debouncedActive = false;
                _activeAccumSec = 0;
                _lastActiveProc = null;
            }
        }

        return new AudioFilterStatus(_debouncedActive, _lastActiveProc, _lastMaxPeak);
    }

    public List<AudioSessionApp> GetCurrentAudioApps()
    {
        if (_sessionManager == null)
        {
            RebindManager(0);
        }
        return EnumerateCurrentSessions();
    }

    public static bool IsWhitelisted(string processName, IReadOnlyCollection<string> whitelistNames)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string normalized = NormalizeProcessName(processName);
        foreach (var entry in whitelistNames)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            if (string.Equals(normalized, NormalizeProcessName(entry), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string NormalizeProcessName(string raw)
    {
        string s = raw.Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s;
    }

    private List<AudioSessionApp> EnumerateCurrentSessions()
    {
        var merged = new Dictionary<string, (float Peak, bool Active)>(StringComparer.OrdinalIgnoreCase);
        if (_sessionManager == null) return new List<AudioSessionApp>();

        IAudioSessionEnumerator? enumerator = null;
        try
        {
            if (_sessionManager.GetSessionEnumerator(out enumerator) != 0 || enumerator == null)
            {
                ReleaseManager();
                return new List<AudioSessionApp>();
            }

            if (enumerator.GetCount(out int count) != 0 || count <= 0)
                return new List<AudioSessionApp>();

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctl = null;
                try
                {
                    if (enumerator.GetSession(i, out ctl) != 0 || ctl == null)
                        continue;

                    ctl.GetState(out int state);
                    bool isActive = state == AudioSessionStateActive;

                    uint pid = 0;
                    bool isSystemSound = false;
                    if (ctl is IAudioSessionControl2 ctl2)
                    {
                        isSystemSound = ctl2.IsSystemSoundsSession() == 0;
                        ctl2.GetProcessId(out pid);
                    }

                    if (isSystemSound || pid == 0 || pid == _currentPid)
                        continue;

                    string? procName = ResolveProcessName(pid);
                    if (string.IsNullOrWhiteSpace(procName))
                        continue;

                    float peak = 0f;
                    if (ctl is IAudioMeterInformation meter)
                    {
                        meter.GetPeakValue(out peak);
                    }

                    if (merged.TryGetValue(procName, out var prev))
                    {
                        merged[procName] = (Math.Max(prev.Peak, peak), prev.Active || isActive);
                    }
                    else
                    {
                        merged[procName] = (peak, isActive);
                    }
                }
                catch
                {
                    // Skip transient session errors
                }
                finally
                {
                    if (ctl != null) try { Marshal.ReleaseComObject(ctl); } catch { }
                }
            }
        }
        catch
        {
            ReleaseManager();
        }
        finally
        {
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }

        var list = new List<AudioSessionApp>(merged.Count);
        foreach (var kv in merged)
        {
            list.Add(new AudioSessionApp(kv.Key, kv.Value.Peak, kv.Value.Active));
        }
        list.Sort((a, b) =>
        {
            int cmp = b.PeakLevel.CompareTo(a.PeakLevel);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
        });
        return list;
    }

    private string? ResolveProcessName(uint pid)
    {
        if (_pidNameCache.TryGetValue(pid, out var cached))
            return cached;

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            string name = proc.ProcessName;
            if (!string.IsNullOrWhiteSpace(name))
            {
                _pidNameCache[pid] = name;
                return name;
            }
        }
        catch
        {
            // Process exited or inaccessible
        }
        return null;
    }

    private void RebindManager(double nowSec)
    {
        _lastRebindSec = nowSec;
        ReleaseManager();

        try
        {
            if (_enumerator == null)
            {
                var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
                if (type != null)
                    _enumerator = Activator.CreateInstance(type) as IMMDeviceEnumerator;
            }

            if (_enumerator != null &&
                _enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out var device) == 0 &&
                device != null)
            {
                try
                {
                    var iid = IidIAudioSessionManager2;
                    if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var obj) == 0)
                    {
                        _sessionManager = obj as IAudioSessionManager2;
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
            ReleaseManager();
        }
    }

    private void ReleaseManager()
    {
        if (_sessionManager != null)
        {
            try { Marshal.ReleaseComObject(_sessionManager); } catch { }
            _sessionManager = null;
        }
    }

    public void Dispose()
    {
        ReleaseManager();
        if (_enumerator != null)
        {
            try { Marshal.ReleaseComObject(_enumerator); } catch { }
            _enumerator = null;
        }
    }
}
