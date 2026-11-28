using GPUVoiceWpf;

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void AssertThrows<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException(message);
}

var parsed = ScriptParser.Parse("[happy] Xin chào. [whispering] Nói nhỏ nhé.", true, "", 1.0);
Assert(parsed.Segments.Count == 2, "Phải chia thành hai đoạn.");
Assert(parsed.Segments[1].Instruction == "whisper", "Tag whispering phải dùng whisper.");

var laughter = ScriptParser.Parse("[laughs softly] Ha ha.", true, "", 1.0);
Assert(laughter.Segments.Single().NativeCue == "[laughter]", "Tag cười phải thành cue gốc [laughter].");
Assert(ScriptParser.BuildEngineText(laughter.Segments.Single()).StartsWith("[laughter] "), "Cue cười phải đi tới input engine.");

var sigh = ScriptParser.Parse("<thở_dài> Mệt quá.", true, "", 1.0);
Assert(sigh.Segments.Single().NativeCue == "[sigh]", "Alias tiếng Việt phải thành cue [sigh].");

var oneCue = ScriptParser.Parse("[laughter] Câu một. Câu hai.", true, "", 1.0);
Assert(oneCue.Segments.Count == 2 && oneCue.Segments.Count(x => x.NativeCue == "[laughter]") == 1,
    "Cue non-verbal chỉ được chèn một lần ở vị trí tag, không lặp lại mọi câu.");

var unknown = ScriptParser.Parse("[pause] Xin chào.", true, "", 1.0);
Assert(unknown.UnknownTags.SequenceEqual(new[] { "pause" }), "Tag lạ không được biến mất âm thầm.");

var noTags = ScriptParser.Parse("[happy] Xin chào.", false, "", 1.0);
Assert(noTags.Segments.Single().Text == "Xin chào.", "Chế độ bỏ tag phải giữ nội dung nói.");

bool allTagsRejected = false;
try { ScriptParser.Parse("[happy] [whispering]", true, "", 1.0); }
catch (InvalidOperationException) { allTagsRejected = true; }
Assert(allTagsRejected, "Văn bản chỉ có tag phải được từ chối có kiểm soát.");

var exactMatch = ScriptParser.Parse("[unhappy] Nội dung.", true, "", 1.0);
Assert(exactMatch.UnknownTags.Contains("unhappy"), "Không được nhận sai tag theo chuỗi con.");

string longText = string.Join(" ", Enumerable.Repeat("Đây là một câu thử khá dài để kiểm tra việc chia bài ổn định.", 20));
var splitLong = ScriptParser.Parse(longText, true, "", 1.0);
Assert(splitLong.Segments.Count > 1 && splitLong.Segments.All(x => x.Text.Length <= ScriptParser.MaxSegmentCharacters),
    "Đoạn dài phải được chia mà không vượt giới hạn engine.");

var punctuation = ScriptParser.Parse("Xin chào. Đây là câu hỏi? Tuyệt vời! Rồi... đi tiếp.", true, "", 1.0);
Assert(punctuation.Segments.Count == 5, "Mỗi câu có dấu kết thúc phải thành một đoạn riêng.");
Assert(punctuation.Segments.Select(x => x.PauseAfterMs).SequenceEqual(new[] { 300, 420, 380, 520, 300 }),
    "Dấu chấm, hỏi và cảm thán phải có khoảng nghỉ phù hợp.");

var lineBreaks = ScriptParser.Parse("Dòng thứ nhất\nDòng thứ hai", true, "", 1.0);
Assert(lineBreaks.Segments.Count == 2 && lineBreaks.Segments.All(x => x.PauseAfterMs == 220),
    "Xuống dòng phải tạo ranh giới nghỉ ngay cả khi thiếu dấu câu.");

string normalized = ScriptParser.NormalizeForEngine("Món này CỰC KỲ NGON, chạy THẲNG tới FPT và dùng GPU AI.");
Assert(normalized == "Món này cực kỳ ngon, chạy thẳng tới FPT và dùng GPU AI.",
    "Cụm nhấn mạnh IN HOA phải hạ chữ khi gửi engine nhưng giữ từ viết tắt.");

IReadOnlyList<PronunciationRule> readingRules = PronunciationNormalizer.ParseRules("365 Mart => ba sáu năm Mart\nFPT Shop => ép pi ti Shop");
string spoken = PronunciationNormalizer.Apply("Ghé 365 Mart lúc 5:30 ngày 26/10/2026, mua 25.000đ tại FPT Shop.", readingRules);
Assert(spoken.Contains("ba sáu năm Mart") && spoken.Contains("năm giờ ba mươi phút") &&
       spoken.Contains("ngày hai mươi sáu tháng mười") && spoken.Contains("hai mươi lăm nghìn đồng") &&
       spoken.Contains("ép pi ti Shop") && !spoken.Contains("VANGRULEPLACEHOLDER"),
    "Quy tắc tên riêng phải được ưu tiên, còn giờ/ngày/tiền phải có cách đọc tiếng Việt.");
Assert(PronunciationNormalizer.Apply("25.000đ", null) == "hai mươi lăm nghìn đồng", "Tiền Việt phải chuẩn hóa đúng.");
AssertThrows<InvalidDataException>(() => PronunciationNormalizer.ParseRules("365 Mart"), "Quy tắc sai định dạng phải báo rõ.");

string reviewScript = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "review_xoi_vi.txt"));
ScriptParseResult review = ScriptParser.Parse(reviewScript, true, "", 1.0);
Assert(review.Segments.Count > 40 && review.Segments.All(x => x.Text.Length <= ScriptParser.MaxSegmentCharacters && x.PauseAfterMs > 0),
    "Bài review dài phải được chia hết thành các câu có khoảng nghỉ an toàn.");
Assert(review.Segments.Any(x => ScriptParser.NormalizeForEngine(x.Text) != x.Text),
    "Bài review phải phát hiện và chuẩn hóa các cụm nhấn mạnh IN HOA.");

Console.WriteLine($"ScriptParser: 14/14 tests passed · review fixture {review.Segments.Count} segments.");

string testRoot = Path.Combine(Path.GetTempPath(), "gpuvoice-p1-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testRoot);
try
{
    string sourceWav = Path.Combine(testRoot, "source.wav");
    const int sampleRate = 8000;
    const int seconds = 4;
    short[] samples = Enumerable.Range(0, sampleRate * seconds)
        .Select(i => (short)(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * 5000)).ToArray();
    using (var stream = File.Create(sourceWav))
    using (var writer = new BinaryWriter(stream))
    {
        writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + samples.Length * 2);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(sampleRate);
        writer.Write(sampleRate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("data")); writer.Write(samples.Length * 2);
        foreach (short sample in samples) writer.Write(sample);
    }

    WavAnalysis analysis = VoiceLibraryStore.AnalyzeWav(sourceWav);
    Assert(Math.Abs(analysis.DurationSeconds - 4) < 0.01, "Phân tích WAV phải đọc đúng thời lượng.");
    string pausedWav = Path.Combine(testRoot, "paused.wav");
    File.Copy(sourceWav, pausedWav);
    PcmWaveTools.AppendSilence(pausedWav, 350);
    WavAnalysis pausedAnalysis = VoiceLibraryStore.AnalyzeWav(pausedWav);
    Assert(Math.Abs(pausedAnalysis.DurationSeconds - 4.35) < 0.01,
        "Nối khoảng lặng phải tăng đúng thời lượng WAV mà không làm hỏng PCM.");
    string repausedWav = Path.Combine(testRoot, "repaused.wav");
    PcmWaveTools.RewriteTrailingPause(pausedWav, repausedWav, 100);
    Assert(Math.Abs(VoiceLibraryStore.AnalyzeWav(repausedWav).DurationSeconds - 4.1) < 0.001 &&
           Math.Abs(VoiceLibraryStore.AnalyzeWav(pausedWav).DurationSeconds - 4.35) < 0.001,
        "Đổi pause phải thay đúng thời lượng mà không sửa take gốc.");
    string repausedAgain = Path.Combine(testRoot, "repaused-again.wav");
    PcmWaveTools.RewriteTrailingPause(repausedWav, repausedAgain, 500);
    Assert(Math.Abs(VoiceLibraryStore.AnalyzeWav(repausedAgain).DurationSeconds - 4.5) < 0.001,
        "Dựng lại nhiều lần không được cộng dồn silence.");
    var library = new VoiceLibraryStore(testRoot);
    VoiceProfile imported = library.Import(sourceWav, "Giọng thử", "Một hai ba", "Test");
    Assert(File.Exists(sourceWav), "Import không được di chuyển/xóa file gốc.");
    Assert(File.Exists(library.GetAudioPath(imported)), "Import phải sao chép file vào thư viện.");
    Assert(library.Load().Any(x => x.Id == imported.Id), "Giọng nhập phải tải lại được.");
    string missingSampleBackup = library.GetAudioPath(imported) + ".backup";
    File.Move(library.GetAudioPath(imported), missingSampleBackup);
    Assert(library.Load().Any(x => x.Id == imported.Id), "Mất WAV không được xóa profile khỏi thư viện.");
    File.Move(missingSampleBackup, library.GetAudioPath(imported));
    string damagedRoot = Path.Combine(testRoot, "damaged");
    Directory.CreateDirectory(Path.Combine(damagedRoot, "data"));
    string damagedJson = Path.Combine(damagedRoot, "data", "voices.json");
    File.WriteAllText(damagedJson, "{corrupt");
    AssertThrows<InvalidDataException>(() => new VoiceLibraryStore(damagedRoot).Import(sourceWav, "Mới", "Lời", ""),
        "JSON lỗi phải chặn ghi đè thư viện khi thêm giọng.");
    Assert(File.ReadAllText(damagedJson) == "{corrupt", "Không được ghi đè JSON lỗi.");

    string projectPath = Path.Combine(testRoot, "projects", "test.gpuvoice.json");
    var project = new VoiceProject(1, "test", "Xin chào", imported.Id, "42", 1, true, 1, 0, 24, DateTimeOffset.Now, DateTimeOffset.Now);
    ProjectStore.Save(projectPath, project);
    VoiceProject migratedProject = ProjectStore.Load(projectPath);
    Assert(migratedProject.SchemaVersion == 2 && migratedProject.SelectedVoiceId == imported.Id,
        "Dự án schema cũ phải tự chuyển sang schema 2 và giữ giọng đã chọn.");

    string legacyProjectPath = Path.Combine(testRoot, "projects", "legacy.gpuvoice.json");
    File.WriteAllText(legacyProjectPath, System.Text.Json.JsonSerializer.Serialize(new
    {
        SchemaVersion = 1,
        Name = "legacy",
        Script = "Bài cũ",
        SelectedVoiceId = imported.Id,
        Seed = "42",
        Speed = 1.0,
        InterpretTags = true,
        TagStrengthIndex = 1,
        StyleIndex = 0,
        QualitySteps = 24,
        CreatedAt = DateTimeOffset.Now,
        ModifiedAt = DateTimeOffset.Now
    }));
    VoiceProject loadedLegacy = ProjectStore.Load(legacyProjectPath);
    Assert(loadedLegacy.SchemaVersion == 2 && loadedLegacy.Segments?.Count == 0,
        "File JSON schema 1 thật phải mở được và nhận danh sách segment rỗng.");

    ProjectTake savedTake = new("take-1", "data/takes/seg-1/take.wav", "Take A", 42, imported.Id,
        "Vulkan0", "omnivoice", DateTimeOffset.Now);
    VoiceProject projectV2 = migratedProject with
    {
        Segments = new[] { new ProjectSegment("seg-1", 1, "happy", "Xin chào", "Xin chào", 300, "take-1", new[] { savedTake }) },
        PronunciationRules = readingRules
    };
    ProjectStore.Save(projectPath, projectV2);
    VoiceProject loadedV2 = ProjectStore.Load(projectPath);
    Assert(loadedV2.Segments?.Single().Takes.Single().Seed == 42, "Schema 2 phải giữ segment, take và metadata seed.");
    Assert(loadedV2.PronunciationRules?.Count == 2, "Dự án phải giữ từ điển cách đọc.");

    var stateStore = new PortableStateStore(testRoot);
    stateStore.Save(new UserState(2, "Bản nháp", "7", 1.05, true, 1, 0, 16, imported.Id));
    Assert(stateStore.Load()?.SelectedVoiceId == imported.Id, "Trạng thái tự lưu phải giữ giọng đã chọn.");
    string cacheSource = library.GetAudioPath(imported);
    string cacheKey = SegmentCache.BuildKey("engine", imported.Id, "Xin chào", "42");
    var cache = new SegmentCache(testRoot);
    cache.Store(cacheKey, cacheSource);
    string restored = Path.Combine(testRoot, "restored.wav");
    Assert(cache.TryRestore(cacheKey, restored), "Cache phải phục hồi được đoạn đã lưu.");
    Assert(SegmentCache.HashFile(restored) == SegmentCache.HashFile(cacheSource), "Cache phải giữ nguyên nội dung WAV.");
    var performanceStore = new EnginePerformanceStore(testRoot);
    var benchmark = new EngineBenchmarkResult(DateTimeOffset.Now, imported.Name, 12, 8.2, 1.1, 7.5, 1.0,
        EngineModes.VulkanNoFlashAttention);
    performanceStore.Save(new EnginePerformanceProfile(1, EngineModes.Auto, benchmark.Winner, benchmark));
    EnginePerformanceProfile loadedPerformance = performanceStore.Load();
    Assert(loadedPerformance.BenchmarkWinner == EngineModes.VulkanNoFlashAttention,
        "Hồ sơ hiệu năng phải giữ cấu hình thắng.");
    Assert(EngineModes.UsesNoFlashAttention(loadedPerformance.SelectedMode, loadedPerformance.BenchmarkWinner),
        "Chế độ tự động phải áp dụng kết quả benchmark no-FA.");
    Assert(!EngineModes.UsesNoFlashAttention(EngineModes.VulkanDefault, EngineModes.VulkanNoFlashAttention),
        "Lựa chọn thủ công Vulkan mặc định phải ghi đè benchmark.");
    Console.WriteLine("P1/P2/P3 stores/audio: 15/15 tests passed.");

    string? importFixture = Environment.GetEnvironmentVariable("VANG_IMPORT_FIXTURE_MP3");
    string? sharedAssets = Environment.GetEnvironmentVariable("VANG_SHARED_ROOT");
    if (!string.IsNullOrWhiteSpace(importFixture) && !string.IsNullOrWhiteSpace(sharedAssets))
    {
        string asrRoot = Path.Combine(sharedAssets, "runtime", "voice-import-asr");
        var importer = new VoiceImportService(Path.Combine(sharedAssets, "runtime", "ffmpeg.exe"),
            Path.Combine(asrRoot, "whisper-v1.9.2", "Release", "whisper-cli.exe"),
            Path.Combine(asrRoot, "ggml-small-q5_1.bin"));
        string prepared = await importer.PrepareSampleAsync(importFixture, Path.Combine(testRoot, "voice-import"), CancellationToken.None);
        WavAnalysis preparedAnalysis = VoiceLibraryStore.AnalyzeWav(prepared);
        Assert(preparedAnalysis.DurationSeconds is > 3 and < 20 && preparedAnalysis.Channels == 1 &&
               preparedAnalysis.SampleRate == 24000, "MP3 phải thành WAV mono 24 kHz dùng được cho clone.");
        string suggestion = await importer.SuggestTranscriptAsync(prepared, Path.Combine(testRoot, "voice-import"), CancellationToken.None);
        Assert(suggestion.Length > 10, "Whisper cục bộ phải trả về lời gợi ý không rỗng.");
        Console.WriteLine($"Voice import MP3/Whisper: PASS ({preparedAnalysis.DurationSeconds:0.0}s; {suggestion.Length} chars).");
    }

    string dummyVideo = Path.Combine(testRoot, "video.mp4");
    File.WriteAllBytes(dummyVideo, new byte[] { 0, 1, 2, 3 });
    string secondVideo = Path.Combine(testRoot, "second.mp4");
    string music = Path.Combine(testRoot, "music.wav");
    File.WriteAllBytes(secondVideo, new byte[] { 4, 5, 6, 7 });
    File.WriteAllBytes(music, new byte[] { 8, 9, 10, 11 });
    var videoSettings = new VideoRenderSettings(dummyVideo, sourceWav, 2500, true, false, 0.25, 1.0, true);
    string mixedFilter = VideoComposer.BuildAudioFilter(videoSettings);
    Assert(mixedFilter.Contains("adelay=2500:all=1") && mixedFilter.Contains("amix=inputs=2"),
        "Video phải đặt voice đúng offset và mix với tiếng gốc.");
    string duckFilter = VideoComposer.BuildAudioFilter(videoSettings with { DuckOriginalAudio = true });
    Assert(duckFilter.Contains("sidechaincompress") && duckFilter.Contains("asplit=2"),
        "Ducking phải giữ một nhánh voice để mix và một nhánh sidechain.");
    string voiceOnlyFilter = VideoComposer.BuildAudioFilter(videoSettings with { KeepOriginalAudio = false });
    Assert(!voiceOnlyFilter.Contains("[0:a]") && voiceOnlyFilter.EndsWith("apad[aout]"),
        "Video tắt tiếng gốc không được tham chiếu audio stream 0.");
    IReadOnlyList<string> previewArgs = VideoComposer.BuildRenderArguments(videoSettings, Path.Combine(testRoot, "preview.mp4"), true, true);
    Assert(previewArgs.Contains("h264_amf") && previewArgs.Any(x => x.Contains("min(1280,iw)") && x.Contains("min(720,ih)")),
        "Preview phải ưu tiên AMD AMF, giữ tỉ lệ và không upscale video nhỏ.");
    VideoRenderSettings rangedSettings = videoSettings with { VideoStartMs = 2000, VideoDurationMs = 4000 };
    IReadOnlyList<string> rangedArgs = VideoComposer.BuildRenderArguments(rangedSettings, Path.Combine(testRoot, "ranged-preview.mp4"), true, false);
    Assert(rangedArgs.Contains("-ss") && rangedArgs.Contains("2") && rangedArgs.Contains("-t") && rangedArgs.Contains("4"),
        "Preview theo vùng phải truyền start/duration giới hạn cho FFmpeg.");
    VideoPreviewRange sixSecondRange = VideoPreviewRangePlanner.Plan(0, 0, 20000);
    VideoPreviewRange shortRange = VideoPreviewRangePlanner.Plan(2000, 2500, 20000);
    Assert(sixSecondRange.StartMs == 0 && sixSecondRange.DurationMs == 6000 &&
           shortRange.DurationMs == 3000 && shortRange.EndMs <= 20000,
        "Preview range phải mặc định 6 giây và nới range ngắn lên tối thiểu 3 giây.");
    IReadOnlyList<string> fallbackArgs = VideoComposer.BuildRenderArguments(videoSettings, Path.Combine(testRoot, "fallback.mp4"), false, false);
    Assert(fallbackArgs.Contains("libx264") && fallbackArgs.Contains("+faststart"),
        "Xuất video phải có fallback CPU và MP4 faststart.");
    VideoMediaAsset[] mediaAssets =
    {
        new("asset-a", dummyVideo, VideoMediaAssetKind.Video, 4000),
        new("asset-b", secondVideo, VideoMediaAssetKind.Video, 3000)
    };
    VideoRenderSettings multiSettings = videoSettings with { MediaAssets = mediaAssets, MusicPath = music };
    IReadOnlyList<string> multiArgs = VideoComposer.BuildRenderArguments(multiSettings, Path.Combine(testRoot, "multi.mp4"), false, false);
    Assert(multiArgs.Count(x => x == "-i") == 4 && multiArgs.Any(x => x.Contains("concat=n=2:v=1:a=0[vout]")) &&
           multiArgs.Any(x => x.Contains("[3:a]volume=0.18[music_bus]")),
        "Multi-media render phải nối hai video và mix nhạc tùy chọn vào voice.");
    Assert(mediaAssets[0].DisplayLabel == "video.mp4" && mediaAssets[1].DisplayLabel == "second.mp4",
        "Media bin phải có nhãn filename ngắn, không lộ full path trong danh sách.");
    const string probeFixture = "Duration: 00:01:24.50, start: 0.000000, bitrate: 900 kb/s\n" +
        "Stream #0:0: Video: h264, yuv420p, 1920x1080, 30 fps\n" +
        "Stream #0:1: Audio: aac, 48000 Hz, stereo";
    MediaProbeResult probe = VideoComposer.ParseProbeOutput(dummyVideo, probeFixture);
    Assert(Math.Abs(probe.Duration.TotalSeconds - 84.5) < 0.001 && probe.Width == 1920 && probe.Height == 1080 && probe.HasAudio,
        "Probe phải đọc đúng duration, kích thước, FPS và audio stream.");
    string key1 = VideoComposer.BuildSettingsKey(videoSettings, true);
    string key2 = VideoComposer.BuildSettingsKey(videoSettings with { VoiceStartMs = 2600 }, true);
    Assert(key1 != key2, "Đổi offset phải làm preview cache key thay đổi.");
    var videoStateStore = new VideoEditorStateStore(testRoot);
    videoStateStore.Save(new VideoEditorState(1, dummyVideo, sourceWav, 2500, true, true, 0.25, 1, null));
    Assert(videoStateStore.Load()?.VoiceStartMs == 2500 && videoStateStore.Load()?.DuckOriginalAudio == true,
        "Trạng thái video phải lưu và tải lại đúng.");
    VideoVoiceClip[] sceneClips =
    {
        new("scene-1", sourceWav, 1000, 0, 900, 1, "Mở đầu"),
        new("scene-2", sourceWav, 3500, 1200, 1100, 0.9, "Kho bạc")
    };
    VideoRenderSettings sceneSettings = videoSettings with { VoiceClips = sceneClips };
    string sceneFilter = VideoComposer.BuildAudioFilter(sceneSettings);
    Assert(sceneFilter.Contains("[1:a]atrim=start=0:duration=0.9") &&
           sceneFilter.Contains("[2:a]atrim=start=1.2:duration=1.1") &&
           sceneFilter.Contains("adelay=3500:all=1") && sceneFilter.Contains("amix=inputs=2"),
        "Các câu phải được cắt từ WAV và đặt độc lập vào đúng mốc cảnh.");
    IReadOnlyList<string> sceneArgs = VideoComposer.BuildRenderArguments(sceneSettings, Path.Combine(testRoot, "scenes.mp4"), true, true);
    Assert(sceneArgs.Count(x => x == "-i") == 3,
        "Render hai câu phải có một input video và hai input audio độc lập.");
    VideoSceneState savedScene = new("scene-1", 3, "Kho bạc", "confident", 2500, 5200, 1200, 2100);
    videoStateStore.Save(new VideoEditorState(2, dummyVideo, sourceWav, 0, true, true, 0.25, 1, null, new[] { savedScene }));
    VideoEditorState? restoredSceneState = videoStateStore.Load();
    Assert(restoredSceneState?.SchemaVersion == 3 && restoredSceneState.Scenes?.Single().VideoStartMs == 2500,
        "Trạng thái video mới phải giữ danh sách câu đã đặt theo cảnh.");
    Assert(VideoComposer.RangesOverlap(1000, 2000, 2500, 1000) &&
           !VideoComposer.RangesOverlap(1000, 1500, 2500, 1000),
        "Timeline phải chặn câu chồng tiếng nhưng cho phép câu kế tiếp bắt đầu đúng lúc câu trước kết thúc.");
    videoStateStore.Save(new VideoEditorState(3, dummyVideo, sourceWav, 1200, true, true, 0.25, 1, null, null, true));
    Assert(videoStateStore.Load()?.WholeNarrationMode == true,
        "Trạng thái video phải nhớ người dùng đã chọn đặt cả bài thay vì từng câu.");
    Console.WriteLine("Video composer/state: 19/19 tests passed.");

    Assert(VideoWorkflowState.ResolveMode(false, 0) == VideoPlacementMode.Unplaced &&
           VideoWorkflowState.ResolveMode(true, 0) == VideoPlacementMode.WholeNarration &&
           VideoWorkflowState.ResolveMode(true, 1) == VideoPlacementMode.PerCue,
        "Video mode phải phân biệt chưa đặt, cả bài và từng câu.");
    AssertThrows<InvalidOperationException>(() => VideoExportGuard.ThrowIfOutputIsInput(videoSettings, dummyVideo),
        "Output trùng video nguồn phải bị từ chối trước FFmpeg.");
    var history = new BoundedUndoRedo<int>(50);
    for (int i = 0; i < 55; i++) history.Record(i);
    Assert(history.UndoCount == 50 && history.TryUndo(55, out int old) && old == 54,
        "Undo timeline phải giữ tối đa 50 entry và phục hồi entry gần nhất.");
    VideoSceneState subtitleScene = new("s", 1, "[happy] Xin chào <sigh>", "happy", 1200, 2500, 0, 1300);
    string srt = VideoSubtitleExporter.Format(VideoSubtitleExporter.FromPlacements(new[] { subtitleScene }));
    Assert(srt.Contains("00:00:01,200 --> 00:00:02,500") && srt.Contains("Xin chào") && !srt.Contains("[happy]"),
        "SRT phải dùng timing placement, Unicode và loại tag điều khiển.");
    var document = new VideoProjectDocument(1, "Demo", dummyVideo, sourceWav, 500, true, true, 0.25, 1,
        VideoPlacementMode.PerCue, new[] { subtitleScene }, 1200);
    string videoProjectPath = Path.Combine(testRoot, "demo.vangvideo.json");
    VideoProjectStore.Save(videoProjectPath, document);
    Assert(VideoProjectStore.Load(videoProjectPath).Scenes.Count == 1,
        "Dự án video có tên phải save/open round-trip.");
    VideoProjectDocument markedDocument = document with
    {
        Markers = new[] { new VideoTimelineMarker("m-in", "I", 1000), new VideoTimelineMarker("m-out", "O", 4200) },
        TimelineZoom = 2.0,
        TimelinePanMs = 1500,
        Assets = mediaAssets,
        MusicPath = music
    };
    VideoProjectStore.Save(videoProjectPath, markedDocument);
    VideoProjectDocument markedRoundTrip = VideoProjectStore.Load(videoProjectPath);
    Assert(markedRoundTrip.Markers.Count == 2 && markedRoundTrip.Markers[1].TimeMs == 4200 &&
           markedRoundTrip.TimelineZoom == 2.0 && markedRoundTrip.TimelinePanMs == 1500 &&
           markedRoundTrip.Assets.Count == 2 && markedRoundTrip.MusicPath == music,
        "Dự án phải round-trip marker, zoom, pan, media bin và nhạc.");
    string captionInput = "1\r\n00:00:01,250 --> 00:00:03,000\r\n[happy] Xin chào [quán A]\r\n\r\n2\r\n00:00:03,000 --> 00:00:04,125\r\nCâu kế\r\n";
    IReadOnlyList<VideoCaptionCue> captions = VideoSubtitleExporter.ParseCaptions(captionInput);
    Assert(captions.Count == 2 && captions[0].Id.Length == 32 && captions[0].StartMs == 1250 && captions[0].DurationMs == 1750 &&
           captions[0].Tag.Equals("happy", StringComparison.OrdinalIgnoreCase) && captions[0].Text.Contains("[quán A]"),
        "SRT phải parse stable ID, timing chuẩn, tag đã biết và bracket thường.");
    string captionRoundTrip = VideoSubtitleExporter.FormatCaptions(captions);
    Assert(captionRoundTrip.Contains("00:00:01,250 --> 00:00:03,000") && captionRoundTrip.Contains("[happy] Xin chào [quán A]") &&
           VideoSubtitleExporter.ParseCaptions(captionRoundTrip).Count == 2,
        "Caption SRT phải export/import round-trip không mất nội dung.");
    Assert(VideoSubtitleExporter.HasOverlap(new[] { captions[0], captions[1] }) == false &&
           VideoSubtitleExporter.HasOverlap(new[] { captions[0], captions[1] with { StartMs = 2900 } }),
        "Caption alignment phải phát hiện mốc chồng nhau.");
    VideoProjectDocument captionDocument = markedDocument with { Captions = captions };
    VideoProjectStore.Save(videoProjectPath, captionDocument);
    Assert(VideoProjectStore.Load(videoProjectPath).Captions.Count == 2,
        "Dự án phải round-trip danh sách caption M4B.");
    videoStateStore.Save(new VideoEditorState(3, dummyVideo, sourceWav, 0, true, true, 0.25, 1, null,
        null, false, null, null, null, null, 1, 0, null, null, captions));
    Assert(videoStateStore.Load()?.Captions?.Count == 2,
        "Autosave phải giữ caption và tương thích schema cũ.");
    Console.WriteLine("M4B caption/project: 4/4 tests passed.");
    Assert(VideoTimelineMath.ClampZoom(99) == VideoTimelineMath.MaxZoom &&
           VideoTimelineMath.XToTime(VideoTimelineMath.TimeToX(4200, 10000, 1000, 2, 1000), 1000, 10000, 2, 1000) == 4200,
        "Timeline math phải clamp zoom và đổi qua lại thời gian/x không lệch.");
    Assert(VideoTimelineMath.Snap(1800, new[] { 1000, 2000 }, 150) == 1800 &&
           VideoTimelineMath.Snap(1900, new[] { 1000, 2000 }, 150) == 2000,
        "Snap phải chỉ hút trong ngưỡng rõ ràng.");
    var markerHistory = new BoundedUndoRedo<VideoUndoState>(50);
    VideoUndoState beforeMarker = new(Array.Empty<VideoSceneState>(), false, 0, true, true, 0.25, 1,
        Array.Empty<VideoTimelineMarker>(), 1, 0);
    markerHistory.Record(beforeMarker);
    Assert(markerHistory.TryUndo(beforeMarker with { Markers = markedDocument.Markers, TimelineZoom = 2, TimelinePanMs = 1500 }, out VideoUndoState restoredMarker) &&
           restoredMarker.Markers?.Count == 0,
        "Undo marker/zoom phải phục hồi snapshot trước mutation.");
    string? fixtureDir = Environment.GetEnvironmentVariable("GPUVOICE_M4A_FIXTURE_DIR");
    string? ffmpegRoot = Environment.GetEnvironmentVariable("GPUVOICE_RUNTIME_ROOT");
    if (!string.IsNullOrWhiteSpace(fixtureDir) && !string.IsNullOrWhiteSpace(ffmpegRoot))
    {
        string fixtureVideo = Path.Combine(fixtureDir, "source-with-audio.mp4");
        string fixtureVoice = Path.Combine(fixtureDir, "voice.wav");
        string fixtureMusic = Path.Combine(fixtureDir, "voice.wav");
        string ffmpeg = Path.Combine(ffmpegRoot, "runtime", "ffmpeg.exe");
        if (File.Exists(fixtureVideo) && File.Exists(fixtureVoice) && File.Exists(ffmpeg))
        {
            var fixtureService = new FfmpegVideoService(ffmpeg, ffmpegRoot);
            var fixtureAssets = new[]
            {
                new VideoMediaAsset("fixture-a", fixtureVideo, VideoMediaAssetKind.Video, 6000),
                new VideoMediaAsset("fixture-b", fixtureVideo, VideoMediaAssetKind.Video, 6000)
            };
            var fixtureSettings = new VideoRenderSettings(fixtureVideo, fixtureVoice, 0, false, false, 0.25, 1, false,
                null, 0, 0, fixtureAssets, fixtureMusic);
            string fixtureOutput = Path.Combine(testRoot, "m4a-fixture.mp4");
            await fixtureService.RenderAsync(fixtureSettings, fixtureOutput, false, TimeSpan.FromSeconds(12), null, CancellationToken.None);
            MediaProbeResult fixtureProbe = await fixtureService.ProbeAsync(fixtureOutput, CancellationToken.None);
            Assert(File.Exists(fixtureOutput) && fixtureProbe.Duration.TotalSeconds > 10,
                "FFmpeg fixture phải nối được hai video thật thành output dài hơn 10 giây.");
            Console.WriteLine("M4A FFmpeg fixture: PASS — concat 2 video + music input.");
        }
    }
    Console.WriteLine("Video workflow UX safety: 10/10 tests passed.");
}
finally
{
    if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true);
}
