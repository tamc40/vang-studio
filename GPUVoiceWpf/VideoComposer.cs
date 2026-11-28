using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GPUVoiceWpf;

public sealed record MediaProbeResult(
    string Path,
    TimeSpan Duration,
    int Width,
    int Height,
    double FramesPerSecond,
    bool HasAudio);

public sealed record VideoRenderSettings(
    string VideoPath,
    string VoicePath,
    int VoiceStartMs,
    bool KeepOriginalAudio,
    bool DuckOriginalAudio,
    double OriginalVolume,
    double VoiceVolume,
    bool SourceHasAudio,
    IReadOnlyList<VideoVoiceClip>? VoiceClips = null,
    int VideoDurationMs = 0,
    int VideoStartMs = 0,
    IReadOnlyList<VideoMediaAsset>? MediaAssets = null,
    string? MusicPath = null);

public sealed record VideoVoiceClip(
    string Id,
    string AudioPath,
    int StartMs,
    int TrimStartMs,
    int DurationMs,
    double Gain,
    string Label);

public sealed record VideoRenderProgress(double Ratio, TimeSpan Position, string Message);

public sealed record VideoRenderResult(string OutputPath, string Encoder, bool UsedHardwareEncoder);

public static class VideoComposer
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static bool RangesOverlap(int firstStartMs, int firstDurationMs, int secondStartMs, int secondDurationMs)
    {
        if (firstStartMs < 0 || secondStartMs < 0 || firstDurationMs <= 0 || secondDurationMs <= 0) return false;
        return firstStartMs < secondStartMs + secondDurationMs && secondStartMs < firstStartMs + firstDurationMs;
    }

    public static string BuildAudioFilter(VideoRenderSettings settings)
    {
        Validate(settings);
        IReadOnlyList<VideoVoiceClip> clips = ResolveVoiceClips(settings);
        if (settings.VoiceClips is { Count: > 0 })
            return BuildSceneAudioFilter(settings, clips);

        string offset = settings.VoiceStartMs.ToString(Invariant);
        string voiceGain = settings.VoiceVolume.ToString("0.###", Invariant);
        string originalGain = settings.OriginalVolume.ToString("0.###", Invariant);

        if (!settings.KeepOriginalAudio || !settings.SourceHasAudio)
            return $"[1:a]adelay={offset}:all=1,volume={voiceGain},apad[aout]";

        if (!settings.DuckOriginalAudio)
        {
            return $"[0:a]volume={originalGain}[original];" +
                   $"[1:a]adelay={offset}:all=1,volume={voiceGain}[voice];" +
                   "[original][voice]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,apad[aout]";
        }

        return $"[0:a]volume={originalGain}[background];" +
               // Keep the side-chain alive through the video tail.  -shortest below
               // bounds this padded branch to the video duration.
               $"[1:a]adelay={offset}:all=1,volume={voiceGain},apad[voice_extended];" +
               "[voice_extended]asplit=2[voice_mix][voice_sidechain];" +
               "[background][voice_sidechain]sidechaincompress=threshold=0.02:ratio=8:attack=20:release=500[ducked];" +
               "[ducked][voice_mix]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,apad[aout]";
    }

    private static string BuildSceneAudioFilter(VideoRenderSettings settings, IReadOnlyList<VideoVoiceClip> clips)
    {
        var parts = new List<string>();
        for (int i = 0; i < clips.Count; i++)
        {
            VideoVoiceClip clip = clips[i];
            double gain = settings.VoiceVolume * clip.Gain;
            parts.Add($"[{i + 1}:a]atrim=start={(clip.TrimStartMs / 1000D).ToString("0.###", Invariant)}:duration={(clip.DurationMs / 1000D).ToString("0.###", Invariant)}," +
                      $"asetpts=PTS-STARTPTS,adelay={clip.StartMs}:all=1,volume={gain.ToString("0.###", Invariant)}[scene{i}]");
        }

        if (clips.Count == 1)
            parts.Add("[scene0]anull[voice_bus]");
        else
            parts.Add(string.Concat(Enumerable.Range(0, clips.Count).Select(i => $"[scene{i}]")) +
                      $"amix=inputs={clips.Count}:duration=longest:dropout_transition=0:normalize=0[voice_bus]");

        if (!settings.KeepOriginalAudio || !settings.SourceHasAudio)
        {
            parts.Add("[voice_bus]apad[aout]");
            return string.Join(';', parts);
        }

        string originalGain = settings.OriginalVolume.ToString("0.###", Invariant);
        parts.Add($"[0:a]volume={originalGain}[original]");
        if (!settings.DuckOriginalAudio)
        {
            parts.Add("[original][voice_bus]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,apad[aout]");
            return string.Join(';', parts);
        }

        parts.Add("[voice_bus]apad[voice_extended]");
        parts.Add("[voice_extended]asplit=2[voice_mix][voice_sidechain]");
        parts.Add("[original][voice_sidechain]sidechaincompress=threshold=0.02:ratio=8:attack=20:release=500[ducked]");
        parts.Add("[ducked][voice_mix]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,apad[aout]");
        return string.Join(';', parts);
    }

    private static string BuildMultiMediaAudioFilter(VideoRenderSettings settings, int videoInputCount, int musicInput)
    {
        IReadOnlyList<VideoVoiceClip> clips = ResolveVoiceClips(settings);
        var parts = new List<string>();
        if (settings.VoiceClips is { Count: > 0 })
        {
            for (int i = 0; i < clips.Count; i++)
            {
                VideoVoiceClip clip = clips[i];
                double gain = settings.VoiceVolume * clip.Gain;
                parts.Add($"[{videoInputCount + i}:a]atrim=start={(clip.TrimStartMs / 1000D).ToString("0.###", Invariant)}:duration={(clip.DurationMs / 1000D).ToString("0.###", Invariant)},asetpts=PTS-STARTPTS,adelay={clip.StartMs}:all=1,volume={gain.ToString("0.###", Invariant)}[mvoice{i}]");
            }
            parts.Add(string.Concat(Enumerable.Range(0, clips.Count).Select(i => $"[mvoice{i}]")) +
                $"amix=inputs={clips.Count}:duration=longest:dropout_transition=0:normalize=0[voice_bus]");
        }
        else
        {
            parts.Add($"[{videoInputCount}:a]adelay={settings.VoiceStartMs}:all=1,volume={settings.VoiceVolume.ToString("0.###", Invariant)},apad[voice_bus]");
        }
        if (string.IsNullOrWhiteSpace(settings.MusicPath))
        {
            parts.Add("[voice_bus]apad[aout]");
            return string.Join(';', parts);
        }
        parts.Add($"[{musicInput}:a]volume=0.18[music_bus]");
        parts.Add("[voice_bus][music_bus]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,apad[aout]");
        return string.Join(';', parts);
    }

    public static IReadOnlyList<string> BuildRenderArguments(
        VideoRenderSettings settings,
        string outputPath,
        bool preview,
        bool useHardwareEncoder)
    {
        Validate(settings);
        VideoExportGuard.ThrowIfOutputIsInput(settings, outputPath);
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Thiếu đường dẫn output.", nameof(outputPath));

        bool multiMedia = settings.MediaAssets is { Count: > 1 };
        IReadOnlyList<VideoMediaAsset> media = multiMedia
            ? settings.MediaAssets!.Where(x => x.Kind is VideoMediaAssetKind.Video or VideoMediaAssetKind.Image).ToArray()
            : new[] { new VideoMediaAsset("primary", settings.VideoPath, VideoMediaAssetKind.Video) };
        if (media.Count == 0) throw new InvalidOperationException("Timeline chưa có media hình.");
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        foreach (VideoMediaAsset asset in media)
        {
            if (asset.Kind == VideoMediaAssetKind.Image)
            {
                args.Add("-loop"); args.Add("1");
                args.Add("-t"); args.Add((Math.Max(1000, asset.DurationMs) / 1000D).ToString("0.###", Invariant));
            }
            args.Add("-i"); args.Add(asset.Path);
        }
        int videoInputCount = media.Count;
        foreach (VideoVoiceClip clip in ResolveVoiceClips(settings))
        {
            args.Add("-i");
            args.Add(clip.AudioPath);
        }
        int musicInput = videoInputCount + ResolveVoiceClips(settings).Count;
        if (!string.IsNullOrWhiteSpace(settings.MusicPath)) { args.Add("-i"); args.Add(settings.MusicPath); }
        string audioFilter = multiMedia
            ? BuildMultiMediaAudioFilter(settings, videoInputCount, musicInput)
            : BuildAudioFilter(settings);
        string videoFilter = multiMedia
            ? string.Concat(media.Select((asset, i) => $"[{i}:v]scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,setpts=PTS-STARTPTS[v{i}];")) +
              string.Concat(Enumerable.Range(0, media.Count).Select(i => $"[v{i}]")) + $"concat=n={media.Count}:v=1:a=0[vout]"
            : "";
        args.AddRange(new[]
        {
            "-filter_complex", string.IsNullOrEmpty(videoFilter) ? audioFilter : videoFilter + ";" + audioFilter,
            "-map", multiMedia ? "[vout]" : "0:v:0",
            "-map", "[aout]"
        });

        if (preview)
        {
            if (settings.VideoStartMs > 0)
            {
                args.Add("-ss");
                args.Add((settings.VideoStartMs / 1000D).ToString("0.###", Invariant));
            }
            args.Add("-vf");
            args.Add("scale=w='min(1280,iw)':h='min(720,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2");
        }

        if (useHardwareEncoder)
        {
            args.AddRange(new[]
            {
                "-c:v", "h264_amf",
                "-quality", preview ? "speed" : "balanced",
                "-rc", "cqp",
                "-qp_i", preview ? "27" : "21",
                "-qp_p", preview ? "27" : "21"
            });
        }
        else
        {
            args.AddRange(new[]
            {
                "-c:v", "libx264",
                "-preset", preview ? "veryfast" : "medium",
                "-crf", preview ? "26" : "20"
            });
        }

        args.AddRange(new[]
        {
            "-pix_fmt", "yuv420p",
            "-c:a", "aac",
            "-b:a", "192k",
            "-ar", "48000",
            "-shortest",
            "-movflags", "+faststart",
            "-progress", "pipe:2",
            "-nostats",
            outputPath
        });
        if (settings.VideoDurationMs > 0)
        {
            int insertAt = args.Count - 1;
            args.Insert(insertAt, (settings.VideoDurationMs / 1000D).ToString("0.###", Invariant));
            args.Insert(insertAt, "-t");
        }
        return args;
    }

    public static MediaProbeResult ParseProbeOutput(string path, string output)
    {
        Match durationMatch = Regex.Match(output,
            @"Duration:\s*(?<h>\d{2}):(?<m>\d{2}):(?<s>\d{2}(?:\.\d+)?)",
            RegexOptions.IgnoreCase);
        if (!durationMatch.Success)
            throw new InvalidOperationException("FFmpeg không đọc được thời lượng media.");

        double seconds = double.Parse(durationMatch.Groups["s"].Value, Invariant);
        TimeSpan duration = new TimeSpan(
            int.Parse(durationMatch.Groups["h"].Value, Invariant),
            int.Parse(durationMatch.Groups["m"].Value, Invariant),
            0) + TimeSpan.FromSeconds(seconds);

        string? videoLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(x => x.Contains("Video:", StringComparison.OrdinalIgnoreCase));
        if (videoLine is null) throw new InvalidOperationException("Tệp không có luồng video.");
        Match sizeMatch = Regex.Match(videoLine, @"(?<!\d)(?<w>\d{2,5})x(?<h>\d{2,5})(?!\d)");
        int width = sizeMatch.Success ? int.Parse(sizeMatch.Groups["w"].Value, Invariant) : 0;
        int height = sizeMatch.Success ? int.Parse(sizeMatch.Groups["h"].Value, Invariant) : 0;
        Match fpsMatch = Regex.Match(videoLine, @"(?<fps>\d+(?:\.\d+)?)\s*fps", RegexOptions.IgnoreCase);
        double fps = fpsMatch.Success ? double.Parse(fpsMatch.Groups["fps"].Value, Invariant) : 0;
        bool hasAudio = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(x => x.Contains("Audio:", StringComparison.OrdinalIgnoreCase) && x.Contains("Stream #", StringComparison.OrdinalIgnoreCase));
        return new(path, duration, width, height, fps, hasAudio);
    }

    public static string BuildSettingsKey(VideoRenderSettings settings, bool preview)
    {
        return VideoCacheKeyBuilder.Build(settings, preview);
    }

    public static void Validate(VideoRenderSettings settings)
    {
        if (!File.Exists(settings.VideoPath)) throw new FileNotFoundException("Không tìm thấy video nguồn.", settings.VideoPath);
        if (settings.MediaAssets is { Count: > 1 })
        {
            var media = settings.MediaAssets.Where(x => x.Kind is VideoMediaAssetKind.Video or VideoMediaAssetKind.Image).ToArray();
            if (media.Length < 2) throw new InvalidOperationException("Cần ít nhất hai media hình để nối tuần tự.");
            if (media.Any(x => !File.Exists(x.Path))) throw new FileNotFoundException("Không tìm thấy media trong bin.");
        }
        if (!string.IsNullOrWhiteSpace(settings.MusicPath) && !File.Exists(settings.MusicPath))
            throw new FileNotFoundException("Không tìm thấy nhạc/SFX tùy chọn.", settings.MusicPath);
        IReadOnlyList<VideoVoiceClip> clips = ResolveVoiceClips(settings);
        foreach (VideoVoiceClip clip in clips)
        {
            if (!File.Exists(clip.AudioPath)) throw new FileNotFoundException("Không tìm thấy WAV giọng đọc.", clip.AudioPath);
            if (clip.StartMs < 0 || clip.TrimStartMs < 0 || clip.DurationMs <= 0)
                throw new InvalidOperationException("Mốc clip giọng không hợp lệ.");
            if (clip.Gain is < 0 or > 2) throw new InvalidOperationException("Âm lượng clip giọng phải từ 0 đến 200%.");
        }
        if (settings.VoiceStartMs < 0) throw new InvalidOperationException("Vị trí bắt đầu giọng không được âm.");
        if (settings.VideoStartMs < 0) throw new InvalidOperationException("Vị trí bắt đầu preview không được âm.");
        if (settings.VideoDurationMs < 0) throw new InvalidOperationException("Thời lượng video không được âm.");
        if (settings.OriginalVolume is < 0 or > 2) throw new InvalidOperationException("Âm lượng tiếng gốc phải từ 0 đến 200%.");
        if (settings.VoiceVolume is < 0 or > 2) throw new InvalidOperationException("Âm lượng giọng phải từ 0 đến 200%.");
        if (settings.VoiceClips is { Count: > 0 } && settings.VoiceClips.Any(x => x.StartMs + x.DurationMs >
            int.MaxValue - 1)) throw new InvalidOperationException("Mốc clip giọng vượt giới hạn.");
    }

    private static IReadOnlyList<VideoVoiceClip> ResolveVoiceClips(VideoRenderSettings settings)
    {
        if (settings.VoiceClips is { Count: > 0 }) return settings.VoiceClips;
        if (!File.Exists(settings.VoicePath)) throw new FileNotFoundException("Không tìm thấy WAV giọng đọc.", settings.VoicePath);
        return new[] { new VideoVoiceClip("whole", settings.VoicePath, settings.VoiceStartMs, 0, int.MaxValue, 1, "Toàn bài") };
    }
}

public sealed class FfmpegVideoService
{
    private readonly string _ffmpegPath;
    private readonly string _workingDirectory;

    public FfmpegVideoService(string ffmpegPath, string workingDirectory)
    {
        _ffmpegPath = ffmpegPath;
        _workingDirectory = workingDirectory;
    }

    public async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Không tìm thấy media.", path);
        var start = CreateStartInfo();
        start.ArgumentList.Add("-hide_banner");
        start.ArgumentList.Add("-i");
        start.ArgumentList.Add(path);
        using var process = new Process { StartInfo = start };
        process.Start();
        Task<string> outputTask = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        return VideoComposer.ParseProbeOutput(path, await outputTask);
    }

    public async Task<VideoRenderResult> RenderAsync(
        VideoRenderSettings settings,
        string outputPath,
        bool preview,
        TimeSpan expectedDuration,
        IProgress<VideoRenderProgress>? progress,
        CancellationToken token)
    {
        VideoComposer.Validate(settings);
        VideoExportGuard.ThrowIfOutputIsInput(settings, outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        Exception? hardwareError = null;
        try
        {
            await RenderOnceAsync(settings, outputPath, preview, useHardwareEncoder: true, expectedDuration, progress, token);
            return new(outputPath, "AMD AMF H.264", true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { hardwareError = ex; }

        progress?.Report(new(0, TimeSpan.Zero, "AMD AMF không dùng được, chuyển sang CPU libx264…"));
        try
        {
            await RenderOnceAsync(settings, outputPath, preview, useHardwareEncoder: false, expectedDuration, progress, token);
            return new(outputPath, "CPU libx264", false);
        }
        catch (Exception cpuError) when (hardwareError is not null)
        {
            throw new InvalidOperationException(
                $"Không render được video. AMF: {hardwareError.Message} | libx264: {cpuError.Message}", cpuError);
        }
    }

    private async Task RenderOnceAsync(
        VideoRenderSettings settings,
        string outputPath,
        bool preview,
        bool useHardwareEncoder,
        TimeSpan expectedDuration,
        IProgress<VideoRenderProgress>? progress,
        CancellationToken token)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        string temp = Path.Combine(directory, $".{Path.GetFileNameWithoutExtension(outputPath)}.{Guid.NewGuid():N}.tmp.mp4");
        var start = CreateStartInfo();
        foreach (string arg in VideoComposer.BuildRenderArguments(settings, temp, preview, useHardwareEncoder))
            start.ArgumentList.Add(arg);

        var errorLines = new ConcurrentQueue<string>();
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            errorLines.Enqueue(e.Data);
            if (e.Data.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(e.Data[12..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long microseconds))
            {
                TimeSpan position = TimeSpan.FromTicks(microseconds * 10);
                double ratio = expectedDuration.TotalMilliseconds <= 0
                    ? 0
                    : Math.Clamp(position.TotalMilliseconds / expectedDuration.TotalMilliseconds, 0, 1);
                progress?.Report(new(ratio, position, useHardwareEncoder ? "Đang render bằng AMD AMF…" : "Đang render bằng CPU…"));
            }
        };

        try
        {
            process.Start();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(token);
            process.WaitForExit();
            if (process.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
            {
                string details = string.Join(" | ", errorLines.Where(x =>
                    !x.StartsWith("frame=", StringComparison.Ordinal) &&
                    !x.StartsWith("fps=", StringComparison.Ordinal) &&
                    !x.StartsWith("out_time", StringComparison.Ordinal) &&
                    !x.StartsWith("progress=", StringComparison.Ordinal)).TakeLast(12));
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(details) ? $"FFmpeg thoát với mã {process.ExitCode}." : details);
            }
            File.Move(temp, outputPath, overwrite: true);
            progress?.Report(new(1, expectedDuration, "Render hoàn tất"));
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private ProcessStartInfo CreateStartInfo() => new()
    {
        FileName = _ffmpegPath,
        WorkingDirectory = _workingDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardError = true
    };

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }
}

public sealed record VideoEditorState(
    int SchemaVersion,
    string? VideoPath,
    string? VoicePath,
    int VoiceStartMs,
    bool KeepOriginalAudio,
    bool DuckOriginalAudio,
    double OriginalVolume,
    double VoiceVolume,
    string? PreviewPath,
    IReadOnlyList<VideoSceneState>? Scenes = null,
    bool WholeNarrationMode = false,
    string? PreviewCacheKey = null,
    MediaFileFingerprint? VideoFingerprint = null,
    IReadOnlyList<MediaFileFingerprint>? AudioFingerprints = null,
    IReadOnlyList<VideoTimelineMarker>? Markers = null,
    double TimelineZoom = 1.0,
    int TimelinePanMs = 0,
    IReadOnlyList<VideoMediaAsset>? MediaAssets = null,
    string? MusicPath = null,
    IReadOnlyList<VideoCaptionCue>? Captions = null,
    int PreviewStartMs = 0,
    int PreviewDurationMs = 0);

public sealed record VideoSceneState(
    string Id,
    int CueIndex,
    string Text,
    string Tag,
    int VideoStartMs,
    int VideoEndMs,
    int AudioTrimStartMs,
    int AudioDurationMs);

public sealed class VideoEditorStateStore
{
    private readonly string _path;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public VideoEditorStateStore(string root) => _path = Path.Combine(root, "data", "video_editor_state.json");

    public VideoEditorState? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            VideoEditorState? state = JsonSerializer.Deserialize<VideoEditorState>(File.ReadAllText(_path, Encoding.UTF8), Options);
            return state is { SchemaVersion: >= 1 and <= 3 } ? state : null;
        }
        catch { return null; }
    }

    public void Save(VideoEditorState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state with { SchemaVersion = 3 }, Options), new UTF8Encoding(false));
        File.Move(temp, _path, overwrite: true);
    }
}
