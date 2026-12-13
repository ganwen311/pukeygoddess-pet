using System.IO;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace FxePet.Core;

public sealed class ClipMetadata
{
    public string Id { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public int FrameWidth { get; set; }
    public int FrameHeight { get; set; }
    public int Cols { get; set; }
    public int FrameCount { get; set; }
    public int[] DurationsMs { get; set; } = Array.Empty<int>();
    public double HeightRatioToStanding { get; set; } = 1.0;
    public int BeatsPerCycle { get; set; } = 1;
    public int AccentFrameIndex { get; set; } = 0;

    public double AspectRatio => FrameHeight > 0 ? (double)FrameWidth / FrameHeight : 1.0;
}

public sealed class LoadedClip
{
    public ClipMetadata Meta { get; }
    public Avalonia.Media.IImage[] Frames { get; }
    private readonly double[] _cumNormEnd;
    private readonly double _accentNormStart;

    public LoadedClip(ClipMetadata meta, Avalonia.Media.IImage[] frames)
    {
        Meta = meta;
        Frames = frames;

        int n = Math.Max(1, frames.Length);
        _cumNormEnd = new double[n];
        double totalMs = 0;
        for (int i = 0; i < n; i++)
        {
            int ms = (meta.DurationsMs.Length > i && meta.DurationsMs[i] > 0) ? meta.DurationsMs[i] : 80;
            totalMs += ms;
            _cumNormEnd[i] = totalMs;
        }
        for (int i = 0; i < n; i++)
            _cumNormEnd[i] /= Math.Max(1.0, totalMs);

        int accentIdx = Math.Clamp(meta.AccentFrameIndex, 0, n - 1);
        _accentNormStart = accentIdx == 0 ? 0.0 : _cumNormEnd[accentIdx - 1];
    }

    public double GetFrameDurationSec(int frameIndex)
    {
        if (Meta.DurationsMs.Length == 0) return 0.08;
        int ms = Meta.DurationsMs[Math.Clamp(frameIndex, 0, Meta.DurationsMs.Length - 1)];
        return Math.Max(0.03, ms / 1000.0);
    }

    /// <summary>
    /// Maps a continuous beat clock (integer values = exact downbeats) to the matching animation frame,
    /// aligning AccentFrameIndex directly with downbeats while preserving relative frame timing weights.
    /// </summary>
    public int SampleFrameAtBeat(double totalBeats)
    {
        int n = Frames.Length;
        if (n <= 1) return 0;

        int beatsPerCycle = Math.Max(1, Meta.BeatsPerCycle);
        double cyclePos = (totalBeats / beatsPerCycle) % 1.0;
        if (cyclePos < 0) cyclePos += 1.0;

        double normTime = (cyclePos + _accentNormStart) % 1.0;
        for (int i = 0; i < n; i++)
        {
            if (normTime < _cumNormEnd[i])
                return i;
        }
        return n - 1;
    }
}

/// <summary>
/// Loads pre-normalized event animation sprite sheets and per-frame timing metadata from embedded resources.
/// Clips are lazy-decoded on first play and cached as immutable Bitmaps for instant zero-allocation rendering.
/// </summary>
public sealed class ClipLibrary
{
    private sealed class CachedClipEntry
    {
        public required LoadedClip Clip { get; init; }
        public double LastUsedSec { get; set; }
    }

    private readonly Dictionary<string, ClipMetadata> _metadata;
    private readonly Dictionary<string, CachedClipEntry> _cache = new();

    public static readonly string[] MusicClipIds = { "jump_1", "jump_2", "shake_1", "shake_2", "shake_3" };

    private static Uri AssetUri(string relative) =>
        new($"avares://{typeof(ClipLibrary).Assembly.GetName().Name}/{relative}", UriKind.Absolute);

    public ClipLibrary()
    {
        try
        {
            using var stream = AssetLoader.Open(AssetUri("Assets/Clips/clips.json"));
            using var reader = new StreamReader(stream);
            string json = reader.ReadToEnd();
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            _metadata = JsonSerializer.Deserialize<Dictionary<string, ClipMetadata>>(json, options)
                        ?? new Dictionary<string, ClipMetadata>();
        }
        catch
        {
            _metadata = new Dictionary<string, ClipMetadata>();
        }
    }

    public bool HasClip(string clipId) => _metadata.ContainsKey(clipId);

    public ClipMetadata? GetMetadata(string clipId) =>
        _metadata.TryGetValue(clipId, out var meta) ? meta : null;

    public LoadedClip? GetClip(string clipId, double nowSec = -1.0)
    {
        if (_cache.TryGetValue(clipId, out var existing))
        {
            if (nowSec >= 0) existing.LastUsedSec = nowSec;
            return existing.Clip;
        }

        if (!_metadata.TryGetValue(clipId, out var meta))
            return null;

        try
        {
            using var sheetStream = AssetLoader.Open(AssetUri($"Assets/Clips/{clipId}.png"));
            var sheet = new Bitmap(sheetStream);

            int count = Math.Max(1, meta.FrameCount);
            int cols = Math.Max(1, meta.Cols);
            int fw = meta.FrameWidth;
            int fh = meta.FrameHeight;

            var frames = new Avalonia.Media.IImage[count];
            for (int i = 0; i < count; i++)
            {
                int r = i / cols;
                int c = i % cols;
                frames[i] = new CroppedBitmap(sheet, new Avalonia.PixelRect(c * fw, r * fh, fw, fh));
            }

            var loaded = new LoadedClip(meta, frames);
            _cache[clipId] = new CachedClipEntry
            {
                Clip = loaded,
                LastUsedSec = nowSec >= 0 ? nowSec : 0.0
            };
            return loaded;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Releases decoded event sprite sheets that haven't been used for idleSeconds,
    /// keeping steady-state RAM footprint low during normal crawling.
    /// </summary>
    public void EvictIdleClips(double nowSec, double idleSeconds, string? keepClipId)
    {
        if (_cache.Count == 0) return;

        List<string>? toRemove = null;
        foreach (var kv in _cache)
        {
            if (kv.Key == keepClipId)
            {
                kv.Value.LastUsedSec = nowSec;
                continue;
            }
            if (nowSec - kv.Value.LastUsedSec >= idleSeconds)
            {
                toRemove ??= new List<string>(4);
                toRemove.Add(kv.Key);
            }
        }

        if (toRemove != null && toRemove.Count > 0)
        {
            foreach (var id in toRemove)
                _cache.Remove(id);

            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }
    }
}

