using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GPUVoiceWpf;

/// <summary>Explicit editing mode used by validation and the video UI.</summary>
public enum VideoPlacementMode
{
    Unplaced,
    PerCue,
    WholeNarration
}

public enum VideoMediaAssetKind { Video, Image, Audio }

public sealed record VideoMediaAsset(string Id, string Path, VideoMediaAssetKind Kind, int DurationMs = 0)
{
    public string DisplayLabel => System.IO.Path.GetFileName(Path);
}

public static class VideoWorkflowState
{
    public static VideoPlacementMode ResolveMode(bool wholeNarration, int placementCount) =>
        placementCount > 0 ? VideoPlacementMode.PerCue :
        wholeNarration ? VideoPlacementMode.WholeNarration : VideoPlacementMode.Unplaced;

    public static bool CanRender(VideoPlacementMode mode) => mode != VideoPlacementMode.Unplaced;

    public static string Explain(VideoPlacementMode mode) => mode switch
    {
        VideoPlacementMode.PerCue => "Đang đặt từng câu vào cảnh.",
        VideoPlacementMode.WholeNarration => "Đang đặt cả bài theo mốc bắt đầu.",
        _ => "Chưa đặt lời vào video. Hãy chọn câu hoặc đặt cả bài trước khi xem trước/xuất."
    };
}

public sealed record MediaFileFingerprint(string FullPath, long Length, long LastWriteUtcTicks)
{
    public static MediaFileFingerprint Capture(string path)
    {
        string full = Path.GetFullPath(path);
        FileInfo info = new(full);
        return new(full, info.Length, info.LastWriteTimeUtc.Ticks);
    }

    public bool Matches(string path)
    {
        try
        {
            MediaFileFingerprint current = Capture(path);
            return string.Equals(FullPath, current.FullPath, StringComparison.OrdinalIgnoreCase)
                && Length == current.Length && LastWriteUtcTicks == current.LastWriteUtcTicks;
        }
        catch { return false; }
    }
}

public static class VideoCacheKeyBuilder
{
    public const string PipelineVersion = "video-pipeline-0.14.0";

    public static string Build(VideoRenderSettings settings, bool preview)
    {
        var files = new List<string> { settings.VideoPath };
        if (settings.MediaAssets is { Count: > 1 }) files.AddRange(settings.MediaAssets.Select(x => x.Path));
        if (settings.VoiceClips is { Count: > 0 }) files.AddRange(settings.VoiceClips.Select(x => x.AudioPath));
        else files.Add(settings.VoicePath);
        if (!string.IsNullOrWhiteSpace(settings.MusicPath)) files.Add(settings.MusicPath);

        var stamps = files.Select(path =>
        {
            try
            {
                MediaFileFingerprint f = MediaFileFingerprint.Capture(path);
                return $"{f.FullPath}|{f.Length}|{f.LastWriteUtcTicks}";
            }
            catch { return $"{Path.GetFullPath(path)}|missing"; }
        }).ToArray();
        string payload = JsonSerializer.Serialize(new { Version = PipelineVersion, Preview = preview, Settings = settings, Inputs = stamps });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
}

public static class VideoExportGuard
{
    public static void ThrowIfOutputIsInput(VideoRenderSettings settings, string outputPath)
    {
        string output = Path.GetFullPath(outputPath);
        var inputs = new List<string> { settings.VideoPath, settings.VoicePath };
        if (settings.MediaAssets is { Count: > 1 }) inputs.AddRange(settings.MediaAssets.Select(x => x.Path));
        if (settings.VoiceClips is { Count: > 0 }) inputs.AddRange(settings.VoiceClips.Select(x => x.AudioPath));
        if (!string.IsNullOrWhiteSpace(settings.MusicPath)) inputs.Add(settings.MusicPath);
        if (inputs.Any(path => string.Equals(output, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Output không được trùng video hoặc WAV nguồn. Hãy chọn một tên file khác.");
    }
}

public sealed class BoundedUndoRedo<T>
{
    private readonly int _capacity;
    private readonly List<T> _undo = new();
    private readonly List<T> _redo = new();

    public BoundedUndoRedo(int capacity = 50) => _capacity = Math.Max(1, capacity);
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    public void Clear() { _undo.Clear(); _redo.Clear(); }

    public void Record(T state)
    {
        _undo.Add(state);
        if (_undo.Count > _capacity) _undo.RemoveAt(0);
        _redo.Clear();
    }

    public bool TryUndo(T current, out T previous)
    {
        if (_undo.Count == 0) { previous = current; return false; }
        _redo.Add(current);
        previous = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        return true;
    }

    public bool TryRedo(T current, out T next)
    {
        if (_redo.Count == 0) { next = current; return false; }
        _undo.Add(current);
        next = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        return true;
    }
}

public sealed record VideoUndoState(
    IReadOnlyList<VideoSceneState> Scenes,
    bool WholeNarrationMode,
    int VoiceStartMs,
    bool KeepOriginalAudio,
    bool DuckOriginalAudio,
    double OriginalVolume,
    double VoiceVolume,
    IReadOnlyList<VideoTimelineMarker>? Markers = null,
    double TimelineZoom = 1.0,
    int TimelinePanMs = 0,
    IReadOnlyList<VideoMediaAsset>? MediaAssets = null,
    string? MusicPath = null,
    IReadOnlyList<VideoCaptionCue>? Captions = null);

/// <summary>Stable timeline marker kept in the named video project.</summary>
public sealed record VideoTimelineMarker(string Id, string Label, int TimeMs, string Color = "#35C4D8");

public static class VideoTimelineMath
{
    public const double MinZoom = 0.25;
    public const double MaxZoom = 8.0;

    public static double ClampZoom(double zoom) =>
        double.IsFinite(zoom) ? Math.Clamp(zoom, MinZoom, MaxZoom) : 1.0;

    public static int ClampPan(int panMs, int durationMs, double zoom)
    {
        int visibleMs = Math.Max(1, (int)Math.Round(durationMs / ClampZoom(zoom)));
        return Math.Clamp(panMs, 0, Math.Max(0, durationMs - visibleMs));
    }

    public static double TimeToX(int timeMs, int durationMs, double width, double zoom, int panMs)
    {
        if (durationMs <= 0 || width <= 0) return 0;
        double visibleMs = durationMs / ClampZoom(zoom);
        int clampedPan = ClampPan(panMs, durationMs, zoom);
        return Math.Clamp((timeMs - clampedPan) / visibleMs * width, 0, width);
    }

    public static int XToTime(double x, double width, int durationMs, double zoom, int panMs)
    {
        if (durationMs <= 0 || width <= 0) return 0;
        double visibleMs = durationMs / ClampZoom(zoom);
        int clampedPan = ClampPan(panMs, durationMs, zoom);
        return Math.Clamp(clampedPan + (int)Math.Round(Math.Clamp(x / width, 0, 1) * visibleMs), 0, durationMs);
    }

    public static int Snap(int timeMs, IEnumerable<int> points, int thresholdMs = 120)
    {
        int nearest = points.Where(x => x >= 0).OrderBy(x => Math.Abs(x - timeMs)).FirstOrDefault(int.MinValue);
        return nearest != int.MinValue && Math.Abs(nearest - timeMs) <= Math.Max(0, thresholdMs) ? nearest : timeMs;
    }
}

public readonly record struct VideoPreviewRange(int StartMs, int DurationMs)
{
    public int EndMs => StartMs + DurationMs;
}

public static class VideoPreviewRangePlanner
{
    public const int DefaultDurationMs = 6000;
    public const int MinimumDurationMs = 3000;
    public const int MaximumDurationMs = 10000;

    public static VideoPreviewRange Plan(int requestedStartMs, int requestedEndMs, int sourceDurationMs)
    {
        int total = Math.Max(1, sourceDurationMs);
        int start = Math.Clamp(requestedStartMs, 0, total - 1);
        int end = requestedEndMs > start ? Math.Clamp(requestedEndMs, start + 1, total) : start + DefaultDurationMs;
        int duration = Math.Clamp(end - start, 1, MaximumDurationMs);
        if (duration < MinimumDurationMs)
        {
            int desired = Math.Min(MinimumDurationMs, total);
            int centeredStart = Math.Clamp(start - (desired - duration) / 2, 0, Math.Max(0, total - desired));
            start = centeredStart;
            duration = Math.Min(desired, total - start);
        }
        if (start + duration > total) start = Math.Max(0, total - duration);
        return new(start, Math.Max(1, Math.Min(duration, total - start)));
    }
}

public sealed record VideoSubtitleCue(int Number, int StartMs, int EndMs, string Text);
public sealed record VideoSubtitleTiming(TimeSpan Start, TimeSpan Duration, string Text);

/// <summary>Editable caption cue. The Id is stable across edits and project round-trips.</summary>
public sealed record VideoCaptionCue(string Id, int CueIndex, int StartMs, int DurationMs, string Text, string Tag = "")
{
    public int EndMs => StartMs + DurationMs;
    public string RangeLabel => $"{FormatMs(StartMs)} → {FormatMs(EndMs)}";
    public string DisplayText => string.IsNullOrWhiteSpace(Tag) ? Text : $"[{Tag}] {Text}";

    private static string FormatMs(int value)
    {
        TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0, value));
        return $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";
    }
}

public static class VideoSubtitleExporter
{
    private static readonly Regex ControlTag = new(
        @"\[(?:neutral|whisper(?:ing)?|thì thầm|excited|hào hứng|phấn khích|happy|playful|vui|tinh nghịch|giggle(?:s)?|laugh(?:s(?: softly)?)?|laughter|cười|cuoi|sigh|thở[ _-]?dài|tho[ _-]?dai|dramatic|sad|buồn|kịch tính|confident|sarcastic|serious|tự tin|mỉa mai|nghiêm túc|angry|giận|calm|nhẹ nhàng|bình tĩnh)\]|<(?:cười|cuoi|thở[ _-]?dài|tho[ _-]?dai|laughter|sigh)>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SrtBlock = new(
        @"(?ms)^\s*(?<number>\d+)\s*\r?\n(?<start>\d{1,3}:\d{2}:\d{2}(?:,|\.)\d{3})\s*-->\s*(?<end>\d{1,3}:\d{2}:\d{2}(?:,|\.)\d{3})\s*\r?\n(?<text>.*?)(?=\r?\n\s*\r?\n|\z)",
        RegexOptions.Compiled);

    public static string CleanText(string text)
    {
        string clean = ControlTag.Replace(text ?? string.Empty, string.Empty);
        return Regex.Replace(clean.Replace("\r\n", "\n").Replace('\r', '\n'), @"[ \t]+", " ")
            .Trim();
    }

    public static IReadOnlyList<VideoSubtitleCue> FromPlacements(IEnumerable<VideoSceneState> scenes)
    {
        return scenes.Select(x => new VideoSubtitleCue(0, Math.Max(0, x.VideoStartMs),
                Math.Max(x.VideoStartMs + 1, x.VideoStartMs + Math.Max(1, x.AudioDurationMs)), CleanText(x.Text)))
            .Where(x => x.Text.Length > 0)
            .OrderBy(x => x.StartMs)
            .Select((x, i) => x with { Number = i + 1 })
            .ToArray();
    }

    public static IReadOnlyList<VideoSubtitleCue> FromWhole(IEnumerable<VideoSubtitleTiming> cues, int offsetMs)
    {
        return cues.Select(x => new VideoSubtitleCue(0,
                Math.Max(0, offsetMs + (int)Math.Round(x.Start.TotalMilliseconds)),
                Math.Max(1, offsetMs + (int)Math.Round((x.Start + x.Duration).TotalMilliseconds)), CleanText(x.Text)))
            .Where(x => x.Text.Length > 0 && x.EndMs > x.StartMs)
            .OrderBy(x => x.StartMs)
            .Select((x, i) => x with { Number = i + 1 })
            .ToArray();
    }

    public static string Format(IReadOnlyList<VideoSubtitleCue> cues)
    {
        static string Stamp(int ms)
        {
            TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
        }
        var sb = new StringBuilder();
        foreach (VideoSubtitleCue cue in cues.OrderBy(x => x.StartMs).Select((x, i) => x with { Number = i + 1 }))
        {
            sb.Append(cue.Number.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
                .Append(Stamp(cue.StartMs)).Append(" --> ").Append(Stamp(cue.EndMs)).Append("\r\n")
                .Append(cue.Text).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    public static IReadOnlyList<VideoCaptionCue> ParseCaptions(string srt)
    {
        if (string.IsNullOrWhiteSpace(srt)) return Array.Empty<VideoCaptionCue>();
        var result = new List<VideoCaptionCue>();
        foreach (Match match in SrtBlock.Matches(srt.Replace("\uFEFF", string.Empty)))
        {
            if (!int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int cueIndex))
                continue;
            if (!TryParseStamp(match.Groups["start"].Value, out int startMs) ||
                !TryParseStamp(match.Groups["end"].Value, out int endMs) || endMs <= startMs)
                throw new InvalidDataException($"Mốc SRT không hợp lệ ở cue {cueIndex}.");
            string text = match.Groups["text"].Value.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            if (text.Length == 0) throw new InvalidDataException($"Cue SRT {cueIndex} không có nội dung.");
            string tag = ExtractKnownTag(text, out string cleanText);
            result.Add(new VideoCaptionCue(Guid.NewGuid().ToString("N"), cueIndex, startMs, endMs - startMs, cleanText, tag));
        }
        if (result.Count == 0) throw new InvalidDataException("Không tìm thấy cue SRT hợp lệ.");
        return result.OrderBy(x => x.StartMs).ThenBy(x => x.CueIndex).Select((x, i) => x with { CueIndex = i + 1 }).ToArray();
    }

    public static string FormatCaptions(IEnumerable<VideoCaptionCue> captions)
    {
        static string Stamp(int ms)
        {
            TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
        }
        var sb = new StringBuilder();
        foreach (VideoCaptionCue cue in captions.Where(x => x.DurationMs > 0 && !string.IsNullOrWhiteSpace(x.Text))
                     .OrderBy(x => x.StartMs).ThenBy(x => x.CueIndex).Select((x, i) => x with { CueIndex = i + 1 }))
        {
            string text = string.IsNullOrWhiteSpace(cue.Tag) ? cue.Text : $"[{cue.Tag}] {cue.Text}";
            sb.Append(cue.CueIndex.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
                .Append(Stamp(cue.StartMs)).Append(" --> ").Append(Stamp(cue.EndMs)).Append("\r\n")
                .Append(text).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    public static bool HasOverlap(IEnumerable<VideoCaptionCue> captions) => captions
        .Where(x => x.DurationMs > 0).OrderBy(x => x.StartMs)
        .Zip(captions.Where(x => x.DurationMs > 0).OrderBy(x => x.StartMs).Skip(1), (a, b) => a.EndMs > b.StartMs).Any(x => x);

    private static bool TryParseStamp(string value, out int milliseconds)
    {
        milliseconds = 0;
        string[] parts = value.Replace('.', ',').Split(':', ',');
        if (parts.Length != 4 || !int.TryParse(parts[0], out int h) || !int.TryParse(parts[1], out int m) ||
            !int.TryParse(parts[2], out int s) || !int.TryParse(parts[3], out int ms) || m > 59 || s > 59 || ms > 999)
            return false;
        long total = ((long)h * 3600 + m * 60 + s) * 1000 + ms;
        return total <= int.MaxValue && (milliseconds = (int)total) >= 0;
    }

    private static string ExtractKnownTag(string text, out string cleanText)
    {
        Match match = Regex.Match(text, @"^\s*\[(?<tag>neutral|happy|playful|sad|angry|calm|confident|dramatic|excited|whisper|laugh|sigh)\]\s*", RegexOptions.IgnoreCase);
        if (!match.Success) { cleanText = text; return string.Empty; }
        cleanText = text[match.Length..].Trim();
        return match.Groups["tag"].Value;
    }
}

public sealed record VideoProjectDocument(
    int SchemaVersion,
    string Name,
    string? VideoPath,
    string? VoicePath,
    int VoiceStartMs,
    bool KeepOriginalAudio,
    bool DuckOriginalAudio,
    double OriginalVolume,
    double VoiceVolume,
    VideoPlacementMode Mode,
    IReadOnlyList<VideoSceneState> Scenes,
    int PlayheadMs)
{
    public const int CurrentSchemaVersion = 1;
    public IReadOnlyList<VideoTimelineMarker> Markers { get; init; } = Array.Empty<VideoTimelineMarker>();
    public double TimelineZoom { get; init; } = 1.0;
    public int TimelinePanMs { get; init; }
    public IReadOnlyList<VideoMediaAsset> Assets { get; init; } = Array.Empty<VideoMediaAsset>();
    public string? MusicPath { get; init; }
    public IReadOnlyList<VideoCaptionCue> Captions { get; init; } = Array.Empty<VideoCaptionCue>();
}

public static class VideoProjectStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public static VideoProjectDocument Load(string path)
    {
        VideoProjectDocument? doc = JsonSerializer.Deserialize<VideoProjectDocument>(File.ReadAllText(path, Encoding.UTF8), Options);
        if (doc is null || doc.SchemaVersion < 1 || doc.SchemaVersion > VideoProjectDocument.CurrentSchemaVersion)
            throw new InvalidDataException("Tệp dự án video không được hỗ trợ.");
        VideoSceneState[] scenes = (doc.Scenes ?? Array.Empty<VideoSceneState>()).ToArray();
        if (!Enum.IsDefined(doc.Mode) || doc.VoiceStartMs < 0 || doc.PlayheadMs < 0 ||
            !double.IsFinite(doc.OriginalVolume) || !double.IsFinite(doc.VoiceVolume) ||
            doc.OriginalVolume is < 0 or > 2 || doc.VoiceVolume is < 0 or > 2 ||
            scenes.Any(x => x.VideoStartMs < 0 || x.VideoEndMs <= x.VideoStartMs || x.AudioTrimStartMs < 0 || x.AudioDurationMs <= 0))
            throw new InvalidDataException("Tệp dự án video có mốc hoặc âm lượng không hợp lệ.");
        VideoTimelineMarker[] markers = (doc.Markers ?? Array.Empty<VideoTimelineMarker>())
            .Where(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Label))
            .Select(x => x with { TimeMs = Math.Max(0, x.TimeMs) })
            .OrderBy(x => x.TimeMs).ToArray();
        VideoMediaAsset[] assets = (doc.Assets ?? Array.Empty<VideoMediaAsset>())
            .Where(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Path) && Enum.IsDefined(x.Kind))
            .Select(x => x with { DurationMs = Math.Max(0, x.DurationMs) }).ToArray();
        VideoCaptionCue[] rawCaptions = (doc.Captions ?? Array.Empty<VideoCaptionCue>()).ToArray();
        if (rawCaptions.Any(x => string.IsNullOrWhiteSpace(x.Id) || x.StartMs < 0 || x.DurationMs <= 0 ||
            x.StartMs > int.MaxValue - x.DurationMs || string.IsNullOrWhiteSpace(x.Text)))
            throw new InvalidDataException("Tệp dự án video có caption không hợp lệ.");
        VideoCaptionCue[] captions = rawCaptions.OrderBy(x => x.StartMs).ThenBy(x => x.CueIndex)
            .Select((x, i) => x with { CueIndex = i + 1 }).ToArray();
        return doc with { Scenes = scenes, Markers = markers, Assets = assets,
            Captions = captions, TimelineZoom = VideoTimelineMath.ClampZoom(doc.TimelineZoom) };
    }

    public static void Save(string path, VideoProjectDocument document)
    {
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(document with { SchemaVersion = VideoProjectDocument.CurrentSchemaVersion }, Options), new UTF8Encoding(false));
        File.Move(temp, full, true);
    }
}
