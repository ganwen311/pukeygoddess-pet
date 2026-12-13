using FxePet.Geometry;
using FxePet.Native;
using System.Windows.Forms;

namespace FxePet.Core;

public enum PetState
{
    Startup,
    Crawling,
    Falling,
    Dizzy,
    Dragging,
    MusicDancing,
    Thirsty,
    DrinkingToast,
    DrinkingResult,
    Closing
}

public readonly record struct ConvexCornerMask(
    double VertexX,
    double VertexY,
    double SolidDirX,
    double SolidDirY);

public sealed class PetRenderSnapshot
{
    public double AnchorX { get; init; }
    public double AnchorY { get; init; }
    public PixelRect ActiveWorkArea { get; init; }
    public double RenderWidth { get; init; }
    public double RenderHeight { get; init; }
    public double BottomCropRatio { get; init; }
    public double RotationDeg { get; init; }
    public bool FlipHorizontal { get; init; }
    public double SquashX { get; init; } = 1.0;
    public double SquashY { get; init; } = 1.0;
    public ConvexCornerMask? CornerMask { get; init; }
    public string? ActiveClipId { get; init; }
    public int FrameIndex { get; init; }
    public PetState State { get; init; }
    public double DizzyIntensity { get; init; }
    public double DizzyPhaseRad { get; init; }
    public bool Visible { get; init; }
}

public sealed class PetController
{
    public const double CrawlSpriteAspectRatio = 496.0 / 374.0;
    public const double EventStandingHeightMultiplier = 1.65;

    private readonly DesktopWindowScanner _scanner;
    private readonly AudioSessionFilter _audioSessionFilter;
    private readonly BeatSyncEngine _beatSyncEngine;
    private readonly ClipLibrary _clipLibrary;
    private readonly WindowMotionTracker _motionTracker = new();
    private readonly AppSettings _settings;
    private readonly Random _rng = new();

    // Background desktop/audio polling snapshots (keeps WPF UI thread 100% non-blocking!)
    private readonly CancellationTokenSource _bgCts = new();
    private readonly Thread _bgScanThread;
    private readonly object _bgSync = new();
    private volatile Screen _bgMonitor;
    private volatile bool _bgForegroundOnly;
    private volatile bool _bgHideFullscreen;
    private volatile bool _bgMusicEnabled;
    private volatile bool _bgWhitelistEnabled;
    private volatile string[] _bgWhitelistCopy = Array.Empty<string>();

    private List<TrackedWindow>? _pendingWindows;
    private PixelRect _pendingWorkArea;
    private bool _pendingFullscreenHidden;
    private bool _hasPendingDesktopSnapshot;

    private AudioFilterStatus _latestAudioStatus;

    private Screen _activeMonitor;
    private DesktopContourResult _contour;

    // Crawling state
    private BoundaryLoop? _currentLoop;
    private BoundarySegment? _currentSegment;
    private double _loopDistance;
    private int _direction = 1; // +1 = forward along loop (original left-facing on Floor), -1 = backward (flipped)
    private IntPtr _attachedHwnd = IntPtr.Zero;
    private EdgeKind _attachedEdgeKind = EdgeKind.Floor;

    // World anchor (logical point on boundary loop in physical screen pixels)
    private double _anchorX;
    private double _anchorY;

    // Visual render anchor (equals logical anchor except when tucked inside a protruding convex corner)
    private double _renderAnchorX;
    private double _renderAnchorY;
    private ConvexCornerMask? _activeCornerMask;

    // Wriggle (inchworm) crawl phase & random speed state
    private double _wrigglePhaseRad;
    private double _currentRandomSpeed = 135.0;
    private double _targetRandomSpeed = 135.0;
    private double _nextRandomSpeedSec;

    // Visual transforms
    private double _visualRotationDeg;
    private double _targetRotationDeg;
    private double _squashX = 1.0;
    private double _squashY = 1.0;

    // Animation timing
    private double _elapsedSec;
    private double _animAccumSec;
    private int _crawlFrameIndex;
    private double _nextRandomTurnSec;

    // Event clip playback
    private string? _activeClipId;
    private int _clipFrameIndex;
    private double _clipFrameAccumSec;
    private bool _clipLoops;
    private double _clipEndHoldSec;
    private double _clipEndHoldAccumSec;
    private bool _clipHoldingEnd;

    // Music dancing state
    private bool _isMusicPlaying;
    private double _nextMusicClipSwitchSec;
    private double _lastCacheEvictSec;
    private string? _activeAudioSourceName;

    // Thirsty & drinking state
    private double _nextThirstySec;
    private double _thirstyStartSec;
    private const double ThirstyTimeoutSec = 55.0;
    private int _currentDrinkTier = 1;
    private bool _pendingThirstyOnFloor;

    // Shutdown callback
    private Action? _onShutdownFinished;

    // Falling & Dizzy physics
    private double _velX;
    private double _velY;
    private double _angularVelDeg;
    private double _dizzyTimerSec;
    private const double DizzyDurationSec = 1.65;
    private bool _landingAttachedToFloor;
    private double _fallIgnoreWindowFloorsUntilSec;
    private IntPtr _fallIgnoreHwnd = IntPtr.Zero;

    // Dragging & throw inertia tracking
    private readonly List<(double TimeSec, double X, double Y)> _dragSamples = new(16);
    private double _dragPrevX;
    private double _dragPrevTimeSec;
    private double _dragSmoothVelX;

    // Fullscreen & visibility
    private bool _manualHidden;
    private bool _fullscreenHidden;

    public event Action? StateChanged;

    public PetState State { get; private set; } = PetState.Crawling;
    public bool IsManuallyHidden => _manualHidden;
    public bool IsMusicDetected => _isMusicPlaying;
    public BeatSnapshot LatestBeatSnapshot { get; private set; }
    public string? ActiveAudioSourceName => _activeAudioSourceName;

    public double CrawlHeight => _settings.PetHeightPx;
    public double VisibleCrawlHeight => _settings.PetHeightPx * (1.0 - _settings.CrawlBottomCropPercent / 100.0);
    public double CrawlWidth => _settings.PetHeightPx * CrawlSpriteAspectRatio;
    public double EventStandingHeight => _settings.PetHeightPx * EventStandingHeightMultiplier;

    public PetController(
        DesktopWindowScanner scanner,
        AudioSessionFilter audioSessionFilter,
        BeatSyncEngine beatSyncEngine,
        ClipLibrary clipLibrary,
        AppSettings settings)
    {
        _scanner = scanner;
        _audioSessionFilter = audioSessionFilter;
        _beatSyncEngine = beatSyncEngine;
        _clipLibrary = clipLibrary;
        _settings = settings;
        _activeMonitor = _scanner.GetPrimaryMonitor();
        _bgMonitor = _activeMonitor;
        SyncBackgroundConfig();
        _contour = ScanCurrentMonitorSync();

        SpawnAtRandomFloorEdge();
        ScheduleNextRandomTurn();
        ScheduleNextRandomSpeed(immediate: true);
        ScheduleNextThirsty();

        _bgScanThread = new Thread(BackgroundPollLoop)
        {
            IsBackground = true,
            Name = "DesktopAndAudioScanThread",
            Priority = ThreadPriority.BelowNormal
        };
        _bgScanThread.Start();

        if (_clipLibrary.HasClip("startup"))
        {
            StartClipState(PetState.Startup, "startup", loop: false);
        }
        else
        {
            State = PetState.Crawling;
        }
    }

    public void Dispose()
    {
        _bgCts.Cancel();
        try { _bgScanThread.Join(300); } catch { }
        _bgCts.Dispose();
    }

    private void SyncBackgroundConfig()
    {
        _bgMonitor = _activeMonitor;
        _bgForegroundOnly = _settings.BoundaryMode == CrawlBoundaryMode.ForegroundWindowAndScreen;
        _bgHideFullscreen = _settings.HideOnFullscreen;
        _bgMusicEnabled = _settings.MusicDanceEnabled;
        _bgWhitelistEnabled = _settings.AudioWhitelistEnabled;
        // Lightweight copy only when count or mode might have changed
        var wl = _settings.AudioWhitelistApps;
        if (_bgWhitelistCopy.Length != wl.Count)
            _bgWhitelistCopy = wl.ToArray();
    }

    public void RefreshWhitelistSnapshot()
    {
        _bgWhitelistCopy = _settings.AudioWhitelistApps.ToArray();
    }

    private void BackgroundPollLoop()
    {
        var token = _bgCts.Token;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double lastAudioPollSec = -10.0;

        while (!token.IsCancellationRequested)
        {
            try
            {
                double nowSec = sw.Elapsed.TotalSeconds;
                var monitor = _bgMonitor;
                var workArea = DesktopWindowScanner.ToPixelRect(monitor.WorkingArea);
                var windows = _scanner.ScanVisibleWindowsOnMonitor(monitor, foregroundOnly: _bgForegroundOnly);
                bool fsHidden = _bgHideFullscreen && _scanner.IsFullscreenAppActiveOnMonitor(monitor);

                lock (_bgSync)
                {
                    _pendingWorkArea = workArea;
                    _pendingWindows = windows;
                    _pendingFullscreenHidden = fsHidden;
                    _hasPendingDesktopSnapshot = true;
                }

                // Poll WASAPI per-process audio sessions ~4 Hz off the UI thread!
                if (nowSec - lastAudioPollSec >= 0.24)
                {
                    lastAudioPollSec = nowSec;
                    if (_bgMusicEnabled)
                    {
                        var st = _audioSessionFilter.Poll(
                            nowSec,
                            _bgWhitelistEnabled,
                            _bgWhitelistCopy,
                            peakThreshold: 0.008f);
                        lock (_bgSync) { _latestAudioStatus = st; }
                    }
                    else
                    {
                        lock (_bgSync) { _latestAudioStatus = default; }
                    }
                }
            }
            catch
            {
                // Ignore transient Win32/COM errors
            }

            try { Task.Delay(55, token).Wait(token); } catch { break; }
        }
    }

    public void SetManualHidden(bool hidden)
    {
        if (State == PetState.Closing) return;
        _manualHidden = hidden;
    }

    public void ReverseDirection()
    {
        _direction = -_direction;
        ScheduleNextRandomTurn();
    }

    public void RespawnRandom()
    {
        if (State == PetState.Closing) return;
        _contour = ScanCurrentMonitorSync();
        ExitClipStateTo(PetState.Crawling);
        _squashX = 1.0;
        _squashY = 1.0;
        _fallIgnoreHwnd = IntPtr.Zero;
        _fallIgnoreWindowFloorsUntilSec = 0;
        _pendingThirstyOnFloor = false;
        SpawnAtRandomEdge();
        ScheduleNextRandomTurn();
    }

    public void TriggerThirstyNow()
    {
        if (State == PetState.Closing || State == PetState.DrinkingToast || State == PetState.DrinkingResult)
            return;

        _manualHidden = false;
        EnsureOnFloorForEvent();
        _pendingThirstyOnFloor = false;
        _thirstyStartSec = _elapsedSec;
        StartClipState(PetState.Thirsty, "thirsty", loop: true);
        StateChanged?.Invoke();
    }

    public void TriggerDrinkTogether()
    {
        if (State == PetState.Closing || State == PetState.DrinkingToast || State == PetState.DrinkingResult)
            return;

        _manualHidden = false;
        EnsureOnFloorForEvent();
        _pendingThirstyOnFloor = false;

        int cupCount = _settings.IncrementDrinkCount();
        _currentDrinkTier = AppSettings.GetDrinkTier(cupCount);
        string toastClip = $"toast_{_currentDrinkTier}";

        StartClipState(PetState.DrinkingToast, toastClip, loop: false);
        StateChanged?.Invoke();
    }

    public bool HandleSingleClick()
    {
        if (State == PetState.Thirsty)
        {
            TriggerDrinkTogether();
            return true;
        }
        return false;
    }

    public void RequestShutdown(Action onFinished)
    {
        if (State == PetState.Closing)
        {
            // Second click on Exit -> quit immediately
            onFinished();
            return;
        }

        _onShutdownFinished = onFinished;
        _manualHidden = false;
        _fullscreenHidden = false;
        _visualRotationDeg = 0;
        _targetRotationDeg = 0;
        _squashX = 1.0;
        _squashY = 1.0;

        if (_clipLibrary.HasClip("shutdown"))
        {
            StartClipState(PetState.Closing, "shutdown", loop: false);
            StateChanged?.Invoke();
        }
        else
        {
            onFinished();
        }
    }

    public void BeginDrag(double cursorX, double cursorY)
    {
        if (State == PetState.Closing) return;

        ExitClipStateTo(PetState.Dragging);
        _attachedHwnd = IntPtr.Zero;
        _fallIgnoreHwnd = IntPtr.Zero;
        _fallIgnoreWindowFloorsUntilSec = 0;
        _dragPrevX = cursorX;
        _dragPrevTimeSec = _elapsedSec;
        _dragSmoothVelX = 0;
        _dragSamples.Clear();
        _dragSamples.Add((_elapsedSec, cursorX, cursorY));
        _squashX = 1.0;
        _squashY = 1.0;
        _anchorX = cursorX;
        _anchorY = cursorY + CrawlHeight * 0.45;
    }

    public void UpdateDrag(double cursorX, double cursorY, double dt)
    {
        if (State != PetState.Dragging) return;

        double now = _elapsedSec;
        double realDt = Math.Max(0.004, now - _dragPrevTimeSec);
        double vx = (cursorX - _dragPrevX) / realDt;
        _dragSmoothVelX = _dragSmoothVelX * 0.72 + vx * 0.28;
        _dragPrevX = cursorX;
        _dragPrevTimeSec = now;

        _dragSamples.Add((now, cursorX, cursorY));
        int prune = 0;
        while (prune < _dragSamples.Count && now - _dragSamples[prune].TimeSec > 0.068)
            prune++;
        if (prune > 0)
            _dragSamples.RemoveRange(0, prune);

        _anchorX = cursorX;
        _anchorY = cursorY + CrawlHeight * 0.45;

        // Playful pendulum swing proportional to drag horizontal velocity
        _targetRotationDeg = Math.Clamp(-_dragSmoothVelX * 0.025, -32, 32);

        // Switch active monitor seamlessly if dragged onto another display
        var monitorUnderCursor = _scanner.GetMonitorForPoint((int)Math.Round(cursorX), (int)Math.Round(cursorY));
        if (monitorUnderCursor.DeviceName != _activeMonitor.DeviceName)
        {
            _activeMonitor = monitorUnderCursor;
        }
    }

    public void EndDrag(double cursorX, double cursorY)
    {
        if (State != PetState.Dragging) return;

        _activeMonitor = _scanner.GetMonitorForPoint((int)Math.Round(cursorX), (int)Math.Round(cursorY));
        _bgMonitor = _activeMonitor;
        _contour = ScanCurrentMonitorSync();

        // Compute punchy release throw velocity from recent ~68ms drag samples
        double throwVx = 0;
        double throwVy = 0;
        if (_dragSamples.Count >= 2)
        {
            var oldest = _dragSamples[0];
            double span = Math.Max(0.012, _elapsedSec - oldest.TimeSec);
            double idleTime = _elapsedSec - _dragSamples[^1].TimeSec;
            if (idleTime < 0.085)
            {
                throwVx = Math.Clamp(((cursorX - oldest.X) / span) * 1.05, -2350.0, 2350.0);
                throwVy = Math.Clamp(((cursorY - oldest.Y) / span) * 1.05, -1950.0, 1450.0);
            }
        }
        _dragSamples.Clear();

        double throwSpeed = Math.Sqrt(throwVx * throwVx + throwVy * throwVy);
        bool isFlickThrow = throwSpeed >= 300.0;

        // Gentle placement near an edge -> snap directly onto it!
        if (!isFlickThrow)
        {
            double snapRadius = Math.Max(52.0, CrawlHeight * 0.85);
            var closest = ContourBuilder.FindClosest(_contour, _anchorX, _anchorY);
            if (closest.HasValue && closest.Value.Distance <= snapRadius)
            {
                AttachTo(closest.Value.Loop, closest.Value.Segment, closest.Value.LoopDist, closest.Value.X, closest.Value.Y);
                State = PetState.Crawling;
                _squashX = 1.15;
                _squashY = 0.88;
                return;
            }
        }

        // Flick throw or mid-air drop -> launch into parabolic flight with strong inertia!
        TriggerFall(
            initialVx: isFlickThrow ? throwVx : throwVx * 0.65,
            initialVy: isFlickThrow ? throwVy : Math.Max(0, throwVy * 0.65),
            ignoreWindowFloorsSec: isFlickThrow ? 0.22 : 0.0);
    }

    public PetRenderSnapshot Tick(double dt)
    {
        dt = Math.Clamp(dt, 0.001, 0.05);
        _elapsedSec += dt;
        SyncBackgroundConfig();

        // Consume latest off-thread desktop scan snapshot without ever blocking the UI thread!
        if (_hasPendingDesktopSnapshot)
        {
            RefreshDesktopGeometryFromBg();
        }

        // Periodically evict idle decoded event clip bitmaps to keep RAM lean
        if (_elapsedSec - _lastCacheEvictSec >= 5.0)
        {
            _lastCacheEvictSec = _elapsedSec;
            _clipLibrary.EvictIdleClips(_elapsedSec, idleSeconds: 15.0, keepClipId: _activeClipId);
        }

        // Read off-thread WASAPI per-process audio filter status (zero UI-thread COM calls!)
        if (_settings.MusicDanceEnabled && State != PetState.Closing)
        {
            AudioFilterStatus sessionStatus;
            lock (_bgSync) { sessionStatus = _latestAudioStatus; }

            bool musicActive = sessionStatus.IsAudioActive;
            _isMusicPlaying = musicActive;
            _activeAudioSourceName = musicActive ? sessionStatus.ActiveProcessName : null;
            _beatSyncEngine.SetAnalysisGate(musicActive);
            LatestBeatSnapshot = _beatSyncEngine.GetSnapshot();
        }
        else
        {
            _beatSyncEngine.SetAnalysisGate(false);
            LatestBeatSnapshot = default;
            _activeAudioSourceName = null;
            _isMusicPlaying = false;
        }

        // Check thirsty schedule timer
        if (_settings.ThirstyEventEnabled &&
            !_settings.Paused &&
            !_manualHidden &&
            !_fullscreenHidden &&
            _elapsedSec >= _nextThirstySec &&
            (State == PetState.Crawling || State == PetState.MusicDancing))
        {
            _pendingThirstyOnFloor = true;
        }

        bool isClosing = State == PetState.Closing;
        bool shouldSimulate = isClosing || (!_settings.Paused && !_manualHidden && !_fullscreenHidden);

        if (shouldSimulate)
        {
            // Advance either event clip frames OR 3-frame crawl boil
            if (_activeClipId != null)
            {
                TickActiveClip(dt);
            }
            else
            {
                double activeSpeed = _settings.RandomCrawlSpeedEnabled ? _currentRandomSpeed : _settings.CrawlSpeedPxPerSec;
                double frameInterval = State switch
                {
                    PetState.Crawling => Math.Clamp(0.08 * (135.0 / Math.Max(60.0, activeSpeed)), 0.04, 0.13),
                    PetState.Falling => 0.05,
                    PetState.Dragging => 0.095,
                    PetState.Dizzy => 0.22,
                    _ => 0.08
                };
                _animAccumSec += dt;
                if (_animAccumSec >= frameInterval)
                {
                    _animAccumSec %= frameInterval;
                    _crawlFrameIndex = (_crawlFrameIndex + 1) % 3;
                }
            }

            // State-specific logic
            switch (State)
            {
                case PetState.Crawling:
                    TickCrawling(dt);
                    TryEnterFloorEventsFromCrawling();
                    break;
                case PetState.Falling:
                    TickFalling(dt);
                    break;
                case PetState.Dizzy:
                    TickDizzy(dt);
                    break;
                case PetState.Dragging:
                    _visualRotationDeg = SlewAngle(_visualRotationDeg, _targetRotationDeg, 540.0 * dt);
                    break;
                case PetState.MusicDancing:
                    TickMusicDancing(dt);
                    break;
                case PetState.Thirsty:
                    TickThirsty(dt);
                    break;
                case PetState.Startup:
                case PetState.DrinkingToast:
                case PetState.DrinkingResult:
                case PetState.Closing:
                    _visualRotationDeg = SlewAngle(_visualRotationDeg, 0.0, 720.0 * dt);
                    break;
            }
        }

        // Recover squash/stretch gently in non-dizzy, non-wriggle states
        if (State != PetState.Dizzy && !(State == PetState.Crawling && _settings.WriggleCrawlEnabled))
        {
            _squashX += (1.0 - _squashX) * Math.Min(1.0, dt * 12.0);
            _squashY += (1.0 - _squashY) * Math.Min(1.0, dt * 12.0);
        }

        if (State != PetState.Crawling)
        {
            _renderAnchorX = _anchorX;
            _renderAnchorY = _anchorY;
            _activeCornerMask = null;
        }

        double dizzyIntensity = 0;
        if (State == PetState.Dizzy)
        {
            double t = _dizzyTimerSec / DizzyDurationSec;
            dizzyIntensity = t < 0.12 ? t / 0.12 : (t > 0.85 ? (1.0 - t) / 0.15 : 1.0);
            dizzyIntensity = Math.Clamp(dizzyIntensity, 0.0, 1.0);
        }

        // Compute render dimensions based on whether playing a normalized event clip or crawl loop
        double renderW = CrawlWidth;
        double renderH = CrawlHeight;
        bool flipH = _direction < 0;

        if (_activeClipId != null)
        {
            var meta = _clipLibrary.GetMetadata(_activeClipId);
            if (meta != null)
            {
                renderH = EventStandingHeight * meta.HeightRatioToStanding;
                renderW = renderH * meta.AspectRatio;
            }
            flipH = false; // Event animations always play in their authentic authored orientation
        }

        double bottomCropRatio = (_activeClipId == null && State == PetState.Crawling)
            ? Math.Clamp(_settings.CrawlBottomCropPercent / 100.0, 0.0, 0.60)
            : 0.0;

        return new PetRenderSnapshot
        {
            AnchorX = _renderAnchorX,
            AnchorY = _renderAnchorY,
            ActiveWorkArea = _contour.WorkArea,
            RenderWidth = renderW,
            RenderHeight = renderH,
            BottomCropRatio = bottomCropRatio,
            RotationDeg = _visualRotationDeg,
            FlipHorizontal = flipH,
            SquashX = _squashX,
            SquashY = _squashY,
            CornerMask = _activeCornerMask,
            ActiveClipId = _activeClipId,
            FrameIndex = _activeClipId != null ? _clipFrameIndex : _crawlFrameIndex,
            State = State,
            DizzyIntensity = dizzyIntensity,
            DizzyPhaseRad = _dizzyTimerSec * 6.2,
            Visible = isClosing || (!_manualHidden && !_fullscreenHidden)
        };
    }

    private void TickActiveClip(double dt)
    {
        if (_activeClipId == null) return;
        var clip = _clipLibrary.GetClip(_activeClipId, _elapsedSec);
        if (clip == null || clip.Frames.Length == 0)
        {
            OnActiveClipCompleted();
            return;
        }

        // When dancing to music with BPM sync enabled & locked, drive frames directly from the PLL beat phase!
        if (State == PetState.MusicDancing &&
            _settings.BpmSyncEnabled &&
            LatestBeatSnapshot.IsBeatLocked)
        {
            _clipFrameIndex = clip.SampleFrameAtBeat(LatestBeatSnapshot.TotalBeats);
            return;
        }

        if (_clipHoldingEnd)
        {
            _clipEndHoldAccumSec += dt;
            if (_clipEndHoldAccumSec >= _clipEndHoldSec)
            {
                _clipHoldingEnd = false;
                OnActiveClipCompleted();
            }
            return;
        }

        _clipFrameAccumSec += dt;
        double frameDur = clip.GetFrameDurationSec(_clipFrameIndex);
        while (_clipFrameAccumSec >= frameDur)
        {
            _clipFrameAccumSec -= frameDur;
            _clipFrameIndex++;

            if (_clipFrameIndex >= clip.Frames.Length)
            {
                if (_clipLoops)
                {
                    _clipFrameIndex = 0;
                }
                else
                {
                    _clipFrameIndex = clip.Frames.Length - 1;
                    if (_clipEndHoldSec > 0)
                    {
                        _clipHoldingEnd = true;
                        _clipEndHoldAccumSec = _clipFrameAccumSec;
                        _clipFrameAccumSec = 0;
                        if (_clipEndHoldAccumSec >= _clipEndHoldSec)
                        {
                            _clipHoldingEnd = false;
                            OnActiveClipCompleted();
                        }
                    }
                    else
                    {
                        OnActiveClipCompleted();
                    }
                    return;
                }
            }

            frameDur = clip.GetFrameDurationSec(_clipFrameIndex);
        }
    }

    private void OnActiveClipCompleted()
    {
        switch (State)
        {
            case PetState.Startup:
                ExitClipStateTo(PetState.Crawling);
                break;

            case PetState.DrinkingToast:
            {
                bool happy = _settings.AlwaysHappyDrink || _rng.Next(2) == 0;
                string resultClip = happy ? $"drink_{_currentDrinkTier}_happy" : $"drink_{_currentDrinkTier}_sad";
                StartClipState(PetState.DrinkingResult, resultClip, loop: false, endHoldSec: 0.75);
                break;
            }

            case PetState.DrinkingResult:
                ScheduleNextThirsty();
                if (_settings.MusicDanceEnabled && _isMusicPlaying)
                {
                    EnterMusicDancing();
                }
                else
                {
                    ExitClipStateTo(PetState.Crawling);
                }
                StateChanged?.Invoke();
                break;

            case PetState.Closing:
                var cb = _onShutdownFinished;
                _onShutdownFinished = null;
                cb?.Invoke();
                break;
        }
    }

    private void TryEnterFloorEventsFromCrawling()
    {
        // Priority 1: Thirsty event (upright on Floor so drinking/toast stays right-side-up)
        if (_attachedEdgeKind == EdgeKind.Floor &&
            _pendingThirstyOnFloor &&
            _settings.ThirstyEventEnabled)
        {
            _pendingThirstyOnFloor = false;
            _thirstyStartSec = _elapsedSec;
            StartClipState(PetState.Thirsty, "thirsty", loop: true);
            StateChanged?.Invoke();
            return;
        }

        // Priority 2: Music dancing — works immediately on ANY edge (floor, left/right side walls, ceiling)
        if (_settings.MusicDanceEnabled && _isMusicPlaying)
        {
            EnterMusicDancing();
        }
    }

    private void EnterMusicDancing()
    {
        string nextClip = PickRandomMusicClip(excludeCurrent: true);
        double edgeRot = _currentSegment?.RotationDegrees ?? _targetRotationDeg;
        StartClipState(PetState.MusicDancing, nextClip, loop: true, targetRotationDeg: edgeRot);
        _nextMusicClipSwitchSec = _elapsedSec + 5.5 + _rng.NextDouble() * 5.5;
        StateChanged?.Invoke();
    }

    private void TickMusicDancing(double dt)
    {
        _visualRotationDeg = SlewAngle(_visualRotationDeg, _targetRotationDeg, 720.0 * dt);

        // Thirsty can interrupt music dancing when on a Floor edge
        if (_attachedEdgeKind == EdgeKind.Floor &&
            _pendingThirstyOnFloor &&
            _settings.ThirstyEventEnabled)
        {
            _pendingThirstyOnFloor = false;
            _thirstyStartSec = _elapsedSec;
            StartClipState(PetState.Thirsty, "thirsty", loop: true);
            StateChanged?.Invoke();
            return;
        }

        if (!_settings.MusicDanceEnabled || !_isMusicPlaying)
        {
            ExitClipStateTo(PetState.Crawling);
            StateChanged?.Invoke();
            return;
        }

        if (_elapsedSec >= _nextMusicClipSwitchSec)
        {
            string nextClip = PickRandomMusicClip(excludeCurrent: true);
            double edgeRot = _currentSegment?.RotationDegrees ?? _targetRotationDeg;
            StartClipState(PetState.MusicDancing, nextClip, loop: true, targetRotationDeg: edgeRot);
            _nextMusicClipSwitchSec = _elapsedSec + 5.5 + _rng.NextDouble() * 5.5;
        }
    }

    private void TickThirsty(double dt)
    {
        _visualRotationDeg = SlewAngle(_visualRotationDeg, 0.0, 720.0 * dt);

        if (!_settings.ThirstyEventEnabled || (_elapsedSec - _thirstyStartSec) >= ThirstyTimeoutSec)
        {
            ScheduleNextThirsty();
            if (_settings.MusicDanceEnabled && _isMusicPlaying)
            {
                EnterMusicDancing();
            }
            else
            {
                ExitClipStateTo(PetState.Crawling);
            }
            StateChanged?.Invoke();
        }
    }

    private string PickRandomMusicClip(bool excludeCurrent)
    {
        var ids = ClipLibrary.MusicClipIds;
        if (ids.Length == 1) return ids[0];

        string chosen;
        int guard = 0;
        do
        {
            chosen = ids[_rng.Next(ids.Length)];
            guard++;
        } while (excludeCurrent && chosen == _activeClipId && guard < 8);
        return chosen;
    }

    private void StartClipState(
        PetState newState,
        string clipId,
        bool loop,
        double endHoldSec = 0.0,
        double targetRotationDeg = 0.0)
    {
        State = newState;
        _activeClipId = clipId;
        _clipFrameIndex = 0;
        _clipFrameAccumSec = 0;
        _clipLoops = loop;
        _clipEndHoldSec = endHoldSec;
        _clipEndHoldAccumSec = 0;
        _clipHoldingEnd = false;
        _targetRotationDeg = targetRotationDeg;
    }

    private void ExitClipStateTo(PetState newState)
    {
        State = newState;
        _activeClipId = null;
        _clipFrameIndex = 0;
        _clipFrameAccumSec = 0;
        _clipLoops = false;
        _clipEndHoldSec = 0;
        _clipEndHoldAccumSec = 0;
        _clipHoldingEnd = false;
    }

    private DesktopContourResult ScanCurrentMonitorSync()
    {
        var workArea = DesktopWindowScanner.ToPixelRect(_activeMonitor.WorkingArea);
        bool fgOnly = _settings.BoundaryMode == CrawlBoundaryMode.ForegroundWindowAndScreen;
        var windows = _scanner.ScanVisibleWindowsOnMonitor(_activeMonitor, foregroundOnly: fgOnly);
        _motionTracker.Update(windows, _elapsedSec);

        double gapThreshold = Math.Max(22.0, VisibleCrawlHeight * 1.12);
        return ContourBuilder.Build(workArea, windows, gapThreshold);
    }

    private bool IsStandingOnEdgeState() =>
        State == PetState.Crawling ||
        State == PetState.Startup ||
        State == PetState.MusicDancing ||
        State == PetState.Thirsty ||
        State == PetState.DrinkingToast ||
        State == PetState.DrinkingResult;

    private void RefreshDesktopGeometryFromBg()
    {
        PixelRect workArea;
        List<TrackedWindow>? windows;
        bool fsHidden;
        lock (_bgSync)
        {
            if (!_hasPendingDesktopSnapshot || _pendingWindows == null)
                return;
            workArea = _pendingWorkArea;
            windows = _pendingWindows;
            fsHidden = _pendingFullscreenHidden;
            _hasPendingDesktopSnapshot = false;
        }

        if (State == PetState.Closing)
            return;

        _fullscreenHidden = _settings.HideOnFullscreen && fsHidden;

        if (State == PetState.Dragging)
            return;

        bool wasAttachedToWindow = IsStandingOnEdgeState() && _attachedHwnd != IntPtr.Zero;
        IntPtr prevHwnd = _attachedHwnd;
        EdgeKind prevEdgeKind = _attachedEdgeKind;

        _motionTracker.Update(windows, _elapsedSec);
        double gapThreshold = Math.Max(22.0, VisibleCrawlHeight * 1.12);
        _contour = ContourBuilder.Build(workArea, windows, gapThreshold);

        if (State == PetState.Falling)
            return;

        if (State == PetState.Dizzy)
        {
            if (_attachedHwnd != IntPtr.Zero)
            {
                if (!_motionTracker.IsWindowPresent(_attachedHwnd))
                {
                    TriggerFall(0, 0);
                    return;
                }
                if (_motionTracker.TryGetRectDelta(_attachedHwnd, out int dl, out int dt, out int dr, out int db))
                {
                    _anchorX += (dl + dr) * 0.5;
                    _anchorY += dt;
                }
            }
            return;
        }

        // Handle moving / closing / shaking of the window beneath her feet
        if (wasAttachedToWindow)
        {
            // 1. Window closed / minimized / hidden -> FUNNY FALL!
            // In ForegroundWindowAndScreen mode, distinguish true window close/minimize from mere focus switch.
            if (!_motionTracker.IsWindowPresent(prevHwnd))
            {
                bool fgOnly = _settings.BoundaryMode == CrawlBoundaryMode.ForegroundWindowAndScreen;
                bool genuinelyGone = !fgOnly || !_scanner.IsWindowStillOpenAndVisible(prevHwnd);
                if (genuinelyGone)
                {
                    TriggerFall(initialVx: _direction * -40.0, initialVy: -90.0);
                    return;
                }
            }

            // 2. Vigorous window shaking easter egg -> POP OFF AND FALL!
            // Ignore window-boundary landing for 450ms AND ignore the shaken window itself for the whole fall
            if (_settings.ShakeDropEnabled &&
                State != PetState.DrinkingToast &&
                State != PetState.DrinkingResult &&
                _motionTracker.TryConsumeShakeEvent(prevHwnd, _elapsedSec, out double throwVx))
            {
                TriggerFall(
                    initialVx: throwVx,
                    initialVy: -260.0,
                    ignoreWindowFloorsSec: 0.45,
                    ignoreHwnd: prevHwnd);
                return;
            }

            // 3. Window moved/resized -> carry the pet along the exact edge she's standing on
            if (_motionTracker.TryGetRectDelta(prevHwnd, out int dl, out int dtop, out int dr, out int db))
            {
                switch (prevEdgeKind)
                {
                    case EdgeKind.Floor:
                        _anchorX += (dl + dr) * 0.5;
                        _anchorY += dtop;
                        break;
                    case EdgeKind.Ceiling:
                        _anchorX += (dl + dr) * 0.5;
                        _anchorY += db;
                        break;
                    case EdgeKind.RightWall:
                        _anchorX += dr;
                        _anchorY += (dtop + db) * 0.5;
                        break;
                    case EdgeKind.LeftWall:
                        _anchorX += dl;
                        _anchorY += (dtop + db) * 0.5;
                        break;
                }
            }
        }

        // Re-project onto refreshed contour loops
        var closest = ContourBuilder.FindClosest(_contour, _anchorX, _anchorY, prevHwnd, prevEdgeKind);
        if (!closest.HasValue)
            return;

        if (wasAttachedToWindow &&
            _motionTracker.IsWindowPresent(prevHwnd) &&
            closest.Value.Distance > Math.Max(85.0, CrawlHeight * 1.25))
        {
            TriggerFall(initialVx: 0, initialVy: -60.0);
            return;
        }

        AttachTo(closest.Value.Loop, closest.Value.Segment, closest.Value.LoopDist, closest.Value.X, closest.Value.Y);
        if (State != PetState.Crawling && State != PetState.MusicDancing)
        {
            _targetRotationDeg = 0;
        }
    }

    private void TickCrawling(double dt)
    {
        if (_currentLoop == null || _currentLoop.TotalLength <= 1e-3)
            return;

        if (_settings.RandomTurnaround && _elapsedSec >= _nextRandomTurnSec)
        {
            _direction = -_direction;
            ScheduleNextRandomTurn();
        }

        // Random crawl speed mode (20 ~ 600 px/s with smooth acceleration transitions)
        double baseSpeed;
        if (_settings.RandomCrawlSpeedEnabled)
        {
            if (_elapsedSec >= _nextRandomSpeedSec)
            {
                ScheduleNextRandomSpeed(immediate: false);
            }
            _currentRandomSpeed += (_targetRandomSpeed - _currentRandomSpeed) * Math.Min(1.0, dt * 2.4);
            baseSpeed = _currentRandomSpeed;
        }
        else
        {
            baseSpeed = _settings.CrawlSpeedPxPerSec;
            _currentRandomSpeed = baseSpeed;
            _targetRandomSpeed = baseSpeed;
        }

        // Inchworm / wriggle crawl deformation (frequency decoupled from crawl speed)
        double speedMultiplier = 1.0;
        if (_settings.WriggleCrawlEnabled)
        {
            double amp = Math.Clamp(_settings.WriggleAmplitudePercent / 100.0, 0.10, 1.0);
            double wriggleHz = Math.Clamp(_settings.WriggleFrequencyHz, 0.5, 5.0);
            _wrigglePhaseRad = (_wrigglePhaseRad + dt * wriggleHz * Math.PI * 2.0) % (Math.PI * 2.0);

            // sin(phase): -1 = wide flat squash, +1 = tall narrow stretch
            double s = Math.Sin(_wrigglePhaseRad);
            _squashY = Math.Pow(1.0 + 0.42 * amp, s);
            _squashX = Math.Pow(1.0 + 0.34 * amp, -s);

            // Surge forward as she extends from flat to tall (mean over cycle = 1.0x)
            speedMultiplier = 1.0 + (0.42 * amp) * Math.Cos(_wrigglePhaseRad);
        }

        double step = baseSpeed * speedMultiplier * dt * _direction;
        double nextDist = _currentLoop.WrapDistance(_loopDistance + step);

        // Concave corner smooth early-turn check so she doesn't bury her face inside an inner corner wall
        var (_, segIdx, localDist, _, _) = _currentLoop.SampleAt(nextDist);
        var seg = _currentLoop.Segments[segIdx];
        int nSegs = _currentLoop.Segments.Count;

        if (nSegs >= 2)
        {
            int nextSegIdx = _direction > 0 ? (segIdx + 1) % nSegs : (segIdx - 1 + nSegs) % nSegs;
            var nextSeg = _currentLoop.Segments[nextSegIdx];

            if (nextSeg.Kind != seg.Kind)
            {
                var (tx, ty) = seg.ForwardTangent;
                double ux = tx * _direction;
                double uy = ty * _direction;
                var (nnx, nny) = nextSeg.InwardNormal;

                bool isConcave = (ux * nnx + uy * nny) < -0.5;
                if (isConcave)
                {
                    double distToCorner = _direction > 0 ? (seg.Length - localDist) : localDist;
                    double cornerMargin = Math.Min(VisibleCrawlHeight * 0.44, Math.Min(seg.Length, nextSeg.Length) * 0.38);

                    if (distToCorner <= cornerMargin)
                    {
                        nextDist = _direction > 0
                            ? _currentLoop.WrapDistance(nextSeg.LoopStartDist + cornerMargin)
                            : _currentLoop.WrapDistance(nextSeg.LoopStartDist + nextSeg.Length - cornerMargin);
                    }
                }
            }
        }

        var (newSeg, newSegIdx, newLocalDist, x, y) = _currentLoop.SampleAt(nextDist);
        _loopDistance = nextDist;
        _currentSegment = newSeg;
        _attachedHwnd = newSeg.OwnerHwnd;
        _attachedEdgeKind = newSeg.Kind;
        _anchorX = x;
        _anchorY = y;
        _targetRotationDeg = newSeg.RotationDegrees;

        // Protruding convex corner tuck-in (optional):
        // Hide the flat bottom edge smoothly inside the window corner while her head hugs the outside!
        if (_settings.CornerTuckEnabled &&
            TryComputeConvexCornerPose(newSeg, newSegIdx, newLocalDist, out double rx, out double ry, out double cornerRot, out var mask))
        {
            _renderAnchorX = rx;
            _renderAnchorY = ry;
            _visualRotationDeg = cornerRot;
            _activeCornerMask = mask;
        }
        else
        {
            _renderAnchorX = x;
            _renderAnchorY = y;
            _activeCornerMask = null;
            _visualRotationDeg = SlewAngle(_visualRotationDeg, _targetRotationDeg, 720.0 * dt);
        }
    }

    private bool TryComputeConvexCornerPose(
        BoundarySegment seg,
        int segIdx,
        double localDist,
        out double renderX,
        out double renderY,
        out double rotationDeg,
        out ConvexCornerMask mask)
    {
        renderX = _anchorX;
        renderY = _anchorY;
        rotationDeg = seg.RotationDegrees;
        mask = default;

        if (_currentLoop == null || _currentLoop.Segments.Count < 2)
            return false;

        var segs = _currentLoop.Segments;
        int n = segs.Count;
        double baseHalfW = CrawlWidth * 0.44 * Math.Max(0.85, _squashX);

        // 1. Check approaching EXIT convex corner (t in 0 .. 0.5)
        int exitSegIdx = _direction > 0 ? (segIdx + 1) % n : (segIdx - 1 + n) % n;
        var exitSeg = segs[exitSegIdx];
        if (exitSeg.Kind != seg.Kind)
        {
            var (tx, ty) = seg.ForwardTangent;
            double ux = tx * _direction;
            double uy = ty * _direction;
            var (nxB, nyB) = exitSeg.InwardNormal;

            if (ux * nxB + uy * nyB > 0.5) // Convex!
            {
                double distToExit = _direction > 0 ? (seg.Length - localDist) : localDist;
                double r = Math.Min(baseHalfW, Math.Min(seg.Length, exitSeg.Length) * 0.45);
                if (r > 4.0 && distToExit < r)
                {
                    double t = (r - distToExit) / (2.0 * r); // [0, 0.5]
                    double vx = _direction > 0 ? seg.X2 : seg.X1;
                    double vy = _direction > 0 ? seg.Y2 : seg.Y1;
                    ComputeConvexArc(vx, vy, r, t, seg, exitSeg, out renderX, out renderY, out rotationDeg, out mask);
                    return true;
                }
            }
        }

        // 2. Check leaving ENTRY convex corner (t in 0.5 .. 1.0)
        int entrySegIdx = _direction > 0 ? (segIdx - 1 + n) % n : (segIdx + 1) % n;
        var entrySeg = segs[entrySegIdx];
        if (entrySeg.Kind != seg.Kind)
        {
            var (ptx, pty) = entrySeg.ForwardTangent;
            double pux = ptx * _direction;
            double puy = pty * _direction;
            var (nxB, nyB) = seg.InwardNormal;

            if (pux * nxB + puy * nyB > 0.5) // Convex!
            {
                double distFromEntry = _direction > 0 ? localDist : (seg.Length - localDist);
                double r = Math.Min(baseHalfW, Math.Min(entrySeg.Length, seg.Length) * 0.45);
                if (r > 4.0 && distFromEntry < r)
                {
                    double t = (r + distFromEntry) / (2.0 * r); // [0.5, 1.0]
                    double vx = _direction > 0 ? seg.X1 : seg.X2;
                    double vy = _direction > 0 ? seg.Y1 : seg.Y2;
                    ComputeConvexArc(vx, vy, r, t, entrySeg, seg, out renderX, out renderY, out rotationDeg, out mask);
                    return true;
                }
            }
        }

        return false;
    }

    private static void ComputeConvexArc(
        double vx,
        double vy,
        double r,
        double t,
        BoundarySegment segA,
        BoundarySegment segB,
        out double renderX,
        out double renderY,
        out double rotationDeg,
        out ConvexCornerMask mask)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        double phi = t * (Math.PI * 0.5);
        var (nxA, nyA) = segA.InwardNormal;
        var (nxB, nyB) = segB.InwardNormal;

        // Trammel / sliding-chord path:
        // At phi=0 -> V - r*nB (on segA); at phi=pi/2 -> V - r*nA (on segB);
        // Throughout phi in (0, pi/2), both endpoints of the flat base slide strictly along segA & segB
        // while the flat base itself stays tucked inside the solid corner!
        renderX = vx - r * Math.Cos(phi) * nxB - r * Math.Sin(phi) * nxA;
        renderY = vy - r * Math.Cos(phi) * nyB - r * Math.Sin(phi) * nyA;

        double rotA = segA.RotationDegrees;
        double rotB = segB.RotationDegrees;
        double delta = ((rotB - rotA + 540.0) % 360.0) - 180.0;
        rotationDeg = NormalizeAngle(rotA + delta * t);

        mask = new ConvexCornerMask(vx, vy, -(nxA + nxB), -(nyA + nyB));
    }

    private void TriggerFall(
        double initialVx,
        double initialVy,
        double ignoreWindowFloorsSec = 0.0,
        IntPtr ignoreHwnd = default)
    {
        ExitClipStateTo(PetState.Falling);
        _attachedHwnd = IntPtr.Zero;
        _velX = initialVx;
        _velY = initialVy;
        double spinSign = Math.Abs(initialVx) > 60 ? Math.Sign(initialVx) : (_direction >= 0 ? -1 : 1);
        double spinMag = Math.Clamp(380.0 + Math.Abs(initialVx) * 0.45, 380.0, 960.0);
        _angularVelDeg = spinSign * spinMag;
        _squashX = 0.92;
        _squashY = 1.12;
        _fallIgnoreWindowFloorsUntilSec = _elapsedSec + ignoreWindowFloorsSec;
        _fallIgnoreHwnd = ignoreHwnd;
    }

    private void TickFalling(double dt)
    {
        const double gravity = 2200.0;
        double prevY = _anchorY;

        _velY += gravity * dt;
        // Natural light air drag for a crisp parabolic throw
        _velX *= Math.Pow(0.70, dt);
        _anchorX += _velX * dt;
        _anchorY += _velY * dt;
        _visualRotationDeg = NormalizeAngle(_visualRotationDeg + _angularVelDeg * dt);

        var wa = _contour.WorkArea;
        double halfW = CrawlWidth * 0.5;
        if (_anchorX < wa.Left + halfW)
        {
            _anchorX = wa.Left + halfW;
            _velX = Math.Abs(_velX) * 0.62;
            _angularVelDeg = -_angularVelDeg * 0.85;
        }
        else if (_anchorX > wa.Right - halfW)
        {
            _anchorX = wa.Right - halfW;
            _velX = -Math.Abs(_velX) * 0.62;
            _angularVelDeg = -_angularVelDeg * 0.85;
        }

        // Ceiling rebound when flung upward!
        if (_anchorY < wa.Top + CrawlHeight)
        {
            _anchorY = wa.Top + CrawlHeight;
            if (_velY < 0)
            {
                _velY = Math.Abs(_velY) * 0.48;
            }
        }

        if (_velY > 0)
        {
            bool ignoreWindowFloors = _elapsedSec < _fallIgnoreWindowFloorsUntilSec;
            var (floorY, loop, seg, loopDist) = ContourBuilder.FindLandingFloorBelow(
                _contour,
                _anchorX,
                prevY,
                ignoreWindowFloors: ignoreWindowFloors,
                ignoreHwnd: _fallIgnoreHwnd);
            if (_anchorY >= floorY)
            {
                _anchorY = floorY;
                _velX = 0;
                _velY = 0;
                _visualRotationDeg = 0;
                _targetRotationDeg = 0;
                _dizzyTimerSec = 0;
                _fallIgnoreHwnd = IntPtr.Zero;
                _fallIgnoreWindowFloorsUntilSec = 0;
                State = PetState.Dizzy;

                if (loop != null && seg != null)
                {
                    _currentLoop = loop;
                    _currentSegment = seg;
                    _loopDistance = loopDist;
                    _attachedHwnd = seg.OwnerHwnd;
                    _attachedEdgeKind = seg.Kind;
                    _landingAttachedToFloor = true;
                }
                else
                {
                    _attachedHwnd = IntPtr.Zero;
                    _landingAttachedToFloor = false;
                }
            }
        }
    }

    private void TickDizzy(double dt)
    {
        _dizzyTimerSec += dt;
        double t = _dizzyTimerSec;

        if (t < 0.35)
        {
            double decay = Math.Exp(-t * 10.5);
            double wave = Math.Cos(t * 26.0);
            _squashX = 1.0 + 0.38 * decay * wave;
            _squashY = 1.0 - 0.42 * decay * wave;
        }
        else if (t > DizzyDurationSec - 0.18)
        {
            double wake = (t - (DizzyDurationSec - 0.18)) / 0.18;
            double pop = Math.Sin(wake * Math.PI);
            _squashX = 1.0 - 0.10 * pop;
            _squashY = 1.0 + 0.14 * pop;
        }
        else
        {
            _squashX = 1.0;
            _squashY = 1.0;
        }

        double swayFade = Math.Clamp(1.0 - Math.Max(0, t - 1.15) / 0.5, 0.0, 1.0);
        _visualRotationDeg = Math.Sin(t * 9.5) * 11.0 * swayFade;

        if (_dizzyTimerSec >= DizzyDurationSec)
        {
            _squashX = 1.0;
            _squashY = 1.0;
            _visualRotationDeg = 0;
            State = PetState.Crawling;

            var closest = ContourBuilder.FindClosest(_contour, _anchorX, _anchorY, _attachedHwnd, EdgeKind.Floor);
            if (closest.HasValue)
            {
                AttachTo(closest.Value.Loop, closest.Value.Segment, closest.Value.LoopDist, closest.Value.X, closest.Value.Y);
            }
            else if (!_landingAttachedToFloor)
            {
                SpawnAtRandomEdge();
            }

            ScheduleNextRandomTurn();
        }
    }

    private void EnsureOnFloorForEvent()
    {
        if (_attachedEdgeKind == EdgeKind.Floor && State != PetState.Falling && State != PetState.Dragging)
        {
            _visualRotationDeg = 0;
            _targetRotationDeg = 0;
            return;
        }

        _contour = ScanCurrentMonitorSync();
        var (floorY, loop, seg, loopDist) = ContourBuilder.FindLandingFloorBelow(_contour, _anchorX, _anchorY);
        if (loop != null && seg != null)
        {
            AttachTo(loop, seg, loopDist, Math.Clamp(_anchorX, Math.Min(seg.X1, seg.X2), Math.Max(seg.X1, seg.X2)), floorY);
        }
        else
        {
            SpawnAtRandomFloorEdge();
        }
        _visualRotationDeg = 0;
        _targetRotationDeg = 0;
    }

    private void SpawnAtRandomFloorEdge()
    {
        var floorSegs = new List<(BoundaryLoop Loop, BoundarySegment Seg)>();
        foreach (var loop in _contour.Loops)
        {
            foreach (var seg in loop.Segments)
            {
                if (seg.Kind == EdgeKind.Floor && seg.Length >= CrawlWidth)
                    floorSegs.Add((loop, seg));
            }
        }

        if (floorSegs.Count == 0)
        {
            SpawnAtRandomEdge();
            return;
        }

        double totalLen = floorSegs.Sum(x => x.Seg.Length);
        double pick = _rng.NextDouble() * totalLen;
        var chosen = floorSegs[0];
        foreach (var item in floorSegs)
        {
            if (pick <= item.Seg.Length)
            {
                chosen = item;
                break;
            }
            pick -= item.Seg.Length;
        }

        double margin = Math.Min(chosen.Seg.Length * 0.25, EventStandingHeight * 0.6);
        double local = margin + _rng.NextDouble() * Math.Max(1.0, chosen.Seg.Length - margin * 2);
        double loopDist = chosen.Seg.LoopStartDist + local;
        var (x, y) = chosen.Seg.PointAt(chosen.Seg.Length > 1e-6 ? local / chosen.Seg.Length : 0.5);
        _direction = _rng.Next(2) == 0 ? 1 : -1;
        AttachTo(chosen.Loop, chosen.Seg, loopDist, x, y);
        _visualRotationDeg = 0;
    }

    private void SpawnAtRandomEdge()
    {
        if (_contour.Loops.Count == 0)
            return;

        double totalPerimeter = _contour.Loops.Sum(l => l.TotalLength);
        double pick = _rng.NextDouble() * totalPerimeter;
        BoundaryLoop chosen = _contour.Loops[0];
        foreach (var loop in _contour.Loops)
        {
            if (pick <= loop.TotalLength)
            {
                chosen = loop;
                break;
            }
            pick -= loop.TotalLength;
        }

        double dist = _rng.NextDouble() * chosen.TotalLength;
        var (seg, _, _, x, y) = chosen.SampleAt(dist);
        _direction = _rng.Next(2) == 0 ? 1 : -1;
        AttachTo(chosen, seg, dist, x, y);
        _visualRotationDeg = seg.RotationDegrees;
    }

    private void AttachTo(BoundaryLoop loop, BoundarySegment seg, double loopDist, double x, double y)
    {
        _currentLoop = loop;
        _currentSegment = seg;
        _loopDistance = loopDist;
        _attachedHwnd = seg.OwnerHwnd;
        _attachedEdgeKind = seg.Kind;
        bool moved = Math.Abs(_anchorX - x) > 1.0 || Math.Abs(_anchorY - y) > 1.0;
        _anchorX = x;
        _anchorY = y;
        if (moved || !_activeCornerMask.HasValue)
        {
            _renderAnchorX = x;
            _renderAnchorY = y;
            _activeCornerMask = null;
        }
        _targetRotationDeg = seg.RotationDegrees;
    }

    private void ScheduleNextRandomTurn()
    {
        _nextRandomTurnSec = _elapsedSec + 12.0 + _rng.NextDouble() * 20.0;
    }

    private void ScheduleNextRandomSpeed(bool immediate)
    {
        _targetRandomSpeed = 20.0 + _rng.NextDouble() * 580.0;
        if (immediate)
            _currentRandomSpeed = _targetRandomSpeed;
        _nextRandomSpeedSec = _elapsedSec + 3.5 + _rng.NextDouble() * 6.5;
    }

    public void ScheduleNextThirsty()
    {
        double minSec = _settings.ThirstyMinMinutes * 60.0;
        double maxSec = _settings.ThirstyMaxMinutes * 60.0;
        _nextThirstySec = _elapsedSec + minSec + _rng.NextDouble() * Math.Max(0, maxSec - minSec);
    }

    private static double NormalizeAngle(double deg)
    {
        double m = deg % 360.0;
        return m < 0 ? m + 360.0 : m;
    }

    private static double SlewAngle(double currentDeg, double targetDeg, double maxStepDeg)
    {
        double diff = ((targetDeg - currentDeg + 540.0) % 360.0) - 180.0;
        if (Math.Abs(diff) <= maxStepDeg)
            return NormalizeAngle(targetDeg);
        return NormalizeAngle(currentDeg + Math.Sign(diff) * maxStepDeg);
    }
}
