using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Line = System.Windows.Shapes.Line;
using Polygon = System.Windows.Shapes.Polygon;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace GPUVoiceWpf;

public partial class MainWindow : Window
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    // Keep projects, history, takes and diagnostics in one stable folder so a
    // new candidate EXE never starts with an empty library or splits data.
    // VANG_DATA_ROOT is an escape hatch for portable/QA runs.
    private readonly string _root = ResolveDataRoot();
    // Model/runtime/reference assets are shared across candidates.
    private readonly string _sharedAssetRoot = ResolveSharedAssetRoot();
    private readonly ObservableCollection<HistoryEntry> _history = new();
    private readonly ObservableCollection<VoiceProfile> _voices = new();
    private readonly ObservableCollection<SegmentEntry> _segments = new();
    private readonly ObservableCollection<GenerationJob> _generationQueue = new();
    private GenerationJob? _activeGeneration;
    private bool _processingQueue;
    private bool _workspaceBusy;
    private bool _cpuOnly;
    private bool _useSharedEngine;
    private IReadOnlyList<PronunciationRule> _pronunciationRules = Array.Empty<PronunciationRule>();
    private readonly ObservableCollection<VideoNarrationCue> _videoNarrationCues = new();
    private readonly ObservableCollection<VideoScenePlacement> _videoScenes = new();
    private readonly ObservableCollection<VideoMediaAsset> _videoMediaAssets = new();
    private readonly ObservableCollection<VideoTimelineMarker> _videoTimelineMarkers = new();
    private readonly ObservableCollection<VideoCaptionCue> _videoCaptions = new();
    private readonly MediaPlayer _player = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(20) };
    private readonly DispatcherTimer _elapsedTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _draftSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(800) };
    private readonly DispatcherTimer _videoSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly DispatcherTimer _playbackTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _videoPlaybackTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Stopwatch _watch = new();
    private readonly object _progressLock = new();
    private readonly PortableStateStore _stateStore;
    private readonly VoiceLibraryStore _voiceStore;
    private readonly SegmentCache _segmentCache;
    private readonly EnginePerformanceStore _performanceStore;
    private readonly FfmpegVideoService _videoService;
    private readonly VideoEditorStateStore _videoStateStore;
    private HwndSource? _windowSource;
    private readonly bool _skipEngineStart = Environment.GetEnvironmentVariable("GPUVOICE_SKIP_ENGINE") == "1";
    private Process? _serverProcess;
    private Mutex? _instanceMutex;
    private CancellationTokenSource? _generationCts;
    private CancellationTokenSource? _benchmarkCts;
    private CancellationTokenSource? _videoRenderCts;
    private CancellationTokenSource? _videoLoadCts;
    private int _videoLoadRevision;
    private string? _latestOutput;
    // The newest generated file and the history selection are intentionally
    // separate. Selecting an older result must never silently replace the
    // newest result used by Export, recovery, or the status bar.
    private string? _selectedHistoryPath;
    private int _serverPort;
    private int _segmentCurrent = 1, _segmentTotal = 1, _step, _steps = 24;
    private bool _engineReady;
    private bool _serverStarting;
    private bool _closing;
    private bool _restoringState;
    private string? _confirmedBackend;
    private string? _confirmedDeviceName;
    private HardwareProbeResult _hardwareProbe = HardwareProbeResult.Empty();
    private string? _scriptOverride;
    private string? _previewSegmentId;
    private string? _currentAudioPath;
    private TimeSpan _mediaDuration;
    private bool _isPaused;
    private string? _currentProjectPath;
    private DateTimeOffset _projectCreatedAt = DateTimeOffset.Now;
    private bool _pauseAfterCurrentSegment;
    private RecoveryManifest? _pendingResumeManifest;
    private string? _pendingResumeDirectory;
    private string? _engineIdentity;
    private EnginePerformanceProfile _performanceProfile = EnginePerformanceProfile.Default;
    private bool _activeNoFlashAttention;
    private bool _restoringPerformance;
    private bool _inspectorVisible = true;
    private bool _inspectorManuallyToggled;
    private IReadOnlyList<ProjectSegment>? _pendingProjectSegments;
    private string? _videoSourcePath;
    private string? _videoVoicePath;
    private string? _videoMusicPath;
    private string? _currentVideoProjectPath;
    private string? _videoProjectSavedSignature;
    private string? _videoPreviewPath;
    // Rendered preview files can represent a range of the source video. Keep
    // the source-time origin so placing a cue never treats preview-local 2s as
    // source 2s when it actually represents (for example) source 32s.
    private int _videoPreviewOriginMs;
    private MediaProbeResult? _videoSourceProbe;
    private TimeSpan _videoVoiceDuration;
    private TimeSpan _videoPreviewDuration;
    private bool _videoIsPlaying;
    private bool _updatingVideoSeek;
    private bool _videoSeekDragging;
    private bool _restoringVideoState;
    private bool _videoUiReady;
    private bool _videoPreviewDirty = true;
    private int? _videoSceneInMs;
    private int? _videoSceneOutMs;
    private int? _videoScenePreviewStartMs;
    private int? _videoScenePreviewEndMs;
    private int? _pendingVideoPlayheadMs;
    private bool _videoWholeNarrationMode;
    private readonly Line _playheadLine = new() { Stroke = Brushes.White, StrokeThickness = 1.5, Opacity = 0.9 };
    private readonly Line _videoPlayheadLine = new() { Stroke = Brushes.White, StrokeThickness = 1.4, Opacity = 0.9 };
    private readonly Line _videoVoicePlayheadLine = new() { Stroke = Brushes.White, StrokeThickness = 1.4, Opacity = 0.9 };
    private readonly BoundedUndoRedo<VideoUndoState> _videoHistory = new(50);
    private bool _applyingVideoHistory;
    private VideoUndoState? _pendingVideoGesture;
    private bool _videoTimelineNeedsRebuild = true;
    private string? _videoTimelineBuildSignature;
    private double _videoTimelineZoom = 1.0;
    private int _videoTimelinePanMs;
    private VideoScenePlacement? _videoTimelineDragScene;
    private int _videoTimelineDragOriginMs;
    private bool _videoTimelineDragging;
    private string? _videoRenderSnapshotKey;
    private MediaFileFingerprint? _videoRenderSnapshotVideo;
    private IReadOnlyList<MediaFileFingerprint> _videoRenderSnapshotAudio = Array.Empty<MediaFileFingerprint>();

    private static string ResolveSharedAssetRoot()
    {
        string? configured = Environment.GetEnvironmentVariable("VANG_SHARED_ROOT");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
            return Path.GetFullPath(configured);

        // Walk upward so a candidate under source\builds\... resolves to the
        // stable GPU Voice Desktop folder. A new portable folder can also put
        // a `shared` directory beside its executable.
        string? current = AppContext.BaseDirectory;
        var ancestors = new List<string>();
        for (int depth = 0; depth < 8 && !string.IsNullOrWhiteSpace(current); depth++)
        {
            ancestors.Add(current!);
            string shared = Path.Combine(current!, "shared");
            if (Directory.Exists(Path.Combine(shared, "models"))) return shared;
            current = Directory.GetParent(current!)?.FullName;
        }
        string? namedRoot = ancestors.FirstOrDefault(path =>
            string.Equals(Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)), "GPU Voice Desktop", StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(Path.Combine(path, "models")) && Directory.Exists(Path.Combine(path, "references")));
        if (namedRoot is not null) return namedRoot;
        string? rootWithAssets = ancestors.LastOrDefault(path =>
            Directory.Exists(Path.Combine(path, "models")) && Directory.Exists(Path.Combine(path, "references")));
        if (rootWithAssets is not null) return rootWithAssets;
        return AppContext.BaseDirectory;
    }

    private static string ResolveDataRoot()
    {
        string? configured = Environment.GetEnvironmentVariable("VANG_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);

        string? current = AppContext.BaseDirectory;
        for (int depth = 0; depth < 10 && !string.IsNullOrWhiteSpace(current); depth++)
        {
            if (string.Equals(Path.GetFileName(current.TrimEnd(Path.DirectorySeparatorChar)), "GPU Voice Desktop", StringComparison.OrdinalIgnoreCase))
                return current;
            current = Directory.GetParent(current)?.FullName;
        }
        return AppContext.BaseDirectory;
    }

    private string ResolveSharedAsset(string folder, string fileName)
    {
        // Prefer a runtime/model override shipped beside a candidate EXE. This
        // lets us test a rebuilt engine without replacing the stable shared
        // runtime; models and references still fall back to the shared root.
        string besideExecutable = Path.Combine(AppContext.BaseDirectory, folder, fileName);
        if (File.Exists(besideExecutable)) return besideExecutable;
        string shared = Path.Combine(_sharedAssetRoot, folder, fileName);
        if (File.Exists(shared)) return shared;
        return Path.Combine(_root, folder, fileName);
    }

    private string ResolveVoiceAsset(VoiceProfile profile, string relativePath)
    {
        if (!profile.BuiltIn) return Path.GetFullPath(Path.Combine(_root, relativePath));
        string shared = Path.Combine(_sharedAssetRoot, relativePath);
        if (File.Exists(shared)) return shared;
        return Path.GetFullPath(Path.Combine(_root, relativePath));
    }

    private string GetVoiceAudioPath(VoiceProfile profile) =>
        profile.BuiltIn ? ResolveVoiceAsset(profile, profile.AudioFile) : _voiceStore.GetAudioPath(profile);

    private string? GetVoiceCodesPath(VoiceProfile profile) =>
        string.IsNullOrWhiteSpace(profile.CodesFile)
            ? null
            : (profile.BuiltIn ? ResolveVoiceAsset(profile, profile.CodesFile) : _voiceStore.GetCodesPath(profile));

    private string SharedServerPath => Path.Combine(_sharedAssetRoot, "runtime", "tts-server.exe");
    private bool HasTwoEngines => File.Exists(SharedServerPath) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "runtime", "tts-server.exe")) &&
        !string.Equals(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), _sharedAssetRoot.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    private string ServerPath => _useSharedEngine ? SharedServerPath : ResolveSharedAsset("runtime", "tts-server.exe");
    private string FfmpegPath => ResolveSharedAsset("runtime", "ffmpeg.exe");
    private string ModelPath => ResolveSharedAsset("models", "omnivoice-base-Q8_0.gguf");
    private string CodecPath => ResolveSharedAsset("models", "omnivoice-tokenizer-Q8_0.gguf");
    private string ReferenceCodes => ResolveSharedAsset("references", "adam_9s.rvq");
    private string ReferenceText => ResolveSharedAsset("references", "adam_9s.txt");
    private string OutputDirectory => Path.Combine(_root, "outputs");
    private string TakeDirectory => Path.Combine(_root, "data", "takes");
    private string DraftProjectPath => Path.Combine(_root, "data", "draft_project_v2.json");
    private string VideoCacheDirectory => Path.Combine(_root, "data", "video-cache");
    private string VideoOutputDirectory => Path.Combine(OutputDirectory, "video");
    private Uri ServerBase => new($"http://127.0.0.1:{_serverPort}/");
    private string EffectiveEngineLabel
    {
        get
        {
            string backend = _confirmedBackend ?? (_cpuOnly ? "CPU" : "Tự động");
            return _activeNoFlashAttention ? $"{backend} · no-FA" : $"{backend} · mặc định";
        }
    }

    public MainWindow()
    {
        // Video controls can raise ValueChanged/Checked while XAML is being constructed.
        // Create their stateless services first so those startup events are always safe.
        _videoService = new FfmpegVideoService(FfmpegPath, _root);
        _videoStateStore = new VideoEditorStateStore(_root);
        InitializeComponent();
        VideoVoiceOffsetSlider.PreviewMouseLeftButtonDown += VideoEditGestureStarted;
        OriginalVolumeSlider.PreviewMouseLeftButtonDown += VideoEditGestureStarted;
        VoiceVolumeSlider.PreviewMouseLeftButtonDown += VideoEditGestureStarted;
        KeepOriginalAudioToggle.PreviewMouseLeftButtonDown += VideoEditGestureStarted;
        DuckOriginalAudioToggle.PreviewMouseLeftButtonDown += VideoEditGestureStarted;
        VideoVoiceOffsetSlider.PreviewMouseLeftButtonUp += VideoEditGestureFinished;
        OriginalVolumeSlider.PreviewMouseLeftButtonUp += VideoEditGestureFinished;
        VoiceVolumeSlider.PreviewMouseLeftButtonUp += VideoEditGestureFinished;
        KeepOriginalAudioToggle.PreviewMouseLeftButtonUp += VideoEditGestureFinished;
        DuckOriginalAudioToggle.PreviewMouseLeftButtonUp += VideoEditGestureFinished;
        VideoVoiceOffsetSlider.PreviewKeyDown += VideoEditKeyboardStarted;
        OriginalVolumeSlider.PreviewKeyDown += VideoEditKeyboardStarted;
        VoiceVolumeSlider.PreviewKeyDown += VideoEditKeyboardStarted;
        KeepOriginalAudioToggle.PreviewKeyDown += VideoEditKeyboardStarted;
        DuckOriginalAudioToggle.PreviewKeyDown += VideoEditKeyboardStarted;
        VideoSeekSlider.PreviewMouseLeftButtonDown += VideoSeek_MouseDown;
        VideoSeekSlider.PreviewMouseLeftButtonUp += VideoSeek_MouseUp;
        _stateStore = new PortableStateStore(_root);
        _voiceStore = new VoiceLibraryStore(_root);
        _segmentCache = new SegmentCache(_root);
        _performanceStore = new EnginePerformanceStore(_root);
        _performanceProfile = _performanceStore.Load();
        _activeNoFlashAttention = EngineModes.UsesNoFlashAttention(_performanceProfile.SelectedMode, _performanceProfile.BenchmarkWinner);
        Directory.CreateDirectory(OutputDirectory);
        Directory.CreateDirectory(TakeDirectory);
        Directory.CreateDirectory(VideoCacheDirectory);
        Directory.CreateDirectory(VideoOutputDirectory);
        HistoryList.ItemsSource = _history;
        VoiceSelector.ItemsSource = _voices;
        SegmentList.ItemsSource = _segments;
        GenerationQueueList.ItemsSource = _generationQueue;
        UpdateGenerationQueueUi();
        VideoNarrationCueList.ItemsSource = _videoNarrationCues;
        VideoSceneList.ItemsSource = _videoScenes;
        VideoMediaBinList.ItemsSource = _videoMediaAssets;
        VideoCaptionList.ItemsSource = _videoCaptions;
        try
        {
            foreach (VoiceProfile profile in _voiceStore.Load()) _voices.Add(profile);
        }
        catch (Exception ex)
        {
            _voices.Add(VoiceLibraryStore.CreateAdamProfile());
            Dispatcher.BeginInvoke(() => MessageBox.Show(this, ex.Message,
                "Thư viện giọng cần khôi phục", MessageBoxButton.OK, MessageBoxImage.Warning));
        }
        RestoreState();
        TryRestoreDraftProjectSegments();
        ApplyPerformanceProfileToUi();
        if (VoiceSelector.SelectedItem is null && _voices.Count > 0) VoiceSelector.SelectedIndex = 0;
        RefreshSegmentList();
        CharCount.Text = $"{ScriptBox.Text.Length:N0} ký tự · tự động lưu";
        RefreshHistory();
        CheckComponents();
        UpdateRecoveryButton();
        _elapsedTimer.Tick += (_, _) => ElapsedText.Text = _watch.IsRunning ? $"{_watch.Elapsed.TotalSeconds:0.0}s" : "";
        _draftSaveTimer.Tick += (_, _) =>
        {
            _draftSaveTimer.Stop();
            SaveState(showErrors: false);
            RefreshSegmentList();
            SaveSegmentWorkspace(showErrors: false);
        };
        _videoSaveTimer.Tick += (_, _) =>
        {
            _videoSaveTimer.Stop();
            SaveVideoEditorState();
        };
        _playbackTimer.Tick += (_, _) => UpdatePlaybackUi();
        _videoPlaybackTimer.Tick += (_, _) => UpdateVideoPlaybackUi();
        _player.MediaOpened += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _mediaDuration = _player.NaturalDuration.HasTimeSpan ? _player.NaturalDuration.TimeSpan : TimeSpan.Zero;
            _playbackTimer.Start();
            DrawWaveform();
            UpdatePlaybackUi();
        });
        _player.MediaEnded += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _playbackTimer.Stop();
            _isPaused = false;
            PlayButton.Content = "▶ Nghe";
            StopButton.IsEnabled = false;
            UpdatePlaybackUi();
        });
        SizeChanged += (_, _) =>
        {
            if (!_inspectorManuallyToggled) ApplyResponsiveLayout();
        };
        Loaded += async (_, _) =>
        {
            ApplyResponsiveLayout();
            QueueUiSnapshotIfRequested();
            // The shipped product is voice-first. Legacy video code remains in
            // the source for old project compatibility, but it must not probe,
            // restore or touch video files during normal startup.
            if (_skipEngineStart)
            {
                DeviceText.Text = "CHẾ ĐỘ KIỂM TRA UI · ENGINE CHƯA KHỞI ĐỘNG";
                SetDeviceColor("#E7B86D");
                SetProgress(0, "Kiểm tra giao diện · không nạp model");
                return;
            }
            if (!TryAcquireInstanceLock())
            {
                MessageBox.Show(this, "Vang Studio đang mở. Hãy đóng cửa sổ cũ trước khi chạy bản mới để tránh nạp hai model lên GPU.",
                    "Vang Studio đã chạy", MessageBoxButton.OK, MessageBoxImage.Information);
                Close();
                return;
            }
            _hardwareProbe = await HardwareProbeService.ProbeAsync();
            AppendLog($"[Thiết bị] {_hardwareProbe.Summary}");
            if (_hardwareProbe.Error is not null)
                AppendLog($"[Thiết bị] Không đọc được danh sách adapter: {_hardwareProbe.Error}");
            await StartServerAsync();
        };
        Closing += (_, e) =>
        {
            if (_generationQueue.Count > 0 && MessageBox.Show(this,
                $"Còn {_generationQueue.Count} bài chưa chạy. Thoát Vang sẽ bỏ các bài đang chờ. Bạn muốn thoát?",
                "Hàng đợi tạo giọng", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _closing = true;
            try { _instanceMutex?.ReleaseMutex(); } catch { }
            _instanceMutex?.Dispose();
            _instanceMutex = null;
            _draftSaveTimer.Stop();
            _videoSaveTimer.Stop();
            SaveState(showErrors: false);
            SaveSegmentWorkspace(showErrors: false);
            _generationCts?.Cancel();
            _benchmarkCts?.Cancel();
            _videoRenderCts?.Cancel();
            _videoLoadCts?.Cancel();
            StopServer();
            _player.Close();
            VideoPreviewElement.Close();
            _playbackTimer.Stop();
            _videoPlaybackTimer.Stop();
            _http.Dispose();
        };
        _videoUiReady = true;
        UpdateVideoWorkflowUi();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _windowSource?.AddHook(WindowMessageHook);
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowSource?.RemoveHook(WindowMessageHook);
        _windowSource = null;
        base.OnClosed(e);
    }

    private static IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmGetMinMaxInfo || lParam == IntPtr.Zero) return IntPtr.Zero;

        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;

        MinMaxInfo limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        limits.MaxPosition.X = info.Work.Left - info.Monitor.Left;
        limits.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
        limits.MaxSize.X = info.Work.Right - info.Work.Left;
        limits.MaxSize.Y = info.Work.Bottom - info.Work.Top;
        limits.MaxTrackSize = limits.MaxSize;
        Marshal.StructureToPtr(limits, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    private bool ComponentsReady() => new[] { ServerPath, ModelPath, CodecPath }.All(File.Exists);

    private IReadOnlyList<(string Label, string Path)> MissingEngineComponents() =>
        new[]
        {
            ("tts-server", ServerPath),
            ("model TTS", ModelPath),
            ("codec/tokenizer", CodecPath)
        }.Where(x => !File.Exists(x.Item2)).ToArray();

    private void CheckComponents()
    {
        IReadOnlyList<(string Label, string Path)> missing = MissingEngineComponents();
        bool ready = missing.Count == 0;
        bool optionalMissing = !File.Exists(FfmpegPath) || !File.Exists(ReferenceCodes) || !File.Exists(ReferenceText);
        DeviceText.Text = ready
            ? (optionalMissing ? "TỰ ĐỘNG · ENGINE CÓ THỂ CHẠY · THIẾU TÀI NGUYÊN PHỤ" : "TỰ ĐỘNG · CHỜ ENGINE XÁC NHẬN")
            : $"THIẾU THÀNH PHẦN BẮT BUỘC · {missing[0].Label.ToUpperInvariant()}";
        SetDeviceColor(ready ? "#E7B86D" : "#EE7777");
        DeviceText.ToolTip = ready
            ? (optionalMissing ? "Engine giọng đọc đủ. Một số tài nguyên phụ/giọng dựng sẵn có thể chưa có." : "Engine sẽ tự chọn backend tương thích rồi xác nhận thiết bị thực tế.")
            : string.Join(Environment.NewLine, missing.Select(x => $"{x.Label}: {x.Path}"));
        foreach (var item in missing)
            AppendLog($"[Thành phần bắt buộc] Thiếu {item.Label}: {item.Path}");
        if (!File.Exists(ReferenceCodes) || !File.Exists(ReferenceText))
            AppendLog("[Thư viện giọng] Thiếu reference Adam; engine vẫn có thể chạy để dùng giọng khác.");
        if (!File.Exists(FfmpegPath))
            AppendLog($"[Tài nguyên phụ] Thiếu ffmpeg: {FfmpegPath} (không chặn tạo giọng).");
        if (RetryEngineButton is not null) RetryEngineButton.Visibility = Visibility.Collapsed;
        GenerateButton.IsEnabled = PreviewButton.IsEnabled = false;
        BenchmarkButton.IsEnabled = false;
        EngineModeBox.IsEnabled = false;
    }

    private void SetDeviceColor(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        DeviceText.Foreground = brush;
        DeviceDot.Fill = brush;
    }

    private async Task StartServerAsync()
    {
        if (_closing || _serverStarting || _engineReady) return;
        if (!ComponentsReady()) { CheckComponents(); return; }
        _serverStarting = true;
        _engineReady = false;
        _confirmedBackend = null;
        _confirmedDeviceName = null;
        _engineIdentity = null;
        UpdateGenerationQueueUi();
        if (RetryEngineButton is not null) RetryEngineButton.Visibility = Visibility.Collapsed;
        GenerateButton.IsEnabled = PreviewButton.IsEnabled = false;
        DeviceText.Text = $"{EffectiveEngineLabel.ToUpperInvariant()} · ĐANG NẠP MODEL…";
        SetDeviceColor("#E7B86D");
        SetProgress(0, _cpuOnly ? "Đang nạp model bằng CPU…" : $"Đang tự chọn GPU/backend tương thích · {_hardwareProbe.Summary}");
        AppendLog($"[Vang Studio] Khởi động engine thường trực {EffectiveEngineLabel}…");

        try
        {
            StopServer();
            _serverPort = FindFreePort();
            var start = new ProcessStartInfo
            {
                FileName = ServerPath,
                WorkingDirectory = _root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            // Do not hardcode RX 6600 or Vulkan0. The native runtime loads all
            // available GGML backends and selects the best compatible device.
            // An advanced user may explicitly set VANG_FORCE_BACKEND for a
            // diagnostic run; it is never created by the app automatically.
            string? forcedBackend = _cpuOnly ? "CPU" : Environment.GetEnvironmentVariable("VANG_FORCE_BACKEND");
            if (!string.IsNullOrWhiteSpace(forcedBackend))
            {
                if (!Regex.IsMatch(forcedBackend, @"^[A-Za-z][A-Za-z0-9_.-]{0,31}$"))
                    throw new InvalidOperationException("VANG_FORCE_BACKEND không hợp lệ.");
                if (File.Exists(Path.Combine(Path.GetDirectoryName(ServerPath)!, "device-flag.txt")))
                    AddArg(start, "--device", forcedBackend.Trim());
                else
                    start.Environment["GGML_BACKEND"] = forcedBackend.Trim();
                AppendLog($"[Vang Studio] Đang thử backend được chỉ định: {forcedBackend.Trim()}.");
            }
            AddArg(start, "--model", ModelPath);
            AddArg(start, "--codec", CodecPath);
            AddArg(start, "--host", "127.0.0.1");
            AddArg(start, "--port", _serverPort.ToString());
            AddArg(start, "--lang", "Vietnamese");
            if (_activeNoFlashAttention) AddArg(start, "--no-fa");

            _serverProcess = new Process { StartInfo = start, EnableRaisingEvents = true };
            _serverProcess.OutputDataReceived += (_, a) => { if (a.Data is not null) HandleEngineLine(a.Data); };
            _serverProcess.ErrorDataReceived += (_, a) => { if (a.Data is not null) HandleEngineLine(a.Data); };
            if (!_serverProcess.Start()) throw new InvalidOperationException("Không thể khởi động engine OmniVoice.");
            _serverProcess.BeginOutputReadLine();
            _serverProcess.BeginErrorReadLine();

            bool live = false;
            for (int i = 0; i < 180 && !_closing; i++)
            {
                if (_serverProcess.HasExited) throw new InvalidOperationException($"Engine dừng với mã {_serverProcess.ExitCode}.");
                try
                {
                    using var healthTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var response = await _http.GetAsync(new Uri(ServerBase, "health"), healthTimeout.Token);
                    if (response.IsSuccessStatusCode) { live = true; break; }
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!_closing) { }
                await Task.Delay(500);
            }
            if (!live) throw new TimeoutException("Engine nạp model quá lâu.");

            int registeredVoices = await RegisterVoicesAsync();
            _engineReady = true;
            DeviceText.Text = _confirmedBackend is null
                ? "ENGINE SẴN SÀNG · ĐANG TỰ ĐỘNG"
                : $"ENGINE SẴNG · {RuntimeDeviceLabel()}";
            bool runtimeCpu = string.Equals(_confirmedBackend, "CPU", StringComparison.OrdinalIgnoreCase);
            SetDeviceColor(_confirmedBackend is null || runtimeCpu ? "#E7B86D" : "#8ED784");
            SetProgress(0, _confirmedBackend is null ? "Sẵn sàng · đang chờ backend xác nhận" : $"Sẵn sàng · {RuntimeDeviceLabel()}");
            GenerateButton.IsEnabled = PreviewButton.IsEnabled = _benchmarkCts is null;
            BenchmarkButton.IsEnabled = _benchmarkCts is null && !runtimeCpu;
            EngineModeBox.IsEnabled = _benchmarkCts is null;
            if (RetryEngineButton is not null) RetryEngineButton.Visibility = Visibility.Collapsed;
            UpdateRecoveryButton();
            AppendLog($"[Vang Studio] Engine thường trực sẵn sàng. Đã đăng ký {registeredVoices} giọng.");
        }
        catch (Exception ex)
        {
            StopServer();
            AppendLog($"[Vang Studio] Lỗi khởi động: {ex.Message}");
            DeviceText.Text = "ENGINE KHÔNG KHỞI ĐỘNG ĐƯỢC";
            SetDeviceColor("#EE7777");
            SetProgress(0, "Không thể nạp engine — xem Nhật ký kỹ thuật");
            BenchmarkButton.IsEnabled = false;
            EngineModeBox.IsEnabled = _benchmarkCts is null;
            if (RetryEngineButton is not null) RetryEngineButton.Visibility = Visibility.Visible;
        }
        finally
        {
            _serverStarting = false;
            RefreshPerformanceUi();
            UpdateGenerationQueueUi();
        }
    }

    private void ApplyPerformanceProfileToUi()
    {
        _restoringPerformance = true;
        try
        {
            string selected = EngineModes.Normalize(_performanceProfile.SelectedMode);
            EngineModeBox.SelectedItem = EngineModeBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(x => string.Equals(x.Tag?.ToString(), selected, StringComparison.Ordinal))
                ?? EngineModeBox.Items[0];
        }
        finally { _restoringPerformance = false; }
        RefreshPerformanceUi();
    }

    private void RefreshPerformanceUi()
    {
        string source = _performanceProfile.SelectedMode == EngineModes.Auto
            ? (_performanceProfile.BenchmarkWinner is null ? "tự động · chưa có benchmark" : "tự động · theo kết quả gần nhất")
            : "do bạn chọn";
        EffectiveEngineText.Text = $"Đang dùng: {EffectiveEngineLabel} ({source})";

        EngineBenchmarkResult? result = _performanceProfile.LastBenchmark;
        if (result is null)
        {
            BenchmarkDefaultText.Text = "—";
            BenchmarkNoFaText.Text = "—";
            BenchmarkLastRunText.Text = "Mỗi cấu hình chạy một lượt làm nóng và một lượt đo ở 12 bước.";
            return;
        }

        BenchmarkDefaultText.Text = FormatBenchmarkMeasurement(result.VulkanDefaultSeconds, result.VulkanDefaultRtf);
        BenchmarkNoFaText.Text = FormatBenchmarkMeasurement(result.VulkanNoFaSeconds, result.VulkanNoFaRtf);
        string winner = result.Winner == EngineModes.VulkanNoFlashAttention ? "backend no-FA" : "backend mặc định";
        BenchmarkLastRunText.Text = $"Đo {result.MeasuredAt.LocalDateTime:dd/MM/yyyy HH:mm} · giọng {result.VoiceName} · {result.Steps} bước · nhanh nhất: {winner}.";
        BenchmarkStatusText.Text = _performanceProfile.SelectedMode == EngineModes.Auto
            ? $"Đã chọn {winner} cho chế độ Tự động"
            : $"Đang dùng {EffectiveEngineLabel} theo lựa chọn thủ công";
    }

    private static string FormatBenchmarkMeasurement(double? seconds, double? rtf)
    {
        if (seconds is null || rtf is null) return "Lỗi";
        return $"{seconds:0.0}s\n{rtf:0.00}× RTF";
    }

    private async void EngineModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_restoringPerformance || _benchmarkCts is not null || EngineModeBox.SelectedItem is not ComboBoxItem item) return;
        string selected = EngineModes.Normalize(item.Tag?.ToString());
        bool nextNoFa = EngineModes.UsesNoFlashAttention(selected, _performanceProfile.BenchmarkWinner);
        _performanceProfile = _performanceProfile with { SelectedMode = selected };
        try { _performanceStore.Save(_performanceProfile); }
        catch (Exception ex) { AppendLog($"[Hiệu năng] Không lưu được cấu hình: {ex.Message}"); }
        RefreshPerformanceUi();

        if (nextNoFa == _activeNoFlashAttention || _generationCts is not null || _closing) return;
        _activeNoFlashAttention = nextNoFa;
        _engineIdentity = null;
        BenchmarkStatusText.Text = $"Đang chuyển sang {EffectiveEngineLabel}…";
        StopServer();
        await StartServerAsync();
        BenchmarkStatusText.Text = _engineReady ? $"Đã chuyển sang {EffectiveEngineLabel}" : "Không khởi động được cấu hình đã chọn";
        RefreshPerformanceUi();
    }

    private async void BenchmarkEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_workspaceBusy || _serverStarting || _cpuOnly ||
            string.Equals(_confirmedBackend, "CPU", StringComparison.OrdinalIgnoreCase)) return;
        if (VoiceSelector.SelectedItem is not VoiceProfile voice)
        {
            MessageBox.Show(this, "Hãy chọn một giọng trước khi đo hiệu năng.", "Đo hiệu năng", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        EnginePerformanceProfile previousProfile = _performanceProfile;
        bool previousNoFa = _activeNoFlashAttention;
        _benchmarkCts = new CancellationTokenSource();
        SetBenchmarkBusy(true);
        BenchmarkProgress.Value = 2;
        BenchmarkStatusText.Text = "Đang chuẩn bị bài đo trên GPU…";
        AppendLog("[Benchmark] Bắt đầu đo backend mặc định và no-FA · 12 bước.");

        try
        {
            BenchmarkMeasurement? normal = await TryBenchmarkConfigurationAsync(false, voice, _benchmarkCts.Token, 8, 43);
            BenchmarkMeasurement? noFa = await TryBenchmarkConfigurationAsync(true, voice, _benchmarkCts.Token, 53, 88);
            if (normal is null && noFa is null)
                throw new InvalidOperationException("Cả hai cấu hình đều không tạo được âm thanh kiểm tra.");

            string winner = noFa is null || (normal is not null && normal.Seconds <= noFa.Seconds)
                ? EngineModes.VulkanDefault
                : EngineModes.VulkanNoFlashAttention;
            var result = new EngineBenchmarkResult(DateTimeOffset.Now, voice.Name, 12,
                normal?.Seconds, normal?.Rtf, noFa?.Seconds, noFa?.Rtf, winner);
            _performanceProfile = new EnginePerformanceProfile(1, EngineModes.Auto, winner, result);
            _performanceStore.Save(_performanceProfile);
            _activeNoFlashAttention = winner == EngineModes.VulkanNoFlashAttention;
            _engineIdentity = null;
            ApplyPerformanceProfileToUi();

            BenchmarkProgress.Value = 93;
            BenchmarkStatusText.Text = $"Đã đo xong · đang nạp cấu hình thắng: {EffectiveEngineLabel}";
            StopServer();
            await StartServerAsync();
            if (!_engineReady) throw new InvalidOperationException("Đã đo xong nhưng không nạp lại được cấu hình thắng.");

            BenchmarkProgress.Value = 100;
            string winnerLabel = winner == EngineModes.VulkanNoFlashAttention ? "backend no-FA" : "backend mặc định";
            BenchmarkStatusText.Text = $"Hoàn tất · {winnerLabel} nhanh hơn và đã được bật";
            AppendLog($"[Benchmark] Hoàn tất. Chế độ thắng: {winnerLabel}.");
        }
        catch (OperationCanceledException) when (_closing)
        {
        }
        catch (Exception ex)
        {
            _performanceProfile = previousProfile;
            _activeNoFlashAttention = previousNoFa;
            _engineIdentity = null;
            ApplyPerformanceProfileToUi();
            BenchmarkProgress.Value = 0;
            BenchmarkStatusText.Text = $"Đo thất bại: {ex.Message}";
            AppendLog($"[Benchmark] Thất bại: {ex.Message}");
            if (!_closing) MessageBox.Show(this, ex.Message, "Không đo được hiệu năng", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _benchmarkCts.Dispose();
            _benchmarkCts = null;
            if (!_closing && !_engineReady)
            {
                StopServer();
                await StartServerAsync();
            }
            SetBenchmarkBusy(false);
            RefreshPerformanceUi();
        }
    }

    private async Task<BenchmarkMeasurement?> TryBenchmarkConfigurationAsync(bool noFlashAttention, VoiceProfile voice,
        CancellationToken token, int warmupProgress, int measuredProgress)
    {
        string label = noFlashAttention ? "backend no-FA" : "backend mặc định";
        try
        {
            token.ThrowIfCancellationRequested();
            _activeNoFlashAttention = noFlashAttention;
            _engineIdentity = null;
            StopServer();
            BenchmarkProgress.Value = Math.Max(2, warmupProgress - 5);
            BenchmarkStatusText.Text = $"Đang nạp {label}…";
            await StartServerAsync();
            token.ThrowIfCancellationRequested();
            if (!_engineReady) throw new InvalidOperationException($"Không khởi động được {label}.");

            BenchmarkProgress.Value = warmupProgress;
            BenchmarkStatusText.Text = $"{label} · lượt làm nóng GPU";
            _ = await RunBenchmarkSampleAsync(voice, 4101, token);

            BenchmarkProgress.Value = measuredProgress;
            BenchmarkStatusText.Text = $"{label} · đang đo lượt chính";
            BenchmarkMeasurement measurement = await RunBenchmarkSampleAsync(voice, 4102, token);
            AppendLog($"[Benchmark] {label}: {measurement.Seconds:0.00}s · RTF {measurement.Rtf:0.000}× · audio {measurement.AudioSeconds:0.00}s.");
            if (noFlashAttention)
                BenchmarkNoFaText.Text = FormatBenchmarkMeasurement(measurement.Seconds, measurement.Rtf);
            else
                BenchmarkDefaultText.Text = FormatBenchmarkMeasurement(measurement.Seconds, measurement.Rtf);
            return measurement;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppendLog($"[Benchmark] {label} lỗi: {ex.Message}");
            if (noFlashAttention) BenchmarkNoFaText.Text = "Lỗi";
            else BenchmarkDefaultText.Text = "Lỗi";
            return null;
        }
    }

    private async Task<BenchmarkMeasurement> RunBenchmarkSampleAsync(VoiceProfile voice, int seed, CancellationToken token)
    {
        var request = new
        {
            model = "omnivoice",
            input = "Xin chào, đây là phép đo tốc độ tạo giọng nói tiếng Việt trên máy này.",
            language = "Vietnamese",
            voice = voice.Name,
            instructions = "",
            response_format = "wav",
            seed,
            steps = 12
        };
        using var json = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        var stopwatch = Stopwatch.StartNew();
        using var response = await _http.PostAsync(new Uri(ServerBase, "v1/audio/speech"), json, token);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(token);
        stopwatch.Stop();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Engine trả lỗi {(int)response.StatusCode}: {Encoding.UTF8.GetString(bytes)}");

        string directory = Path.Combine(_root, "data", "benchmark");
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"sample_{Guid.NewGuid():N}.wav");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token);
            WaveInfo info = ReadWaveInfo(temporary);
            double bytesPerSecond = info.SampleRate * info.Channels * (info.BitsPerSample / 8D);
            double audioSeconds = info.DataLength / bytesPerSecond;
            if (audioSeconds <= 0) throw new InvalidOperationException("Engine trả về WAV không có âm thanh.");
            return new BenchmarkMeasurement(stopwatch.Elapsed.TotalSeconds, stopwatch.Elapsed.TotalSeconds / audioSeconds, audioSeconds);
        }
        finally { TryDelete(temporary); }
    }

    private void SetBenchmarkBusy(bool busy)
    {
        SetBusy(busy);
        BenchmarkButton.IsEnabled = !busy && _engineReady;
        EngineModeBox.IsEnabled = !busy;
        if (busy)
        {
            PauseJobButton.Visibility = Visibility.Collapsed;
            CancelButton.Visibility = Visibility.Collapsed;
            GenerateButton.Content = "Đang đo hiệu năng GPU…";
        }
    }

    private async Task<int> RegisterVoicesAsync()
    {
        int registered = 0;
        foreach (VoiceProfile profile in _voices)
        {
            try
            {
                await RegisterVoiceAsync(profile);
                registered++;
            }
            catch (Exception ex)
            {
                AppendLog($"[Thư viện giọng] Không đăng ký được '{profile.Name}': {ex.Message}");
            }
        }
        return registered;
    }

    private async Task RegisterVoiceAsync(VoiceProfile profile)
    {
        string referenceText = profile.Transcript;
        if (!string.IsNullOrWhiteSpace(profile.TranscriptFile))
        {
            string transcriptPath = ResolveVoiceAsset(profile, profile.TranscriptFile);
            referenceText = (await File.ReadAllTextAsync(transcriptPath, Encoding.UTF8)).Trim();
        }

        var payload = new Dictionary<string, object>
        {
            ["name"] = profile.Name,
            ["ref_text"] = referenceText
        };
        string? codesPath = GetVoiceCodesPath(profile);
        if (codesPath is not null)
            payload["rvq_b64"] = Convert.ToBase64String(await File.ReadAllBytesAsync(codesPath));
        else
            payload["wav_b64"] = Convert.ToBase64String(await File.ReadAllBytesAsync(GetVoiceAudioPath(profile)));

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(new Uri(ServerBase, "v1/audio/voices"), content);
        string body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(body);
    }

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if ((_workspaceBusy && _generationCts is null) || (_processingQueue && _activeGeneration is null) || _closing) return;
        if (_videoRenderCts is not null)
        {
            MessageBox.Show(this, "Video đang được render. Hãy chờ hoặc hủy render video trước khi tạo giọng để hai tác vụ không tranh GPU.",
                "Vang Studio", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        RecoveryManifest? resume = _pendingResumeManifest;
        string? resumeDirectory = _pendingResumeDirectory;
        _pendingResumeManifest = null;
        _pendingResumeDirectory = null;
        bool previewOnly = resume?.PreviewOnly ?? !string.IsNullOrWhiteSpace(_scriptOverride);
        string script = (resume?.Script ?? _scriptOverride ?? ScriptBox.Text).Trim();
        string? previewSegmentId = _previewSegmentId;
        _scriptOverride = null;
        _previewSegmentId = null;
        if (string.IsNullOrWhiteSpace(script))
        {
            MessageBox.Show(this, "Hãy nhập nội dung cần đọc.", "Vang Studio", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!_engineReady)
        {
            MessageBox.Show(this, "Engine đang nạp model. Chờ trạng thái MODEL ĐÃ NẠP rồi thử lại.", "Vang Studio", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        VoiceProfile? selectedVoice = resume is null
            ? VoiceSelector.SelectedItem as VoiceProfile
            : _voices.FirstOrDefault(x => x.Id == resume.VoiceId);
        if (selectedVoice is null)
        {
            MessageBox.Show(this, resume is null ? "Hãy chọn một giọng trong thư viện." : "Giọng của tác vụ phục hồi không còn trong thư viện.",
                "Chưa chọn giọng", MessageBoxButton.OK, MessageBoxImage.Information);
            UpdateRecoveryButton();
            return;
        }
        string voiceAsset = GetVoiceCodesPath(selectedVoice) ?? GetVoiceAudioPath(selectedVoice);
        if (!File.Exists(voiceAsset))
        {
            MessageBox.Show(this,
                $"Không tìm thấy dữ liệu âm mẫu của giọng '{selectedVoice.Name}'.\n\n{voiceAsset}\n\nHãy mở Thêm giọng để chọn lại âm mẫu hoặc chọn giọng khác.",
                "Thiếu dữ liệu giọng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!string.IsNullOrWhiteSpace(selectedVoice.TranscriptFile))
        {
            string transcriptPath = ResolveVoiceAsset(selectedVoice, selectedVoice.TranscriptFile);
            if (!File.Exists(transcriptPath))
            {
                MessageBox.Show(this,
                    $"Không tìm thấy transcript của giọng '{selectedVoice.Name}'.\n\n{transcriptPath}\n\nHãy chọn lại giọng hoặc bổ sung file transcript.",
                    "Thiếu transcript", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        if (!int.TryParse(SeedBox.Text.Trim(), out int requestedSeed) || requestedSeed < -1)
        {
            MessageBox.Show(this, "Seed phải là số nguyên từ -1 trở lên.", "Vang Studio", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        const int maxWaiting = 20;
        if (resume is null && _generationQueue.Count >= maxWaiting)
        {
            MessageBox.Show(this, $"Hàng đợi đã có {maxWaiting} bài. Hãy bỏ bớt hoặc chờ một bài bắt đầu.",
                "Hàng đợi đã đầy", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ScriptParseResult parsed;
        int steps;
        bool interpretTags = TagModeToggle.IsChecked == true;
        try
        {
            steps = resume?.Steps ?? int.Parse(new[] { TurboQuality, FastQuality, BalancedQuality, BestQuality }
                .First(x => x.IsChecked == true).Tag.ToString()!);
            string globalInstruction = ((ComboBoxItem)StyleBox.SelectedItem).Tag?.ToString() ?? "";
            double strength = double.Parse(((ComboBoxItem)TagStrengthBox.SelectedItem).Tag!.ToString()!, System.Globalization.CultureInfo.InvariantCulture);
            parsed = ScriptParser.Parse(script, interpretTags, globalInstruction, strength);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Kiểm tra kịch bản", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (parsed.UnknownTags.Count > 0)
        {
            MessageBox.Show(this,
                $"Các tag chưa được hỗ trợ: {string.Join(", ", parsed.UnknownTags.Select(x => $"[{x}]"))}.\n\nHãy sửa tag hoặc tắt 'Đọc tag'. Tool sẽ không âm thầm bỏ các tag này.",
                "Kiểm tra kịch bản", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_draftSaveTimer.IsEnabled && !previewOnly) RefreshSegmentList();
        var plan = resume?.Plan?.ToList() ?? new List<PlannedSpeech>();
        if (plan.Count == 0)
        {
            for (int i = 0; i < parsed.Segments.Count; i++)
            {
                SpeechSegment segment = parsed.Segments[i];
                SegmentEntry? workspace = previewSegmentId is not null && parsed.Segments.Count == 1
                    ? _segments.FirstOrDefault(x => x.Id == previewSegmentId)
                    : !previewOnly && i < _segments.Count ? _segments[i] : null;
                if (workspace?.Text != segment.Text) workspace = null;
                if (workspace is not null && !previewOnly)
                    segment = segment with { PauseAfterMs = workspace.PauseAfterMs };
                string engineText = string.IsNullOrWhiteSpace(workspace?.EngineText)
                    ? ScriptParser.BuildEngineText(segment) : workspace.EngineText.Trim();
                plan.Add(new PlannedSpeech(segment, PronunciationNormalizer.Apply(engineText, _pronunciationRules),
                    workspace?.Id));
            }
        }
        int seed = resume?.Seed ?? (requestedSeed < 0 ? Random.Shared.Next(0, int.MaxValue - Math.Max(plan.Count, 2)) : requestedSeed);
        if (plan.Count - 1 > int.MaxValue - seed)
        {
            MessageBox.Show(this, "Seed quá lớn so với số đoạn trong bài.", "Kiểm tra seed", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string safeVoiceName = Regex.Replace(selectedVoice.Name.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        if (safeVoiceName.Length == 0) safeVoiceName = "voice";
        string outputPrefix = previewOnly ? $"preview_{safeVoiceName}" : safeVoiceName;
        string outputPath = resume?.OutputPath ?? Path.Combine(OutputDirectory, $"{outputPrefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.wav");
        string work = resumeDirectory ?? Path.Combine(_root, "data", "recovery", $"job_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
        var snapshot = new RecoveryManifest(2, resume?.CreatedAt ?? DateTimeOffset.Now, script, outputPath,
            steps, resume?.Speed ?? SpeedSlider.Value, seed, resume?.CompletedSegments ?? 0, plan.Count,
            _confirmedBackend ?? "auto", selectedVoice.Id, selectedVoice.Name, interpretTags,
            TagStrengthBox.SelectedIndex, StyleBox.SelectedIndex, previewOnly, plan);
        var job = new GenerationJob(work, snapshot, selectedVoice, parsed.Notes, EarlyPlaybackToggle.IsChecked == true);
        if (resume is null && (_processingQueue || _generationQueue.Count > 0))
        {
            _generationQueue.Add(job);
            UpdateGenerationQueueUi();
            AppendLog($"[Hàng đợi] Đã thêm {job.Title} · {selectedVoice.Name}");
            return;
        }
        await RunGenerationQueueAsync(job);
    }

    private async Task<bool> RunGenerationAsync(GenerationJob job)
    {
        RecoveryManifest snapshot = job.Snapshot;
        IReadOnlyList<PlannedSpeech> plan = snapshot.Plan!;
        var segments = plan.Select(x => x.Segment).ToList();
        VoiceProfile selectedVoice = job.Voice;
        string work = job.WorkDirectory;
        string outputPath = snapshot.OutputPath;
        int seed = snapshot.Seed;
        bool previewOnly = snapshot.PreviewOnly;
        int steps = snapshot.Steps;
        try
        {
            if (!_voices.Contains(selectedVoice))
                throw new InvalidOperationException($"Giọng {selectedVoice.Name} đã thay đổi sau khi bài được thêm vào hàng đợi.");
            Directory.CreateDirectory(work);
            WriteRecoveryManifest(work, snapshot);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Không thể bắt đầu tạo giọng", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        _latestOutput = null;
        _segmentCurrent = 1;
        _segmentTotal = segments.Count;
        _step = 0;
        _steps = steps;
        _pauseAfterCurrentSegment = false;
        _generationCts = new CancellationTokenSource();
        SetBusy(true, allowQueue: true);
        AppendLog($"[{(previewOnly ? "Nghe thử" : "Toàn bài")}] giọng {selectedVoice.Name} · {segments.Count} đoạn · {steps} bước · seed {seed} · tốc độ nền {snapshot.Speed:0.00}×");
        foreach (string note in job.Notes) AppendLog($"[Lưu ý] {note}");
        foreach (var item in segments) AppendLog($"  [{item.Tag}] → instruct='{item.Instruction}' · nhịp {item.Pace:0.00}× · nghỉ {item.PauseAfterMs} ms");
        _watch.Restart();
        _elapsedTimer.Start();

        bool completed = false;
        bool paused = false;
        try
        {
            var rendered = new List<string>();
            _engineIdentity ??= await ComputeEngineIdentityAsync(_generationCts.Token);
            string voiceIdentity = ComputeVoiceIdentity(selectedVoice);
            for (int i = 0; i < segments.Count; i++)
            {
                _generationCts.Token.ThrowIfCancellationRequested();
                _segmentCurrent = i + 1;
                _step = 0;
                SpeechSegment segment = segments[i];
                SetProgress((int)(100D * i / segments.Count), $"Đoạn {_segmentCurrent}/{_segmentTotal} · {DisplayTag(segment.Tag)}");

                string final = Path.Combine(work, $"seg_{i:000}_final.wav");
                if (i < snapshot.CompletedSegments && File.Exists(final))
                {
                    _ = ReadWave(final);
                    rendered.Add(final);
                    AppendLog($"[Phục hồi] Dùng đoạn {i + 1} đã hoàn tất.");
                    continue;
                }

                int actualSeed = seed + i;
                string raw = Path.Combine(work, $"seg_{i:000}_raw.wav");
                string engineText = plan[i].EngineText;
                string cacheKey = SegmentCache.BuildKey(_engineIdentity, voiceIdentity, "Vietnamese",
                    "prosody-v3-native-cues", PronunciationNormalizer.Version, engineText,
                    segment.Instruction.Trim(), steps.ToString(), actualSeed.ToString());
                bool cacheHit = false;
                try
                {
                    cacheHit = _segmentCache.TryRestore(cacheKey, raw);
                    if (cacheHit)
                    {
                        _ = ReadWave(raw);
                        AppendLog($"[Cache] Đoạn {i + 1}: dùng lại audio thô, không chạy TTS.");
                    }
                }
                catch (Exception cacheError)
                {
                    TryDelete(raw);
                    _segmentCache.Remove(cacheKey);
                    AppendLog($"[Cache] Bỏ bản cache lỗi của đoạn {i + 1}: {cacheError.Message}");
                    cacheHit = false;
                }

                if (!cacheHit)
                {
                    var request = new
                    {
                        model = "omnivoice",
                        input = engineText,
                        language = "Vietnamese",
                        voice = selectedVoice.Name,
                        instructions = segment.Instruction,
                        response_format = "wav",
                        seed = actualSeed,
                        steps
                    };
                    using var json = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
                    using var response = await _http.PostAsync(new Uri(ServerBase, "v1/audio/speech"), json, _generationCts.Token);
                    byte[] bytes = await response.Content.ReadAsByteArrayAsync(_generationCts.Token);
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidOperationException($"Engine trả lỗi {(int)response.StatusCode}: {Encoding.UTF8.GetString(bytes)}");

                    string rawTemp = raw + ".tmp";
                    await File.WriteAllBytesAsync(rawTemp, bytes, _generationCts.Token);
                    File.Move(rawTemp, raw, overwrite: true);
                    _ = ReadWave(raw);
                    try { _segmentCache.Store(cacheKey, raw); }
                    catch (Exception cacheError) { AppendLog($"[Cache] Không lưu được đoạn {i + 1}: {cacheError.Message}"); }
                }

                double tempo = Math.Clamp(snapshot.Speed * segment.Pace, 0.55, 1.65);
                string finalTemp = final + ".tmp.wav";
                if (Math.Abs(tempo - 1D) > 0.015)
                    await ApplyTempoAsync(raw, finalTemp, tempo, _generationCts.Token);
                else
                    File.Copy(raw, finalTemp, overwrite: true);

                if (segment.PauseAfterMs > 0)
                    PcmWaveTools.AppendSilence(finalTemp, segment.PauseAfterMs);
                File.Move(finalTemp, final, overwrite: true);

                rendered.Add(final);
                WriteRecoveryManifest(work, snapshot with { CompletedSegments = i + 1 });
                if (!previewOnly && i == 0 && job.PlayFirstSentence)
                {
                    PlayFile(final, trackAsLatest: false);
                    AppendLog("[Nghe sớm] Đang phát câu đầu trong khi engine tiếp tục tạo phần còn lại.");
                }
                if (_pauseAfterCurrentSegment && i < segments.Count - 1)
                {
                    paused = true;
                    SetProgress((int)(100D * (i + 1) / segments.Count), $"Đã tạm dừng sau đoạn {i + 1}/{segments.Count}");
                    AppendLog("[Hàng đợi] Đã dừng an toàn sau đoạn hiện tại. Bấm Tiếp tục để làm phần còn lại.");
                    break;
                }
            }

            if (!paused)
            {
                ConcatenatePcmWavs(rendered, outputPath);
                WriteSegmentSidecars(outputPath, segments, rendered, seed);
                completed = true;
                _watch.Stop();
                _elapsedTimer.Stop();
                _latestOutput = outputPath;
                if (_draftSaveTimer.IsEnabled) RefreshSegmentList();
                var workspaceById = _segments.ToLookup(segment => segment.Id, StringComparer.Ordinal);
                for (int i = 0; i < rendered.Count; i++)
                {
                    if (plan[i].WorkspaceSegmentId is not string id) continue;
                    SegmentEntry? target = workspaceById[id].FirstOrDefault(segment => segment.Text == segments[i].Text);
                    if (target is null) continue;
                    string label = previewOnly ? $"Take {target.Takes.Count + 1}" : $"Bản toàn bài {DateTime.Now:HH:mm}";
                    try { RegisterTake(target, rendered[i], seed + i, selectedVoice, label); }
                    catch (Exception ex) { AppendLog($"[Take] Không lưu được take câu {i + 1}: {ex.Message}"); }
                }
                SetProgress(100, $"Hoàn tất {_segmentTotal} đoạn · {_watch.Elapsed.TotalSeconds:0.0} giây");
                PlayButton.IsEnabled = StopButton.IsEnabled = ExportButton.IsEnabled = true;
                RefreshHistory();
                if (_generationQueue.Count == 0) PlayFile(outputPath);
            }
        }
        catch (OperationCanceledException)
        {
            TryDelete(outputPath);
            SetProgress(0, "Đã hủy · đang khởi động lại engine");
            StopServer();
            _engineReady = false;
        }
        catch (Exception ex)
        {
            TryDelete(outputPath);
            TryDelete(Path.ChangeExtension(outputPath, ".srt"));
            TryDelete(Path.ChangeExtension(outputPath, ".segments.json"));
            AppendLog($"[Vang Studio] {ex.GetType().Name}: {ex.Message}");
            SetProgress(0, "Tạo giọng thất bại — xem Nhật ký kỹ thuật");
            if (!_closing)
            {
                if (_serverProcess is not { HasExited: false }) StopServer();
                MessageBox.Show(this, ex.Message, "Vang Studio", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _watch.Stop();
            _elapsedTimer.Stop();
            _generationCts.Dispose();
            _generationCts = null;
            if (completed)
                TryDeleteDirectory(work);
            else
                AppendLog($"[Khôi phục] Đã giữ các đoạn hoàn tất tại: {work}");
            SetBusy(false);
            UpdateRecoveryButton();
            if (!_engineReady && !_closing) await StartServerAsync();
        }
        return completed;
    }

    private async Task ApplyTempoAsync(string input, string output, double tempo, CancellationToken token)
    {
        var start = new ProcessStartInfo { FileName = FfmpegPath, WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        AddArg(start, "-hide_banner");
        AddArg(start, "-loglevel", "error");
        AddArg(start, "-y");
        AddArg(start, "-i", input);
        AddArg(start, "-filter:a", $"atempo={tempo.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)}");
        AddArg(start, "-ar", "24000");
        AddArg(start, "-ac", "1");
        AddArg(start, "-c:a", "pcm_s16le");
        AddArg(start, output);
        using var process = new Process { StartInfo = start };
        process.Start();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(); } catch { }
            throw;
        }
        string error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException($"FFmpeg không đổi được tốc độ: {error}");
    }

    private static void ConcatenatePcmWavs(IReadOnlyList<string> inputs, string output)
    {
        if (inputs.Count == 0) throw new InvalidOperationException("Không có đoạn âm thanh để ghép.");
        var parts = inputs.Select(ReadWaveInfo).ToList();
        WaveInfo first = parts[0];
        if (parts.Any(x => x.AudioFormat != first.AudioFormat || x.Channels != first.Channels || x.SampleRate != first.SampleRate || x.BitsPerSample != first.BitsPerSample))
            throw new InvalidOperationException("Các đoạn WAV không cùng định dạng.");
        long longDataSize = parts.Sum(x => (long)x.DataLength);
        if (longDataSize > int.MaxValue - 36) throw new InvalidOperationException("Bản WAV dài vượt giới hạn RIFF 32-bit. Hãy chia thành nhiều dự án.");
        int dataSize = (int)longDataSize;
        using var stream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataSize);
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write(first.AudioFormat);
        writer.Write(first.Channels);
        writer.Write(first.SampleRate);
        int blockAlign = first.Channels * first.BitsPerSample / 8;
        writer.Write(first.SampleRate * blockAlign);
        writer.Write((short)blockAlign);
        writer.Write(first.BitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataSize);
        writer.Flush();

        byte[] buffer = new byte[1024 * 1024];
        for (int i = 0; i < inputs.Count; i++)
        {
            WaveInfo part = parts[i];
            using var source = new FileStream(inputs[i], FileMode.Open, FileAccess.Read, FileShare.Read);
            source.Position = part.DataOffset;
            int remaining = part.DataLength;
            while (remaining > 0)
            {
                int read = source.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                if (read <= 0) throw new EndOfStreamException($"WAV bị thiếu dữ liệu: {Path.GetFileName(inputs[i])}");
                stream.Write(buffer, 0, read);
                remaining -= read;
            }
        }
    }

    private static WavePart ReadWave(string path)
    {
        WaveInfo info = ReadWaveInfo(path);
        byte[] data = new byte[info.DataLength];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        stream.Position = info.DataOffset;
        int offset = 0;
        while (offset < data.Length)
        {
            int read = stream.Read(data, offset, data.Length - offset);
            if (read <= 0) throw new EndOfStreamException($"WAV bị thiếu dữ liệu: {Path.GetFileName(path)}");
            offset += read;
        }
        return new WavePart(info.AudioFormat, info.Channels, info.SampleRate, info.BitsPerSample, data);
    }

    private static WaveInfo ReadWaveInfo(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        if (stream.Length < 44 || Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF")
            throw new InvalidOperationException($"WAV không hợp lệ: {Path.GetFileName(path)}");
        _ = reader.ReadInt32();
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE")
            throw new InvalidOperationException($"WAV không hợp lệ: {Path.GetFileName(path)}");

        short format = 0, channels = 0, bits = 0;
        int rate = 0, dataLength = 0;
        long dataOffset = 0;
        while (stream.Position + 8 <= stream.Length)
        {
            string id = Encoding.ASCII.GetString(reader.ReadBytes(4));
            int size = reader.ReadInt32();
            long start = stream.Position;
            if (size < 0 || start + size > stream.Length) break;
            if (id == "fmt " && size >= 16)
            {
                format = reader.ReadInt16();
                channels = reader.ReadInt16();
                rate = reader.ReadInt32();
                stream.Position = start + 14;
                bits = reader.ReadInt16();
            }
            else if (id == "data")
            {
                dataOffset = start;
                dataLength = size;
            }
            stream.Position = start + size + (size & 1);
        }
        if (dataLength <= 0 || format != 1 || channels <= 0 || rate <= 0 || bits != 16)
            throw new InvalidOperationException($"WAV phải là PCM 16-bit: {Path.GetFileName(path)}");
        return new WaveInfo(format, channels, rate, bits, dataOffset, dataLength);
    }

    private string RuntimeDeviceLabel()
    {
        string backend = string.IsNullOrWhiteSpace(_confirmedBackend) ? "AUTO" : _confirmedBackend.ToUpperInvariant();
        string device = string.IsNullOrWhiteSpace(_confirmedDeviceName) ? "thiết bị đã chọn" : _confirmedDeviceName;
        string fa = _activeNoFlashAttention ? " · NO-FA" : "";
        return $"{backend} · {device}{fa}";
    }

    private void HandleEngineLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        Match backend = Regex.Match(line, @"\[Load\].* backend:\s*(?<name>[A-Za-z][A-Za-z0-9_.-]*)", RegexOptions.IgnoreCase);
        if (backend.Success)
        {
            _confirmedBackend = backend.Groups["name"].Value;
            Match device = Regex.Match(line, @"device:\s*(?<name>[^\s(]+)\s*\((?<description>[^)]*)\)", RegexOptions.IgnoreCase);
            _confirmedDeviceName = device.Success
                ? device.Groups["description"].Value.Trim()
                : "runtime device";
            Dispatcher.BeginInvoke(() =>
            {
                bool cpu = string.Equals(_confirmedBackend, "CPU", StringComparison.OrdinalIgnoreCase);
                DeviceText.Text = cpu ? $"ENGINE · CPU FALLBACK · {_confirmedDeviceName}" : $"ENGINE · {RuntimeDeviceLabel()}";
                SetDeviceColor(cpu ? "#E7B86D" : "#8ED784");
            });
        }
        lock (_progressLock)
        {
            var step = Regex.Match(line, @"\[MaskGIT-Step\] (\d+)/(\d+)");
            if (step.Success) { _step = int.Parse(step.Groups[1].Value); _steps = int.Parse(step.Groups[2].Value); }
            int progress = Math.Min(99, (int)(100D * ((_segmentCurrent - 1) + Math.Min((double)_step / Math.Max(_steps, 1), 1D)) / Math.Max(_segmentTotal, 1)));
            string message = _generationCts is not null ? $"Đoạn {_segmentCurrent}/{_segmentTotal} · bước {_step}/{_steps}" : $"Đang nạp engine · {EffectiveEngineLabel}";
            Dispatcher.BeginInvoke(() => { AppendLog(line); if (_generationCts is not null) SetProgress(progress, message); });
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is null) return;
        SetProgress((int)GenerationProgress.Value, "Đang hủy…");
        _generationCts.Cancel();
    }

    private void PauseJob_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is null || _pauseAfterCurrentSegment) return;
        _pauseAfterCurrentSegment = true;
        PauseJobButton.IsEnabled = false;
        SetProgress((int)GenerationProgress.Value, "Sẽ tạm dừng an toàn sau đoạn đang chạy…");
    }

    private async void ResumeJob_Click(object sender, RoutedEventArgs e)
    {
        if (_processingQueue || _workspaceBusy || !_engineReady || _closing) return;
        (string Directory, RecoveryManifest Manifest)? recovery = FindLatestRecovery();
        if (recovery is null)
        {
            UpdateRecoveryButton();
            MessageBox.Show(this, "Không có tác vụ P2 nào đang chờ tiếp tục.", "Phục hồi", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RecoveryManifest manifest = recovery.Value.Manifest;
        VoiceProfile? voice = _voices.FirstOrDefault(x => x.Id == manifest.VoiceId);
        if (voice is null)
        {
            MessageBox.Show(this, $"Không thể tiếp tục vì giọng '{manifest.VoiceName}' không còn trong thư viện.",
                "Phục hồi", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (manifest.Plan is { Count: > 0 })
        {
            var job = new GenerationJob(recovery.Value.Directory, manifest, voice, Array.Empty<string>(), false);
            await RunGenerationQueueAsync(job);
            return;
        }

        _restoringState = true;
        try
        {
            ScriptBox.Text = manifest.Script;
            SeedBox.Text = manifest.Seed.ToString();
            SpeedSlider.Value = Math.Clamp(manifest.Speed, SpeedSlider.Minimum, SpeedSlider.Maximum);
            TagModeToggle.IsChecked = manifest.InterpretTags;
            TagStrengthBox.SelectedIndex = Math.Clamp(manifest.TagStrengthIndex, 0, TagStrengthBox.Items.Count - 1);
            StyleBox.SelectedIndex = Math.Clamp(manifest.StyleIndex, 0, StyleBox.Items.Count - 1);
            RadioButton? quality = new[] { TurboQuality, FastQuality, BalancedQuality, BestQuality }
                .FirstOrDefault(x => x.Tag?.ToString() == manifest.Steps.ToString());
            if (quality is not null) quality.IsChecked = true;
            VoiceSelector.SelectedItem = voice;
        }
        finally { _restoringState = false; }

        _pendingResumeDirectory = recovery.Value.Directory;
        _pendingResumeManifest = manifest;
        RefreshSegmentList();
        Generate_Click(sender, e);
    }

    private void StopServer()
    {
        try { if (_serverProcess is { HasExited: false }) _serverProcess.Kill(entireProcessTree: true); } catch { }
        try { _serverProcess?.Dispose(); } catch { }
        _serverProcess = null;
        _engineReady = false;
    }

    private void SetBusy(bool busy, bool allowQueue = false)
    {
        _workspaceBusy = busy;
        GenerateButton.IsEnabled = (!busy || allowQueue) && _engineReady;
        PreviewButton.IsEnabled = !busy && _engineReady;
        ResumeJobButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        PauseJobButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        PauseJobButton.IsEnabled = busy && !_pauseAfterCurrentSegment;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ScriptBox.IsReadOnly = busy && !allowQueue;
        TurboQuality.IsEnabled = FastQuality.IsEnabled = BalancedQuality.IsEnabled = BestQuality.IsEnabled = !busy || allowQueue;
        StyleBox.IsEnabled = SeedBox.IsEnabled = SpeedSlider.IsEnabled = TagModeToggle.IsEnabled = TagStrengthBox.IsEnabled = !busy || allowQueue;
        VoiceSelector.IsEnabled = !busy || allowQueue;
        AddVoiceButton.IsEnabled = ListenVoiceButton.IsEnabled = !busy;
        BenchmarkButton.IsEnabled = !busy && _engineReady &&
            !string.Equals(_confirmedBackend, "CPU", StringComparison.OrdinalIgnoreCase);
        EngineModeBox.IsEnabled = !busy && _benchmarkCts is null;
        UpdateGenerationQueueUi();
        UpdateGenerationTransportVisibility();
        if (!busy) UpdateRecoveryButton();
    }

    private void SetProgress(int value, string message)
    {
        GenerationProgress.Value = Math.Clamp(value, 0, 100);
        StatusText.Text = message;
        PercentText.Text = $"{Math.Clamp(value, 0, 100)}%";
    }

    private void AppendLog(string line)
    {
        if (LogBox.Text == "Chưa có hoạt động.") LogBox.Clear();
        string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}";
        LogBox.AppendText(entry + Environment.NewLine);
        LogBox.ScrollToEnd();
        try
        {
            string directory = Path.Combine(_root, "data", "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, $"vang_{DateTime.Now:yyyyMMdd}.log"), entry + Environment.NewLine, Encoding.UTF8);
        }
        catch { /* diagnostics must never interrupt speech generation */ }
    }

    private void RefreshHistory()
    {
        _history.Clear();
        string query = HistorySearchBox?.Text?.Trim() ?? string.Empty;
        IEnumerable<string> files = Directory.EnumerateFiles(OutputDirectory, "*.wav")
            .OrderByDescending(File.GetLastWriteTime)
            .Where(path => query.Length == 0 || Path.GetFileName(path).Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(60);
        foreach (string path in files)
            _history.Add(new HistoryEntry(path, Path.GetFileName(path), File.GetLastWriteTime(path).ToString("dd/MM HH:mm")));
    }

    private void InsertTag_Click(object sender, RoutedEventArgs e)
    {
        if (ScriptBox.IsReadOnly || sender is not Button { Tag: string tag }) return;
        string token = $"[{tag}] ";
        int start = ScriptBox.SelectionStart;
        ScriptBox.Text = ScriptBox.Text.Insert(start, token);
        ScriptBox.SelectionStart = start + token.Length;
        ScriptBox.Focus();
    }

    private void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpeedValue is not null) SpeedValue.Text = $"{e.NewValue:0.00}×";
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_isPaused && _currentAudioPath is not null)
        {
            PauseVideoForAudioPlayback();
            _player.Play();
            _isPaused = false;
            _playbackTimer.Start();
            PlayButton.Content = "▶ Nghe";
            StopButton.IsEnabled = true;
            return;
        }
        PlaySelectedOrLatest();
    }
    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _player.Pause();
        _isPaused = true;
        _playbackTimer.Stop();
        PlayButton.Content = "▶ Tiếp";
        StopButton.IsEnabled = false;
        UpdatePlaybackUi();
    }
    private void History_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => PlaySelectedOrLatest();
    private void History_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryEntry entry)
        {
            _selectedHistoryPath = entry.Path;
            PlayButton.IsEnabled = StopButton.IsEnabled = ExportButton.IsEnabled = true;
        }
        else
        {
            _selectedHistoryPath = null;
        }
    }

    private void PlaySelectedOrLatest()
    {
        string? path = _selectedHistoryPath ?? _latestOutput;
        if (path is null || !File.Exists(path)) { MessageBox.Show(this, "Chưa có tệp WAV để nghe.", "Vang Studio", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        PlayFile(path);
    }

    private void PlayFile(string path, bool trackAsLatest = true)
    {
        try
        {
            PauseVideoForAudioPlayback();
            _player.Stop();
            _player.Open(new Uri(path, UriKind.Absolute));
            _player.Play();
            _currentAudioPath = path;
            _mediaDuration = TimeSpan.Zero;
            _isPaused = false;
            if (trackAsLatest) _latestOutput = path;
            if (trackAsLatest) _selectedHistoryPath = path;
            PlayButton.Content = "▶ Nghe";
            PlayButton.IsEnabled = StopButton.IsEnabled = true;
            if (trackAsLatest) ExportButton.IsEnabled = true;
            DrawWaveform();
        }
        catch (Exception ex) { MessageBox.Show(this, $"Không thể phát WAV: {ex.Message}", "Vang Studio", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void PauseVideoForAudioPlayback()
    {
        if (!_videoIsPlaying) return;
        VideoPreviewElement.Pause();
        _videoIsPlaying = false;
        VideoPlayButton.Content = "▶";
        _videoPlaybackTimer.Stop();
    }

    private void UpdatePlaybackUi()
    {
        TimeSpan position = _player.Position;
        PlaybackTimeText.Text = $"{FormatTime(position)} / {FormatTime(_mediaDuration)}";
        double ratio = _mediaDuration.TotalMilliseconds <= 0 ? 0 : Math.Clamp(position.TotalMilliseconds / _mediaDuration.TotalMilliseconds, 0, 1);
        double x = ratio * Math.Max(0, WaveformCanvas.ActualWidth);
        _playheadLine.X1 = _playheadLine.X2 = x;
        _playheadLine.Y1 = 0;
        _playheadLine.Y2 = Math.Max(0, WaveformCanvas.ActualHeight);
    }

    private void DrawWaveform()
    {
        WaveformCanvas.Children.Clear();
        if (_currentAudioPath is null || !File.Exists(_currentAudioPath) || WaveformCanvas.ActualWidth < 10 || WaveformCanvas.ActualHeight < 10)
        {
            WaveformCanvas.Children.Add(_playheadLine);
            return;
        }
        try
        {
            WavePart wave = ReadWave(_currentAudioPath);
            int bins = Math.Clamp((int)WaveformCanvas.ActualWidth, 80, 600);
            int sampleCount = wave.Data.Length / 2;
            var peaks = new double[bins];
            for (int bin = 0; bin < bins; bin++)
            {
                int start = bin * sampleCount / bins;
                int end = Math.Max(start + 1, (bin + 1) * sampleCount / bins);
                int peak = 0;
                for (int sample = start; sample < end && sample * 2 + 1 < wave.Data.Length; sample++)
                    peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(wave.Data, sample * 2)));
                peaks[bin] = peak / 32768D;
            }

            double width = WaveformCanvas.ActualWidth;
            double middle = WaveformCanvas.ActualHeight / 2;
            var polygon = new Polygon { Fill = new SolidColorBrush(Color.FromArgb(150, 220, 134, 164)) };
            for (int i = 0; i < bins; i++) polygon.Points.Add(new Point(i * width / (bins - 1), middle - peaks[i] * middle * 0.86));
            for (int i = bins - 1; i >= 0; i--) polygon.Points.Add(new Point(i * width / (bins - 1), middle + peaks[i] * middle * 0.86));
            WaveformCanvas.Children.Add(polygon);
        }
        catch { }
        WaveformCanvas.Children.Add(_playheadLine);
        UpdatePlaybackUi();
    }

    private void WaveformCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawWaveform();
    private void WaveformCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_mediaDuration <= TimeSpan.Zero || WaveformCanvas.ActualWidth <= 0) return;
        double ratio = Math.Clamp(e.GetPosition(WaveformCanvas).X / WaveformCanvas.ActualWidth, 0, 1);
        _player.Position = TimeSpan.FromMilliseconds(_mediaDuration.TotalMilliseconds * ratio);
        _player.Play();
        _isPaused = false;
        _playbackTimer.Start();
        StopButton.IsEnabled = true;
        PlayButton.Content = "▶ Nghe";
        UpdatePlaybackUi();
    }

    private static string FormatTime(TimeSpan time) => $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(OutputDirectory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{OutputDirectory}\"") { UseShellExecute = true });
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        // Export the explicit current result first. A selected old history item
        // must not silently replace the audio that was just generated.
        string? source = _latestOutput ?? _selectedHistoryPath;
        if (source is null || !File.Exists(source))
        {
            MessageBox.Show(this, "Chưa có WAV hoàn chỉnh để xuất.", "Xuất file", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Xuất âm thanh hoặc phụ đề",
            Filter = "Âm thanh WAV (*.wav)|*.wav|Âm thanh MP3 (*.mp3)|*.mp3|Phụ đề SRT mức đoạn (*.srt)|*.srt",
            InitialDirectory = OutputDirectory,
            FileName = Path.GetFileNameWithoutExtension(source) + ".wav",
            DefaultExt = ".wav",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;

        ExportButton.IsEnabled = false;
        try
        {
            string extension = dialog.FilterIndex switch { 2 => ".mp3", 3 => ".srt", _ => ".wav" };
            string destination = Path.ChangeExtension(dialog.FileName, extension);
            if (extension == ".mp3")
            {
                SetProgress((int)GenerationProgress.Value, "Đang mã hóa MP3 192 kbps…");
                await ExportMp3Async(source, destination);
            }
            else if (extension == ".srt")
            {
                string sidecar = Path.ChangeExtension(source, ".srt");
                if (!File.Exists(sidecar))
                    throw new InvalidOperationException("Bản WAV này chưa có dữ liệu thời gian theo đoạn. Hãy tạo lại bằng bản P2 để xuất SRT.");
                if (!string.Equals(Path.GetFullPath(sidecar), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                    File.Copy(sidecar, destination, overwrite: true);
            }
            else if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                File.Copy(source, destination, overwrite: true);

            SetProgress((int)GenerationProgress.Value, $"Đã xuất: {Path.GetFileName(destination)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Không xuất được file", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { ExportButton.IsEnabled = (_latestOutput is not null && File.Exists(_latestOutput)) || (_selectedHistoryPath is not null && File.Exists(_selectedHistoryPath)); }
    }

    private async void ChooseVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        var dialog = new OpenFileDialog
        {
            Title = "Chọn video đã dựng từ CapCut",
            Filter = "Video (*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v)|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v|Tất cả tệp (*.*)|*.*",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        string path = dialog.FileName;
        if (_videoSourcePath is not null &&
            !string.Equals(Path.GetFullPath(_videoSourcePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) &&
            !ConfirmDiscardOrSaveVideoProject())
            return;
        await LoadVideoSourceAsync(path, showErrors: true);
        if (!string.Equals(_videoSourcePath, path, StringComparison.OrdinalIgnoreCase) || _videoSourceProbe is null) return;

        // The CapCut-first workflow has exactly one visual source. Keep one
        // compatibility asset for old project serialization, but never expose
        // a multi-media bin or silently concatenate files here.
        _videoMediaAssets.Clear();
        _videoMediaAssets.Add(new VideoMediaAsset("primary", path, VideoMediaAssetKind.Video,
            (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds)));
        _videoMusicPath = null;
        VideoMusicNameText.Text = string.Empty;
        VideoRenderStatusText.Text = "Đã chọn video · chọn bản đọc rồi đặt từng câu vào cảnh";
        MarkVideoPreviewDirty(VideoRenderStatusText.Text);
        ScheduleVideoStateSave();
    }

    private static bool IsImageFile(string path) => new[] { ".png", ".jpg", ".jpeg", ".bmp" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    private static bool IsVideoFile(string path) => new[] { ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    private static bool IsVideoOrImageFile(string path) => IsVideoFile(path) || IsImageFile(path);

    private void ChooseVideoMusic_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        var dialog = new OpenFileDialog { Title = "Thêm nhạc hoặc SFX", Filter = "Âm thanh (*.wav;*.mp3;*.m4a;*.aac)|*.wav;*.mp3;*.m4a;*.aac|Tất cả tệp (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        _videoMusicPath = dialog.FileName;
        VideoMusicNameText.Text = Path.GetFileName(_videoMusicPath);
        MarkVideoPreviewDirty("Đã thêm nhạc/SFX · tạo lại bản xem trước để kiểm tra.");
        ScheduleVideoStateSave();
    }

    private async Task LoadVideoSourceAsync(string path, bool showErrors)
    {
        int revision = Interlocked.Increment(ref _videoLoadRevision);
        _videoLoadCts?.Cancel();
        _videoLoadCts?.Dispose();
        _videoLoadCts = new CancellationTokenSource();
        CancellationToken loadToken = _videoLoadCts.Token;
        try
        {
            VideoRenderStatusText.Text = "Đang đọc thông tin video…";
            MediaProbeResult probe = await _videoService.ProbeAsync(path, loadToken);
            if (revision != _videoLoadRevision || loadToken.IsCancellationRequested) return;
            bool sourceChanged = !string.Equals(_videoSourcePath, path, StringComparison.OrdinalIgnoreCase);
            _videoSourcePath = path;
            _videoSourceProbe = probe;
            if (sourceChanged && !_restoringVideoState)
            {
                _videoHistory.Clear();
                _videoScenes.Clear();
                _videoWholeNarrationMode = false;
                _videoSceneInMs = _videoSceneOutMs = null;
                UpdateSceneRangeUi();
            }
            VideoSourceNameText.Text = Path.GetFileName(path);
            VideoSourceInfoText.Text = $"{probe.Width}×{probe.Height} · {probe.FramesPerSecond:0.##} fps · {FormatVideoDuration(probe.Duration)} · {(probe.HasAudio ? "có tiếng gốc" : "không có tiếng")}";
            VideoVoiceOffsetSlider.Maximum = Math.Max(1, probe.Duration.TotalSeconds);
            VideoEmptyState.Visibility = Visibility.Collapsed;
            LoadVideoIntoPlayer(path, isRenderedPreview: false);
            MarkVideoPreviewDirty("Đã chèn video · chọn WAV và căn vị trí giọng");
            DrawVideoTimeline();
            UpdateSceneActionState();
            ScheduleVideoStateSave();
        }
        catch (OperationCanceledException) when (loadToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            VideoRenderStatusText.Text = "Không đọc được video.";
            if (showErrors) MessageBox.Show(this, ex.Message, "Không chèn được video", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (revision == _videoLoadRevision)
            {
                _videoLoadCts?.Dispose();
                _videoLoadCts = null;
            }
        }
    }

    private void UseLatestVoiceForVideo_Click(object sender, RoutedEventArgs e)
    {
        string? path = (HistoryList.SelectedItem as HistoryEntry)?.Path ?? _latestOutput;
        path ??= Directory.EnumerateFiles(OutputDirectory, "*.wav", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (path is null || !File.Exists(path))
        {
            MessageBox.Show(this, "Chưa có WAV hoàn chỉnh. Hãy tạo giọng trước hoặc chọn một WAV khác.",
                "Chưa có giọng đọc", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        SetVideoVoicePath(path, showErrors: true);
    }

    private void ChooseVideoVoice_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        var dialog = new OpenFileDialog
        {
            Title = "Chọn WAV giọng đọc",
            Filter = "Âm thanh WAV (*.wav)|*.wav",
            InitialDirectory = OutputDirectory
        };
        if (dialog.ShowDialog(this) == true) SetVideoVoicePath(dialog.FileName, showErrors: true);
    }

    private void SetVideoVoicePath(string path, bool showErrors)
    {
        try
        {
            bool voiceChanged = !string.Equals(_videoVoicePath, path, StringComparison.OrdinalIgnoreCase);
            WavePart wave = ReadWave(path);
            double bytesPerSecond = wave.SampleRate * wave.Channels * (wave.BitsPerSample / 8D);
            _videoVoiceDuration = TimeSpan.FromSeconds(wave.Data.Length / bytesPerSecond);
            _videoVoicePath = path;
            if (voiceChanged && !_restoringVideoState)
            {
                _videoHistory.Clear();
                _videoScenes.Clear();
                _videoWholeNarrationMode = false;
            }
            VideoVoiceNameText.Text = Path.GetFileName(path);
            VideoVoiceInfoText.Text = $"{FormatVideoDuration(_videoVoiceDuration)} · {wave.SampleRate:N0} Hz · {wave.Channels} kênh";
            LoadVideoNarrationCues(path);
            MarkVideoPreviewDirty("Đã chọn giọng · căn vị trí rồi tạo bản xem trước");
            DrawVideoTimeline();
            UpdateSceneActionState();
            ScheduleVideoStateSave();
        }
        catch (Exception ex)
        {
            if (showErrors) MessageBox.Show(this, ex.Message, "WAV không hợp lệ", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadVideoNarrationCues(string wavePath)
    {
        _videoNarrationCues.Clear();
        string sidecar = Path.ChangeExtension(wavePath, ".segments.json");
        if (!File.Exists(sidecar))
        {
            VideoNarrationCueHint.Text = "WAV ngoài chưa có mốc câu. Bạn vẫn có thể căn toàn bộ giọng bằng thanh Bắt đầu giọng.";
            AlignCueAtPlayheadButton.IsEnabled = false;
            RefreshVideoCueList();
            return;
        }

        try
        {
            SegmentTiming[] timings = JsonSerializer.Deserialize<SegmentTiming[]>(File.ReadAllText(sidecar, Encoding.UTF8))
                ?? Array.Empty<SegmentTiming>();
            foreach (SegmentTiming timing in timings.OrderBy(x => x.Start))
                _videoNarrationCues.Add(new VideoNarrationCue(timing.Index, timing.Text, timing.Tag, timing.Start, timing.Duration));
            VideoNarrationCueHint.Text = _videoNarrationCues.Count == 0
                ? "Tệp mốc câu đang trống."
                : $"{_videoNarrationCues.Count} câu · chọn câu Kho bạc/FPT/quán rồi căn vào đúng hình.";
            if (_videoNarrationCues.Count > 0) VideoNarrationCueList.SelectedIndex = 0;
            RefreshVideoCueList();
        }
        catch (Exception ex)
        {
            VideoNarrationCueHint.Text = $"Không đọc được mốc câu: {ex.Message}";
            AlignCueAtPlayheadButton.IsEnabled = false;
            RefreshVideoCueList();
        }
    }

    private void VideoNarrationCueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AlignCueAtPlayheadButton.IsEnabled = VideoNarrationCueList.SelectedItem is VideoNarrationCue && _videoSourceProbe is not null;
        UpdateSceneActionState();
    }

    private void QuickPlaceCueAtPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (VideoNarrationCueList.SelectedItem is not VideoNarrationCue cue || _videoSourceProbe is null || _videoVoicePath is null) return;
        int startMs = GetVideoTimelinePositionMs();
        int durationMs = Math.Max(1, (int)Math.Round(cue.Duration.TotalMilliseconds));
        int videoDurationMs = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
        if (startMs + durationMs > videoDurationMs)
        {
            MessageBox.Show(this, $"Câu này dài {durationMs / 1000D:0.0} giây nhưng phần video còn lại không đủ. Hãy tua con trỏ sớm hơn.",
                "Không đủ thời lượng hình", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (AddOrReplaceCuePlacement(cue, startMs, startMs + durationMs))
        {
            SelectNextUnplacedCue(cue.Index);
            VideoRenderStatusText.Text = $"Đã đặt câu {cue.Index} tại {FormatVideoOffset(TimeSpan.FromMilliseconds(startMs))} · tiếp tục với câu kế tiếp.";
        }
    }

    private void PlaceWholeNarrationAtPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        if (_videoSourceProbe is null || _videoVoicePath is null) return;
        int startMs = GetVideoTimelinePositionMs();
        int voiceDurationMs = Math.Max(1, (int)Math.Round(_videoVoiceDuration.TotalMilliseconds));
        int videoDurationMs = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
        if (startMs + voiceDurationMs > videoDurationMs)
        {
            MessageBox.Show(this, $"Bài đọc dài {voiceDurationMs / 1000D:0.0} giây nhưng video từ vị trí này chỉ còn {(videoDurationMs - startMs) / 1000D:0.0} giây.\n\nHãy tua sớm hơn, rút ngắn lời hoặc dùng chế độ đặt từng câu.",
                "Video không đủ dài", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_videoScenes.Count > 0 && MessageBox.Show(this,
                "Đặt cả bài sẽ bỏ các mốc từng câu đang có. WAV và video gốc không bị xóa. Tiếp tục?",
                "Chuyển sang chế độ cả bài", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        RecordVideoHistory();
        _videoScenes.Clear();
        _videoWholeNarrationMode = true;
        _videoSceneInMs = _videoSceneOutMs = null;
        VideoVoiceOffsetSlider.Value = startMs / 1000D;
        UpdateSceneRangeUi();
        MarkVideoPreviewDirty($"Đã đặt cả bài tại {FormatVideoOffset(TimeSpan.FromMilliseconds(startMs))} · tạo bản xem trước để kiểm tra.");
        DrawVideoTimeline();
        ScheduleVideoStateSave();
        UpdateVideoWorkflowUi();
    }

    private void AlignCueAtPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (VideoNarrationCueList.SelectedItem is not VideoNarrationCue cue || _videoSourceProbe is null) return;
        TimeSpan globalPosition = TimeSpan.FromMilliseconds(GetVideoTimelinePositionMs());
        double newOffsetSeconds = globalPosition.TotalSeconds - cue.Start.TotalSeconds;
        if (newOffsetSeconds < 0)
        {
            MessageBox.Show(this, "Cảnh đang nằm trước thời điểm của câu trong WAV. Hãy đưa con trỏ tới muộn hơn, hoặc chọn câu sớm hơn.",
                "Không thể căn câu", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        VideoVoiceOffsetSlider.Value = Math.Clamp(newOffsetSeconds,
            VideoVoiceOffsetSlider.Minimum, VideoVoiceOffsetSlider.Maximum);
        VideoRenderStatusText.Text = $"Đã căn câu {cue.Index} vào {FormatVideoOffset(globalPosition)} · cần tạo lại bản xem trước.";
    }

    private void MarkSceneIn_Click(object sender, RoutedEventArgs e)
    {
        if (_videoSourceProbe is null) return;
        _videoSceneInMs = GetVideoTimelinePositionMs();
        if (_videoSceneOutMs <= _videoSceneInMs) _videoSceneOutMs = null;
        SetTimelineMarker("I", _videoSceneInMs.Value);
        UpdateSceneRangeUi();
    }

    private void MarkSceneOut_Click(object sender, RoutedEventArgs e)
    {
        if (_videoSourceProbe is null) return;
        int position = GetVideoTimelinePositionMs();
        if (_videoSceneInMs is null || position <= _videoSceneInMs)
        {
            MessageBox.Show(this, "Hãy đánh dấu đầu cảnh trước, sau đó đưa con trỏ tới một thời điểm muộn hơn.",
                "Khoảng cảnh chưa hợp lệ", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _videoSceneOutMs = position;
        SetTimelineMarker("O", position);
        UpdateSceneRangeUi();
    }

    private void SetTimelineMarker(string label, int timeMs)
    {
        if (_videoSourceProbe is null) return;
        VideoTimelineMarker? existing = _videoTimelineMarkers.FirstOrDefault(x => string.Equals(x.Label, label, StringComparison.OrdinalIgnoreCase));
        RecordVideoHistory();
        if (existing is null) _videoTimelineMarkers.Add(new VideoTimelineMarker(Guid.NewGuid().ToString("N"), label, Math.Max(0, timeMs)));
        else
        {
            int index = _videoTimelineMarkers.IndexOf(existing);
            _videoTimelineMarkers[index] = existing with { TimeMs = Math.Max(0, timeMs) };
        }
        _videoTimelineNeedsRebuild = true;
        DrawVideoTimeline();
        ScheduleVideoStateSave();
    }

    private void AddCueToScene_Click(object sender, RoutedEventArgs e)
    {
        if (VideoNarrationCueList.SelectedItem is not VideoNarrationCue cue ||
            _videoSceneInMs is null || _videoSceneOutMs is null || _videoSceneOutMs <= _videoSceneInMs ||
            _videoVoicePath is null) return;

        if (!AddOrReplaceCuePlacement(cue, _videoSceneInMs.Value, _videoSceneOutMs.Value)) return;
        _videoSceneInMs = _videoSceneOutMs;
        _videoSceneOutMs = null;
        UpdateSceneRangeUi();
        SelectNextUnplacedCue(cue.Index);
    }

    private bool AddOrReplaceCuePlacement(VideoNarrationCue cue, int startMs, int endMs)
    {
        if (_videoRenderCts is not null) return false;
        int audioDurationMs = Math.Max(1, (int)Math.Round(cue.Duration.TotalMilliseconds));
        int videoDurationMs = _videoSourceProbe is null ? 0 : (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
        if (startMs < 0 || endMs <= startMs || startMs + audioDurationMs > videoDurationMs)
        {
            MessageBox.Show(this, "Câu được đặt ngoài thời lượng video hoặc vượt quá phần hình còn lại.", "Vị trí không hợp lệ", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        VideoScenePlacement? overlap = _videoScenes.FirstOrDefault(x => x.CueIndex != cue.Index &&
            VideoComposer.RangesOverlap(startMs, audioDurationMs, x.VideoStartMs, x.AudioDurationMs));
        if (overlap is not null)
        {
            MessageBox.Show(this, $"Vị trí này đang chồng lên câu {overlap.CueIndex}: “{overlap.Text}”.\n\nHãy tua sang khoảng trống khác hoặc xóa câu cũ trước.",
                "Hai câu bị chồng tiếng", MessageBoxButton.OK, MessageBoxImage.Information);
            VideoSceneList.SelectedItem = overlap;
            return false;
        }
        VideoScenePlacement? existing = _videoScenes.FirstOrDefault(x => x.CueIndex == cue.Index);
        RecordVideoHistory();
        if (existing is not null) _videoScenes.Remove(existing);
        _videoWholeNarrationMode = false;
        var placement = new VideoScenePlacement(Guid.NewGuid().ToString("N"), cue.Index, cue.Text, cue.Tag,
            startMs, endMs, (int)Math.Round(cue.Start.TotalMilliseconds),
            audioDurationMs);
        List<VideoScenePlacement> ordered = _videoScenes.Append(placement).OrderBy(x => x.VideoStartMs).ToList();
        _videoScenes.Clear();
        foreach (VideoScenePlacement scene in ordered) _videoScenes.Add(scene);
        VideoSceneList.SelectedItem = placement;
        MarkVideoPreviewDirty($"Đã đặt câu {cue.Index} vào cảnh · cần tạo lại bản xem trước");
        DrawVideoTimeline();
        ScheduleVideoStateSave();
        UpdateVideoWorkflowUi();
        return true;
    }

    private void SelectNextUnplacedCue(int currentCueIndex)
    {
        if (_videoNarrationCues.Count == 0) return;
        int current = Math.Max(0, _videoNarrationCues.ToList().FindIndex(x => x.Index == currentCueIndex));
        for (int offset = 1; offset <= _videoNarrationCues.Count; offset++)
        {
            int candidateIndex = (current + offset) % _videoNarrationCues.Count;
            VideoNarrationCue candidate = _videoNarrationCues[candidateIndex];
            if (_videoScenes.All(x => x.CueIndex != candidate.Index))
            {
                VideoNarrationCueList.SelectedItem = candidate;
                return;
            }
        }
    }

    private void VideoSceneList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSceneActionState();

    private VideoUndoState CaptureVideoHistoryState() => new(
        _videoScenes.Select(x => x.ToState()).ToArray(), _videoWholeNarrationMode,
        (int)Math.Round(VideoVoiceOffsetSlider?.Value * 1000 ?? 0),
        KeepOriginalAudioToggle?.IsChecked == true, DuckOriginalAudioToggle?.IsChecked == true,
        OriginalVolumeSlider?.Value ?? 0.25, VoiceVolumeSlider?.Value ?? 1,
        _videoTimelineMarkers.ToArray(), _videoTimelineZoom, _videoTimelinePanMs,
        _videoMediaAssets.ToArray(), _videoMusicPath, _videoCaptions.ToArray());

    private void RecordVideoHistory()
    {
        if (_applyingVideoHistory || !_videoUiReady || VideoVoiceOffsetSlider is null) return;
        _videoHistory.Record(CaptureVideoHistoryState());
    }

    private void ApplyVideoHistoryState(VideoUndoState state)
    {
        _applyingVideoHistory = true;
        try
        {
            _videoScenes.Clear();
            foreach (VideoSceneState scene in state.Scenes) _videoScenes.Add(VideoScenePlacement.FromState(scene));
            _videoCaptions.Clear();
            foreach (VideoCaptionCue caption in state.Captions ?? Array.Empty<VideoCaptionCue>()) _videoCaptions.Add(caption);
            _videoTimelineMarkers.Clear();
            foreach (VideoTimelineMarker marker in state.Markers ?? Array.Empty<VideoTimelineMarker>()) _videoTimelineMarkers.Add(marker);
            _videoWholeNarrationMode = state.WholeNarrationMode;
            _videoTimelineZoom = VideoTimelineMath.ClampZoom(state.TimelineZoom);
            _videoTimelinePanMs = state.TimelinePanMs;
            if (VideoTimelineZoomSlider is not null) VideoTimelineZoomSlider.Value = _videoTimelineZoom;
            VideoVoiceOffsetSlider.Value = Math.Clamp(state.VoiceStartMs / 1000D, VideoVoiceOffsetSlider.Minimum, VideoVoiceOffsetSlider.Maximum);
            KeepOriginalAudioToggle.IsChecked = state.KeepOriginalAudio;
            DuckOriginalAudioToggle.IsChecked = state.DuckOriginalAudio;
            OriginalVolumeSlider.Value = state.OriginalVolume;
            VoiceVolumeSlider.Value = state.VoiceVolume;
            MarkVideoPreviewDirty("Đã hoàn tác timeline · cần cập nhật xem trước");
            _videoTimelineNeedsRebuild = true;
            DrawVideoTimeline();
            UpdateSceneActionState();
            ScheduleVideoStateSave();
        }
        finally { _applyingVideoHistory = false; }
    }

    private void UndoVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        if (_videoHistory.TryUndo(CaptureVideoHistoryState(), out VideoUndoState previous)) ApplyVideoHistoryState(previous);
    }

    private void RedoVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        if (_videoHistory.TryRedo(CaptureVideoHistoryState(), out VideoUndoState next)) ApplyVideoHistoryState(next);
    }

    private void GoToSelectedScene_Click(object sender, RoutedEventArgs e)
    {
        if (VideoSceneList.SelectedItem is not VideoScenePlacement scene) return;
        VideoPreviewElement.Position = ToVideoPlayerPosition(scene.VideoStartMs);
        UpdateVideoPlaybackUi();
    }

    private void PlaySelectedScene_Click(object sender, RoutedEventArgs e)
    {
        if (VideoSceneList.SelectedItem is not VideoScenePlacement scene) return;
        if (_videoPreviewDirty || _videoPreviewPath is null || !File.Exists(_videoPreviewPath))
        {
            MessageBox.Show(this, "Hãy bấm Tạo bản xem trước trước để nghe đúng phần giọng đã đặt vào cảnh.",
                "Cần bản xem trước", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _videoScenePreviewStartMs = scene.VideoStartMs;
        _videoScenePreviewEndMs = scene.VideoEndMs;
        VideoPreviewElement.Position = ToVideoPlayerPosition(scene.VideoStartMs);
        VideoPreviewElement.Play();
        _videoIsPlaying = true;
        VideoPlayButton.Content = "Ⅱ";
        _videoPlaybackTimer.Start();
    }

    private void RemoveSelectedScene_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        if (VideoSceneList.SelectedItem is not VideoScenePlacement scene) return;
        RecordVideoHistory();
        _videoScenes.Remove(scene);
        _videoWholeNarrationMode = false;
        MarkVideoPreviewDirty("Đã bỏ một câu khỏi timeline · cần cập nhật xem trước");
        UpdateSceneActionState();
        DrawVideoTimeline();
        ScheduleVideoStateSave();
        UpdateVideoWorkflowUi();
    }

    private void NudgeSelectedScene_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null || VideoSceneList.SelectedItem is not VideoScenePlacement scene ||
            sender is not Button { Tag: string raw } || !int.TryParse(raw, out int delta) || _videoSourceProbe is null) return;
        MoveSelectedScene(scene, scene.VideoStartMs + delta);
    }

    private void MoveSelectedSceneToPlayhead_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null || VideoSceneList.SelectedItem is not VideoScenePlacement scene) return;
        MoveSelectedScene(scene, GetVideoTimelinePositionMs());
    }

    private void MoveSelectedScene(VideoScenePlacement scene, int startMs, bool recordHistory = true)
    {
        if (_videoSourceProbe is null) return;
        int endMs = startMs + scene.AudioDurationMs;
        int total = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
        if (startMs < 0 || endMs > total)
        {
            VideoRenderStatusText.Text = "Không thể đưa câu vượt ngoài thời lượng video.";
            return;
        }
        VideoScenePlacement? overlap = _videoScenes.FirstOrDefault(x => x.Id != scene.Id &&
            VideoComposer.RangesOverlap(startMs, scene.AudioDurationMs, x.VideoStartMs, x.AudioDurationMs));
        if (overlap is not null)
        {
            VideoRenderStatusText.Text = $"Không thể đặt: đang chồng câu {overlap.CueIndex}.";
            return;
        }
        if (recordHistory) RecordVideoHistory();
        int index = _videoScenes.IndexOf(scene);
        _videoScenes[index] = scene with { VideoStartMs = startMs, VideoEndMs = Math.Max(endMs, startMs + 1) };
        VideoSceneList.SelectedIndex = index;
        MarkVideoPreviewDirty($"Đã dịch câu {scene.CueIndex} · cần cập nhật xem trước");
        _videoTimelineNeedsRebuild = true;
        DrawVideoTimeline();
        ScheduleVideoStateSave();
    }

    private void VideoCueSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshVideoCueList();

    private void VideoCueFilterToggle_Changed(object sender, RoutedEventArgs e) => RefreshVideoCueList();

    private void RefreshVideoCueList()
    {
        if (VideoCueSearchBox is null || VideoNarrationCueList is null) return;
        string query = VideoCueSearchBox.Text.Trim();
        bool unplacedOnly = VideoUnplacedOnlyToggle?.IsChecked == true;
        VideoNarrationCue? selected = VideoNarrationCueList.SelectedItem as VideoNarrationCue;
        VideoNarrationCueList.ItemsSource = _videoNarrationCues.Where(x =>
            (!unplacedOnly || _videoScenes.All(s => s.CueIndex != x.Index)) &&
            (query.Length == 0 || x.Text.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (selected is not null && VideoNarrationCueList.Items.Contains(selected)) VideoNarrationCueList.SelectedItem = selected;
    }

    private void RefreshVideoCueCount()
    {
        if (VideoCueCountText is not null) VideoCueCountText.Text = $"{_videoScenes.Count}/{_videoNarrationCues.Count} câu đã đặt";
    }

    private VideoProjectDocument CaptureVideoProject(string name) => new(
        VideoProjectDocument.CurrentSchemaVersion, name, _videoSourcePath, _videoVoicePath,
        (int)Math.Round(VideoVoiceOffsetSlider.Value * 1000), KeepOriginalAudioToggle.IsChecked == true,
        DuckOriginalAudioToggle.IsChecked == true, OriginalVolumeSlider.Value, VoiceVolumeSlider.Value,
        VideoWorkflowState.ResolveMode(_videoWholeNarrationMode, _videoScenes.Count),
        _videoScenes.Select(x => x.ToState()).ToArray(), GetVideoTimelinePositionMs())
    {
        Markers = _videoTimelineMarkers.ToArray(),
        TimelineZoom = _videoTimelineZoom,
        TimelinePanMs = _videoTimelinePanMs,
        // New projects intentionally serialize one visual source only. Legacy
        // multi-media projects are blocked at open and are never rewritten.
        Assets = _videoMediaAssets.Take(1).ToArray(),
        MusicPath = null,
        Captions = _videoCaptions.ToArray()
    };

    private string VideoProjectSignature(string name = "") => JsonSerializer.Serialize(CaptureVideoProject(name) with { Name = "" });
    private bool VideoProjectHasChanges => _currentVideoProjectPath is null
        ? _videoSourcePath is not null || _videoVoicePath is not null || _videoScenes.Count > 0 || _videoWholeNarrationMode
        : !string.Equals(VideoProjectSignature(), _videoProjectSavedSignature, StringComparison.Ordinal);

    private bool ConfirmDiscardOrSaveVideoProject()
    {
        if (!VideoProjectHasChanges) return true;
        MessageBoxResult choice = MessageBox.Show(this, "Dự án video có thay đổi chưa lưu. Lưu trước khi tiếp tục?", "Dự án video",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Cancel) return false;
        if (choice == MessageBoxResult.No) return true;
        SaveVideoProject(saveAs: false);
        return !VideoProjectHasChanges;
    }

    private void NewVideoProject_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        if (!ConfirmDiscardOrSaveVideoProject()) return;
        _videoLoadCts?.Cancel();
        _videoLoadRevision++;
        _videoScenes.Clear();
        _videoCaptions.Clear();
        _videoTimelineMarkers.Clear();
        _videoWholeNarrationMode = false;
        _videoSceneInMs = _videoSceneOutMs = null;
        _pendingVideoPlayheadMs = 0;
        _videoTimelineZoom = 1.0;
        _videoTimelinePanMs = 0;
        _videoSourcePath = _videoVoicePath = _currentVideoProjectPath = null;
        _videoMusicPath = null;
        _videoMediaAssets.Clear();
        VideoMusicNameText.Text = "Chưa chọn nhạc/SFX";
        _videoProjectSavedSignature = null;
        _videoSourceProbe = null;
        _videoHistory.Clear();
        _videoNarrationCues.Clear();
        VideoPreviewElement.Stop();
        VideoPreviewElement.Source = null;
        VideoEmptyState.Visibility = Visibility.Visible;
        VideoSourceNameText.Text = "Chưa chọn video";
        VideoVoiceNameText.Text = "Chưa chọn bản đọc";
        _videoPreviewPath = null;
        _videoPreviewOriginMs = 0;
        _videoPreviewDirty = true;
        _videoTimelineNeedsRebuild = true;
        MarkVideoPreviewDirty("Dự án video mới · hãy chọn video và WAV.");
        DrawVideoTimeline();
        UpdateVideoWorkflowUi();
        ScheduleVideoStateSave();
    }

    private async void OpenVideoProject_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        if (!ConfirmDiscardOrSaveVideoProject()) return;
        var dialog = new OpenFileDialog { Filter = "Dự án video Vang (*.vangvideo.json)|*.vangvideo.json|Tất cả tệp (*.*)|*.*", InitialDirectory = VideoOutputDirectory };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            VideoProjectDocument document = VideoProjectStore.Load(dialog.FileName);
            if ((document.Assets?.Count ?? 0) > 1 || !string.IsNullOrWhiteSpace(document.MusicPath))
            {
                MessageBox.Show(this,
                    "Dự án này thuộc chế độ nhiều nguồn cũ. Hãy xuất thành một video hoàn chỉnh trên CapCut rồi tạo dự án Vang mới. Dự án cũ chưa bị thay đổi.",
                    "Dự án không thuộc workflow một video", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string? missing = new[] { document.VideoPath, document.VoicePath }
                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && !File.Exists(path));
            if (missing is not null)
            {
                MessageBox.Show(this, $"Không tìm thấy nguồn của dự án: {missing}\n\nDự án hiện tại vẫn được giữ nguyên. Hãy relink nguồn rồi mở lại.",
                    "Thiếu nguồn video", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                if (document.VideoPath is not null) await _videoService.ProbeAsync(document.VideoPath, CancellationToken.None);
                if (document.VoicePath is not null) _ = ReadWave(document.VoicePath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Không thể đọc nguồn của dự án:\n{ex.Message}\n\nDự án hiện tại vẫn được giữ nguyên.",
                    "Nguồn không hợp lệ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _videoLoadCts?.Cancel();
            _videoLoadRevision++;
            await ApplyVideoProjectAsync(document);
            _currentVideoProjectPath = dialog.FileName;
            _videoProjectSavedSignature = VideoProjectSignature(document.Name);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Không mở được dự án video", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void SaveVideoProject_Click(object sender, RoutedEventArgs e) => SaveVideoProject(saveAs: _currentVideoProjectPath is null);
    private void SaveAsVideoProject_Click(object sender, RoutedEventArgs e) => SaveVideoProject(saveAs: true);

    private void SaveVideoProject(bool saveAs)
    {
        if (_videoRenderCts is not null) return;
        string? targetPath = _currentVideoProjectPath;
        if (saveAs || _currentVideoProjectPath is null)
        {
            var dialog = new SaveFileDialog { Filter = "Dự án video Vang (*.vangvideo.json)|*.vangvideo.json", InitialDirectory = VideoOutputDirectory, FileName = "vang_review.vangvideo.json", AddExtension = true, DefaultExt = ".vangvideo.json", OverwritePrompt = true };
            if (dialog.ShowDialog(this) != true) return;
            targetPath = dialog.FileName;
        }
        try
        {
            if (targetPath is null) return;
            string name = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(targetPath));
            VideoProjectStore.Save(targetPath, CaptureVideoProject(name));
            _currentVideoProjectPath = targetPath;
            _videoProjectSavedSignature = VideoProjectSignature(name);
            VideoRenderStatusText.Text = $"Đã lưu dự án video: {Path.GetFileName(_currentVideoProjectPath)}";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Không lưu được dự án video", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async Task ApplyVideoProjectAsync(VideoProjectDocument document)
    {
        _videoHistory.Clear();
        _videoSourcePath = null;
        _videoVoicePath = null;
        _videoMusicPath = null;
        _videoMediaAssets.Clear();
        _videoCaptions.Clear();
        _videoSceneInMs = _videoSceneOutMs = null;
        _pendingVideoPlayheadMs = 0;
        VideoMusicNameText.Text = "Chưa chọn nhạc/SFX";
        _videoSourceProbe = null;
        _videoVoiceDuration = TimeSpan.Zero;
        _videoNarrationCues.Clear();
        _videoPreviewPath = null;
        _videoPreviewOriginMs = 0;
        VideoPreviewElement.Stop();
        VideoPreviewElement.Source = null;
        VideoEmptyState.Visibility = Visibility.Visible;
        VideoSourceNameText.Text = "Chưa chọn video";
        VideoVoiceNameText.Text = "Chưa chọn bản đọc";
        _videoScenes.Clear();
        _videoTimelineMarkers.Clear();
        _videoWholeNarrationMode = false;
        _videoTimelineZoom = VideoTimelineMath.ClampZoom(document.TimelineZoom);
        _videoTimelinePanMs = document.TimelinePanMs;
        if (!string.IsNullOrWhiteSpace(document.VideoPath))
        {
            if (File.Exists(document.VideoPath)) await LoadVideoSourceAsync(document.VideoPath, showErrors: true);
            else VideoRenderStatusText.Text = $"Thiếu video nguồn: {document.VideoPath}";
        }
        if (!string.IsNullOrWhiteSpace(document.VoicePath))
        {
            if (File.Exists(document.VoicePath)) SetVideoVoicePath(document.VoicePath, showErrors: true);
            else VideoRenderStatusText.Text = $"Thiếu WAV nguồn: {document.VoicePath}";
        }
        // The visual source is the canonical VideoPath. Legacy asset metadata
        // is not copied into the single-video workflow.
        _videoMediaAssets.Clear();
        if (_videoSourcePath is not null)
            _videoMediaAssets.Add(new VideoMediaAsset("primary", _videoSourcePath, VideoMediaAssetKind.Video,
                (int)Math.Round(_videoSourceProbe?.Duration.TotalMilliseconds ?? 0)));
        _videoMusicPath = null;
        VideoMusicNameText.Text = string.Empty;
        foreach (VideoSceneState scene in document.Scenes) _videoScenes.Add(VideoScenePlacement.FromState(scene));
        foreach (VideoCaptionCue caption in document.Captions ?? Array.Empty<VideoCaptionCue>()) _videoCaptions.Add(caption);
        foreach (VideoTimelineMarker marker in document.Markers ?? Array.Empty<VideoTimelineMarker>()) _videoTimelineMarkers.Add(marker);
        if (VideoTimelineZoomSlider is not null) VideoTimelineZoomSlider.Value = _videoTimelineZoom;
        _videoWholeNarrationMode = document.Mode == VideoPlacementMode.WholeNarration && _videoScenes.Count == 0;
        _pendingVideoPlayheadMs = Math.Max(0, document.PlayheadMs);
        if (_videoSourceProbe is not null) VideoVoiceOffsetSlider.Value = Math.Clamp(document.VoiceStartMs / 1000D, VideoVoiceOffsetSlider.Minimum, VideoVoiceOffsetSlider.Maximum);
        KeepOriginalAudioToggle.IsChecked = document.KeepOriginalAudio;
        DuckOriginalAudioToggle.IsChecked = document.DuckOriginalAudio;
        OriginalVolumeSlider.Value = document.OriginalVolume;
        VoiceVolumeSlider.Value = document.VoiceVolume;
        MarkVideoPreviewDirty("Đã mở dự án video · cần tạo bản xem trước để xác nhận nguồn.");
        _videoTimelineNeedsRebuild = true;
        DrawVideoTimeline();
        RefreshVideoCueCount();
        UpdateVideoWorkflowUi();
    }

    private void ExportVideoSrt_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        VideoRenderSettings? settings = GetVideoRenderSettings(showErrors: false);
        if (settings is null)
        {
            MessageBox.Show(this, VideoWorkflowState.Explain(VideoWorkflowState.ResolveMode(_videoWholeNarrationMode, _videoScenes.Count)), "Xuất phụ đề", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_videoCaptions.Count > 0)
        {
            ExportVideoCaptionsSrt(settings);
            return;
        }
        IReadOnlyList<VideoSubtitleCue> cues = _videoScenes.Count > 0
            ? VideoSubtitleExporter.FromPlacements(_videoScenes.Select(x => x.ToState()))
            : VideoSubtitleExporter.FromWhole(_videoNarrationCues.Select(x => new VideoSubtitleTiming(x.Start, x.Duration, x.Text)), settings.VoiceStartMs);
        if (cues.Count == 0) { MessageBox.Show(this, "Không có câu có timing để xuất phụ đề.", "Xuất phụ đề", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var dialog = new SaveFileDialog { Filter = "Phụ đề SubRip (*.srt)|*.srt", InitialDirectory = VideoOutputDirectory, FileName = $"{Path.GetFileNameWithoutExtension(_videoSourcePath ?? "vang_review")}_video.srt", DefaultExt = ".srt", AddExtension = true, OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            VideoExportGuard.ThrowIfOutputIsInput(settings, dialog.FileName);
            string outputFull = Path.GetFullPath(dialog.FileName);
            if (_currentVideoProjectPath is not null && string.Equals(outputFull, Path.GetFullPath(_currentVideoProjectPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Không ghi phụ đề đè lên tệp dự án video.");
            string voiceSidecar = Path.ChangeExtension(settings.VoicePath, ".srt");
            if (string.Equals(outputFull, Path.GetFullPath(voiceSidecar), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Không ghi đè SRT gốc của WAV. Hãy dùng tên *_video.srt.");
            string temp = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, VideoSubtitleExporter.Format(cues), new UTF8Encoding(false));
            File.Move(temp, dialog.FileName, true);
            VideoRenderStatusText.Text = $"Đã xuất phụ đề: {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Không xuất được phụ đề", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void ExportVideoCaptionsSrt(VideoRenderSettings settings)
    {
        var dialog = new SaveFileDialog { Filter = "Phụ đề SubRip (*.srt)|*.srt", InitialDirectory = VideoOutputDirectory,
            FileName = $"{Path.GetFileNameWithoutExtension(_videoSourcePath ?? "vang_review")}_captions.srt", DefaultExt = ".srt", AddExtension = true, OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            VideoExportGuard.ThrowIfOutputIsInput(settings, dialog.FileName);
            string outputFull = Path.GetFullPath(dialog.FileName);
            if (_currentVideoProjectPath is not null && string.Equals(outputFull, Path.GetFullPath(_currentVideoProjectPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Không ghi phụ đề đè lên tệp dự án video.");
            string temp = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, VideoSubtitleExporter.FormatCaptions(_videoCaptions), new UTF8Encoding(false));
            File.Move(temp, dialog.FileName, true);
            VideoRenderStatusText.Text = $"Đã xuất {_videoCaptions.Count} caption: {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Không xuất được caption", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void ImportVideoSrt_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        var dialog = new OpenFileDialog { Filter = "Phụ đề SubRip (*.srt)|*.srt|Tất cả tệp (*.*)|*.*", InitialDirectory = VideoOutputDirectory };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            IReadOnlyList<VideoCaptionCue> imported = VideoSubtitleExporter.ParseCaptions(File.ReadAllText(dialog.FileName, Encoding.UTF8));
            if (VideoSubtitleExporter.HasOverlap(imported))
            {
                MessageBoxResult choice = MessageBox.Show(this, "SRT có caption chồng thời gian. Vẫn nhập để bạn tự căn chỉnh?", "Cảnh báo căn caption",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (choice != MessageBoxResult.Yes) return;
            }
            RecordVideoHistory();
            _videoCaptions.Clear();
            foreach (VideoCaptionCue caption in imported) _videoCaptions.Add(caption);
            VideoCaptionList.SelectedIndex = _videoCaptions.Count > 0 ? 0 : -1;
            MarkVideoPreviewDirty($"Đã nhập {_videoCaptions.Count} caption · kiểm tra mốc trên timeline");
            DrawVideoTimeline();
            ScheduleVideoStateSave();
            UpdateVideoWorkflowUi();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Không nhập được SRT", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void VideoCaptionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VideoCaptionList.SelectedItem is not VideoCaptionCue caption)
        {
            ApplyCaptionEditButton.IsEnabled = false;
            return;
        }
        VideoCaptionStartBox.Text = caption.StartMs.ToString();
        VideoCaptionDurationBox.Text = caption.DurationMs.ToString();
        VideoCaptionTextBox.Text = caption.Text;
        ApplyCaptionEditButton.IsEnabled = _videoRenderCts is null;
        VideoPreviewElement.Position = ToVideoPlayerPosition(caption.StartMs);
        UpdateVideoPlaybackUi();
    }

    private void ApplyCaptionEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null || VideoCaptionList.SelectedItem is not VideoCaptionCue caption) return;
        if (!int.TryParse(VideoCaptionStartBox.Text, out int startMs) || !int.TryParse(VideoCaptionDurationBox.Text, out int durationMs) ||
            startMs < 0 || durationMs <= 0 || string.IsNullOrWhiteSpace(VideoCaptionTextBox.Text))
        {
            MessageBox.Show(this, "Mốc bắt đầu phải ≥ 0, thời lượng phải > 0 và caption không được rỗng.", "Caption không hợp lệ", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        VideoCaptionCue edited = caption with { StartMs = startMs, DurationMs = durationMs, Text = VideoCaptionTextBox.Text };
        if (_videoCaptions.Where(x => x.Id != caption.Id).Any(x => VideoComposer.RangesOverlap(edited.StartMs, edited.DurationMs, x.StartMs, x.DurationMs)))
        {
            MessageBox.Show(this, "Caption mới chồng với caption khác. Hãy chọn mốc khác; nội dung cũ được giữ nguyên.", "Cảnh báo căn caption", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RecordVideoHistory();
        int index = _videoCaptions.IndexOf(caption);
        _videoCaptions[index] = edited;
        VideoCaptionList.SelectedIndex = index;
        MarkVideoPreviewDirty("Đã sửa caption · cần cập nhật xem trước");
        DrawVideoTimeline();
        ScheduleVideoStateSave();
    }

    private void UpdateSceneRangeUi()
    {
        if (VideoSceneRangeText is null) return;
        VideoSceneRangeText.Text = _videoSceneInMs is null
            ? "Chưa đánh dấu khoảng cảnh"
            : _videoSceneOutMs is null
                ? $"Đầu {FormatVideoOffset(TimeSpan.FromMilliseconds(_videoSceneInMs.Value))} · đang chờ cuối cảnh"
                : $"{FormatVideoOffset(TimeSpan.FromMilliseconds(_videoSceneInMs.Value))} → {FormatVideoOffset(TimeSpan.FromMilliseconds(_videoSceneOutMs.Value))} · dài {(_videoSceneOutMs.Value - _videoSceneInMs.Value) / 1000D:0.0}s";
        UpdateSceneActionState();
    }

    private void UpdateSceneActionState()
    {
        if (AddCueToSceneButton is null) return;
        bool ready = _videoSourceProbe is not null && _videoVoicePath is not null &&
            VideoNarrationCueList.SelectedItem is VideoNarrationCue;
        AddCueToSceneButton.IsEnabled = _videoSourceProbe is not null && _videoVoicePath is not null &&
            VideoNarrationCueList.SelectedItem is VideoNarrationCue &&
            _videoSceneInMs is not null && _videoSceneOutMs > _videoSceneInMs;
        QuickPlaceCueButton.IsEnabled = ready && _videoRenderCts is null;
        PlaceWholeNarrationButton.IsEnabled = _videoSourceProbe is not null && _videoVoicePath is not null && _videoRenderCts is null;
        UpdateVideoWorkflowUi();
    }

    private void UpdateVideoWorkflowUi()
    {
        if (VideoWorkflowHintText is null || VideoStepSourceText is null) return;
        UpdateGenerationTransportVisibility();
        RefreshVideoCueCount();
        bool hasVideo = _videoSourceProbe is not null && _videoSourcePath is not null;
        bool hasVoice = _videoVoicePath is not null && File.Exists(_videoVoicePath);
        bool hasCueMetadata = _videoNarrationCues.Count > 0;
        bool hasScenes = _videoScenes.Count > 0;
        bool hasPlacement = hasScenes || _videoWholeNarrationMode;
        bool previewReady = !_videoPreviewDirty && _videoPreviewPath is not null && File.Exists(_videoPreviewPath);
        Brush done = (Brush)FindResource("Green");
        Brush pending = (Brush)FindResource("TextMuted");
        Brush active = (Brush)FindResource("PinkLight");

        VideoStepSourceText.Text = hasVideo ? "✓  1  Video" : "1  Chọn video";
        VideoStepVoiceText.Text = hasVoice ? "✓  2  Giọng" : "2  Chọn giọng";
        VideoStepSceneText.Text = hasScenes ? $"✓  3  Đã đặt {_videoScenes.Count} câu" : _videoWholeNarrationMode ? "✓  3  Đã đặt cả bài" : "3  Đặt câu vào cảnh";
        VideoStepPreviewText.Text = previewReady ? "✓  4  Sẵn sàng xuất" : "4  Xem trước & xuất";
        VideoStepSourceText.Foreground = hasVideo ? done : active;
        VideoStepVoiceText.Foreground = hasVoice ? done : hasVideo ? active : pending;
        VideoStepSceneText.Foreground = hasPlacement ? done : hasVoice ? active : pending;
        VideoStepPreviewText.Foreground = previewReady ? done : hasPlacement ? active : pending;

        VideoWorkflowHintText.Text = !hasVideo
            ? "Chọn video ở cột trái để bắt đầu."
            : !hasVoice
                ? "Bấm “Dùng bản đọc hiện tại” để nạp WAV từ workspace Tạo giọng."
                : !hasCueMetadata
                    ? "WAV này không có tách câu; dùng “Đặt cả bài” hoặc tạo bản đọc có metadata câu."
                : !hasPlacement
                    ? "Phát video, dừng đúng cảnh, chọn câu rồi bấm nút màu xanh bên dưới."
                    : previewReady
                        ? "Bản xem trước đã sẵn sàng. Có thể nghe từng cảnh hoặc xuất MP4."
                        : hasScenes ? $"Đã đặt {_videoScenes.Count} câu. Tiếp tục đặt hoặc tạo bản xem trước." : "Đã đặt cả bài. Bấm tạo bản xem trước để kiểm tra.";

        // Export validates and renders the current immutable settings itself;
        // a preview is helpful but is no longer a gate for the export button.
        if (_videoRenderCts is null)
            ExportVideoButton.IsEnabled = hasVideo && hasVoice && hasPlacement;
    }

    private void UpdateGenerationTransportVisibility()
    {
        if (RightTabs is null || GenerationTransportBorder is null || GenerationTransportRow is null) return;
        // Keep the result/player bar available on the voice workspaces and
        // history. The legacy hidden Video page, diagnostics and benchmark
        // pages retain their own controls and do not steal vertical space.
        bool readingPage = RightTabs.SelectedIndex is 0 or 1 || RightTabs.SelectedItem == VoiceHistoryTab ||
            RightTabs.SelectedItem == GenerationQueueTab || _generationCts is not null || _benchmarkCts is not null;
        GenerationTransportBorder.Visibility = readingPage ? Visibility.Visible : Visibility.Collapsed;
        GenerationTransportRow.Height = readingPage ? new GridLength(128) : new GridLength(0);
    }

    private void VideoVoiceOffsetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_videoRenderCts is not null) return;
        CommitPendingVideoGesture();
        if (VideoVoiceOffsetText is null) return;
        VideoVoiceOffsetText.Text = FormatVideoOffset(TimeSpan.FromSeconds(e.NewValue));
        if (!_restoringVideoState) MarkVideoPreviewDirty("Vị trí giọng đã đổi · cần cập nhật xem trước");
        DrawVideoTimeline();
        ScheduleVideoStateSave();
    }

    private void NudgeVideoVoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string value } || !int.TryParse(value, out int milliseconds)) return;
        RecordVideoHistory();
        double next = VideoVoiceOffsetSlider.Value + milliseconds / 1000D;
        VideoVoiceOffsetSlider.Value = Math.Clamp(next, VideoVoiceOffsetSlider.Minimum, VideoVoiceOffsetSlider.Maximum);
    }

    private void PlaceVoiceAtPlayhead_Click(object sender, RoutedEventArgs e)
    {
        RecordVideoHistory();
        VideoVoiceOffsetSlider.Value = Math.Clamp(GetVideoTimelinePositionMs() / 1000D,
            VideoVoiceOffsetSlider.Minimum, VideoVoiceOffsetSlider.Maximum);
    }

    private void VideoEditGestureStarted(object sender, MouseButtonEventArgs e)
    {
        if (_videoRenderCts is null && _pendingVideoGesture is null) _pendingVideoGesture = CaptureVideoHistoryState();
    }

    private void VideoEditGestureFinished(object sender, MouseButtonEventArgs e) => _pendingVideoGesture = null;
    private void VideoEditKeyboardStarted(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Space) VideoEditGestureStarted(sender, null!);
    }

    private void CommitPendingVideoGesture()
    {
        if (_pendingVideoGesture is null || _applyingVideoHistory) return;
        VideoUndoState before = _pendingVideoGesture;
        _pendingVideoGesture = null;
        if (!string.Equals(JsonSerializer.Serialize(before), JsonSerializer.Serialize(CaptureVideoHistoryState()), StringComparison.Ordinal))
            _videoHistory.Record(before);
    }

    private void VideoMixSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_videoRenderCts is not null) return;
        CommitPendingVideoGesture();
        if (OriginalVolumeSlider is null) return;
        bool enabled = KeepOriginalAudioToggle.IsChecked == true;
        OriginalVolumeSlider.IsEnabled = enabled;
        DuckOriginalAudioToggle.IsEnabled = enabled;
        if (!_restoringVideoState) MarkVideoPreviewDirty("Cách trộn âm đã đổi · cần cập nhật xem trước");
        ScheduleVideoStateSave();
    }

    private void VideoMixSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_videoRenderCts is not null) return;
        CommitPendingVideoGesture();
        if (OriginalVolumeText is null || VoiceVolumeText is null) return;
        OriginalVolumeText.Text = $"{OriginalVolumeSlider.Value * 100:0}%";
        VoiceVolumeText.Text = $"{VoiceVolumeSlider.Value * 100:0}%";
        if (!_restoringVideoState) MarkVideoPreviewDirty("Âm lượng đã đổi · cần cập nhật xem trước");
        ScheduleVideoStateSave();
    }

    private async void RenderVideoPreview_Click(object sender, RoutedEventArgs e)
    {
        VideoRenderSettings? settings = GetVideoRenderSettings(showErrors: true);
        if (settings is null || _videoSourceProbe is null) return;
        if (!CanStartVideoRender()) return;

        settings = PlanVideoPreviewSettings(settings);
        VideoPreviewRange previewRange = new(settings.VideoStartMs, settings.VideoDurationMs);

        string key = VideoComposer.BuildSettingsKey(settings, preview: true);
        string output = Path.Combine(VideoCacheDirectory, $"preview_{key[..20]}.mp4");
        CaptureVideoRenderSnapshot(settings, key);
        if (File.Exists(output) && new FileInfo(output).Length > 1024)
        {
            _videoPreviewPath = output;
            _videoPreviewDirty = false;
            _videoPreviewOriginMs = settings.VideoStartMs;
            _videoPreviewDuration = TimeSpan.FromMilliseconds(Math.Max(1, settings.VideoDurationMs));
            LoadVideoIntoPlayer(output, isRenderedPreview: true);
            ExportVideoButton.IsEnabled = true;
            VideoRenderProgress.Value = 100;
            VideoRenderStatusText.Text = $"Bản xem trước {FormatVideoOffset(TimeSpan.FromMilliseconds(previewRange.StartMs))} · {previewRange.DurationMs / 1000D:0.0}s đã có sẵn trong cache.";
        ScheduleVideoStateSave();
            UpdateVideoWorkflowUi();
            return;
        }

        await RenderVideoFileAsync(settings, output, preview: true);
    }

    private VideoRenderSettings PlanVideoPreviewSettings(VideoRenderSettings settings)
    {
        int sourceDurationMs = (int)Math.Round(_videoSourceProbe?.Duration.TotalMilliseconds ?? 0);
        VideoScenePlacement? selected = VideoSceneList.SelectedItem as VideoScenePlacement;
        int start = _videoSceneInMs ?? selected?.VideoStartMs ??
            Math.Max(0, GetVideoTimelinePositionMs() - 3000);
        int end = _videoSceneOutMs ?? selected?.VideoEndMs ?? 0;
        VideoPreviewRange range = VideoPreviewRangePlanner.Plan(start, end, sourceDurationMs);
        VideoRenderStatusText.Text = $"Preview vùng {FormatVideoOffset(TimeSpan.FromMilliseconds(range.StartMs))} → {FormatVideoOffset(TimeSpan.FromMilliseconds(range.EndMs))}…";
        return settings with { VideoStartMs = range.StartMs, VideoDurationMs = range.DurationMs };
    }

    private async void ExportVideo_Click(object sender, RoutedEventArgs e)
    {
        VideoRenderSettings? settings = GetVideoRenderSettings(showErrors: true);
        if (settings is null || _videoSourceProbe is null) return;
        if (!CanStartVideoRender()) return;

        var dialog = new SaveFileDialog
        {
            Title = "Xuất video Vang Studio",
            Filter = "Video MP4 H.264/AAC (*.mp4)|*.mp4",
            InitialDirectory = VideoOutputDirectory,
            FileName = $"vang_review_{DateTime.Now:yyyyMMdd_HHmmss}.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        CaptureVideoRenderSnapshot(settings, VideoComposer.BuildSettingsKey(settings, preview: false));
        await RenderVideoFileAsync(settings, dialog.FileName, preview: false);
    }

    private void CaptureVideoRenderSnapshot(VideoRenderSettings settings, string key)
    {
        _videoRenderSnapshotKey = key;
        _videoRenderSnapshotVideo = MediaFileFingerprint.Capture(settings.VideoPath);
        var paths = settings.VoiceClips is { Count: > 0 }
            ? settings.VoiceClips.Select(x => x.AudioPath)
            : new[] { settings.VoicePath };
        _videoRenderSnapshotAudio = paths.Select(MediaFileFingerprint.Capture).ToArray();
    }

    private bool IsVideoRenderSnapshotCurrent(VideoRenderSettings settings, bool preview)
    {
        string key = VideoComposer.BuildSettingsKey(settings, preview);
        if (!string.Equals(key, _videoRenderSnapshotKey, StringComparison.Ordinal)) return false;
        if (_videoRenderSnapshotVideo is null || !_videoRenderSnapshotVideo.Matches(settings.VideoPath)) return false;
        var paths = settings.VoiceClips is { Count: > 0 }
            ? settings.VoiceClips.Select(x => x.AudioPath)
            : new[] { settings.VoicePath };
        return _videoRenderSnapshotAudio.Count == paths.Count() && paths.Zip(_videoRenderSnapshotAudio).All(x => x.Second.Matches(x.First));
    }

    private async Task RenderVideoFileAsync(VideoRenderSettings settings, string output, bool preview)
    {
        SetVideoRenderBusy(true);
        _videoRenderCts = new CancellationTokenSource();
        var progress = new Progress<VideoRenderProgress>(item =>
        {
            VideoRenderProgress.Value = item.Ratio * 100;
            VideoRenderStatusText.Text = $"{item.Message} {item.Ratio * 100:0}% · {FormatVideoDuration(item.Position)}";
        });
        try
        {
            VideoRenderStatusText.Text = preview ? "Đang tạo proxy xem trước…" : "Đang xuất MP4…";
            VideoRenderProgress.Value = 0;
            TimeSpan expectedDuration = preview && settings.VideoDurationMs > 0
                ? TimeSpan.FromMilliseconds(settings.VideoDurationMs)
                : _videoSourceProbe!.Duration;
            VideoRenderResult result = await _videoService.RenderAsync(settings, output, preview,
                expectedDuration, progress, _videoRenderCts.Token);
            AppendLog($"[Video] {(preview ? "Preview" : "Xuất MP4")} bằng {result.Encoder}: {result.OutputPath}");
            VideoRenderProgress.Value = 100;
            if (preview && IsVideoRenderSnapshotCurrent(settings, preview: true))
            {
                _videoPreviewPath = output;
                _videoPreviewDirty = false;
                _videoPreviewOriginMs = settings.VideoStartMs;
                _videoPreviewDuration = TimeSpan.FromMilliseconds(Math.Max(1, settings.VideoDurationMs));
                LoadVideoIntoPlayer(output, isRenderedPreview: true);
                ExportVideoButton.IsEnabled = true;
                VideoRenderStatusText.Text = $"Xem trước đã sẵn sàng · {result.Encoder}";
                UpdateVideoWorkflowUi();
            }
            else if (preview)
            {
                _videoPreviewDirty = true;
                VideoRenderStatusText.Text = "Bản xem trước đã hoàn tất nhưng nguồn/cài đặt đã đổi trong lúc render · cần tạo lại.";
                ExportVideoButton.IsEnabled = _videoSourcePath is not null && _videoVoicePath is not null &&
                    (_videoScenes.Count > 0 || _videoWholeNarrationMode);
            }
            else
            {
                VideoRenderStatusText.Text = $"Đã xuất {Path.GetFileName(output)} · {result.Encoder}";
                MessageBox.Show(this, $"Đã xuất video:\n{output}", "Vang Studio", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            SaveVideoEditorState();
        }
        catch (OperationCanceledException)
        {
            VideoRenderStatusText.Text = "Đã hủy render video. Giọng đọc và dự án không bị thay đổi.";
            VideoRenderProgress.Value = 0;
        }
        catch (Exception ex)
        {
            AppendLog($"[Video] Lỗi render: {ex.Message}");
            VideoRenderStatusText.Text = "Render video thất bại · xem Nhật ký";
            MessageBox.Show(this, ex.Message, "Không render được video", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _videoRenderCts.Dispose();
            _videoRenderCts = null;
            SetVideoRenderBusy(false);
        }
    }

    private bool CanStartVideoRender()
    {
        if (_videoRenderCts is not null) return false;
        if (_generationCts is not null || _benchmarkCts is not null)
        {
            MessageBox.Show(this, "Engine đang tạo/đo giọng. Chờ tác vụ đọc hoàn tất rồi render video để tránh tranh GPU.",
                "Đang dùng GPU", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        return true;
    }

    private VideoRenderSettings? GetVideoRenderSettings(bool showErrors)
    {
        if (_videoSourcePath is null || _videoSourceProbe is null || !File.Exists(_videoSourcePath))
        {
            if (showErrors) MessageBox.Show(this, "Hãy chèn video nguồn trước.", "Video", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        if (_videoVoicePath is null || !File.Exists(_videoVoicePath))
        {
            if (showErrors) MessageBox.Show(this, "Hãy chọn WAV giọng đọc hoặc dùng giọng mới nhất.", "Video", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        VideoPlacementMode mode = VideoWorkflowState.ResolveMode(_videoWholeNarrationMode, _videoScenes.Count);
        if (!VideoWorkflowState.CanRender(mode))
        {
            if (showErrors) MessageBox.Show(this, VideoWorkflowState.Explain(mode), "Chưa đặt lời", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        IReadOnlyList<VideoVoiceClip>? clips = _videoScenes.Count == 0 ? null : _videoScenes
            .Select(scene => new VideoVoiceClip(scene.Id, _videoVoicePath, scene.VideoStartMs,
                scene.AudioTrimStartMs, scene.AudioDurationMs, 1, scene.Text))
            .ToArray();
        return new(_videoSourcePath, _videoVoicePath, mode == VideoPlacementMode.WholeNarration ? (int)Math.Round(VideoVoiceOffsetSlider.Value * 1000) : 0,
            KeepOriginalAudioToggle.IsChecked == true, DuckOriginalAudioToggle.IsChecked == true,
            OriginalVolumeSlider.Value, VoiceVolumeSlider.Value, _videoSourceProbe.HasAudio, clips,
            (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds), 0,
            null, null);
    }

    private void CancelVideoRender_Click(object sender, RoutedEventArgs e) => _videoRenderCts?.Cancel();

    private void SetVideoRenderBusy(bool busy)
    {
        RenderVideoPreviewButton.IsEnabled = !busy;
        ExportVideoButton.IsEnabled = !busy && _videoSourcePath is not null && _videoVoicePath is not null &&
            (_videoScenes.Count > 0 || _videoWholeNarrationMode);
        CancelVideoRenderButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        VideoCueSearchBox.IsEnabled = !busy;
        VideoNarrationCueList.IsEnabled = !busy;
        VideoSceneList.IsEnabled = !busy;
        VideoVoiceOffsetSlider.IsEnabled = !busy;
        OriginalVolumeSlider.IsEnabled = !busy && KeepOriginalAudioToggle.IsChecked == true;
        VoiceVolumeSlider.IsEnabled = !busy;
        KeepOriginalAudioToggle.IsEnabled = !busy;
        DuckOriginalAudioToggle.IsEnabled = !busy && KeepOriginalAudioToggle.IsChecked == true;
        GenerateButton.IsEnabled = !busy && _generationCts is null && _engineReady;
        PreviewButton.IsEnabled = !busy && _generationCts is null && _engineReady;
        BenchmarkButton.IsEnabled = !busy && _generationCts is null && _engineReady;
        if (QuickPlaceCueButton is not null)
            QuickPlaceCueButton.IsEnabled = !busy && _videoSourceProbe is not null && _videoVoicePath is not null && VideoNarrationCueList.SelectedItem is VideoNarrationCue;
        if (PlaceWholeNarrationButton is not null)
            PlaceWholeNarrationButton.IsEnabled = !busy && _videoSourceProbe is not null && _videoVoicePath is not null;
    }

    private void MarkVideoPreviewDirty(string message)
    {
        if (_restoringVideoState || VideoRenderStatusText is null) return;
        _videoPreviewDirty = true;
        _videoTimelineNeedsRebuild = true;
        VideoRenderProgress.Value = 0;
        VideoRenderStatusText.Text = message;
        UpdateVideoWorkflowUi();
    }

    private void ScheduleVideoStateSave()
    {
        if (_restoringVideoState || !_videoUiReady) return;
        _videoSaveTimer.Stop();
        _videoSaveTimer.Start();
    }

    private void LoadVideoIntoPlayer(string path, bool isRenderedPreview)
    {
        try
        {
            if (!isRenderedPreview)
            {
                _videoPreviewOriginMs = 0;
                _videoPreviewDuration = _videoSourceProbe?.Duration ?? TimeSpan.Zero;
            }
            VideoPreviewElement.Stop();
            VideoPreviewElement.Source = new Uri(path, UriKind.Absolute);
            VideoPreviewElement.Position = TimeSpan.Zero;
            _videoIsPlaying = false;
            VideoPlayButton.Content = "▶";
            VideoPlayButton.IsEnabled = VideoStopButton.IsEnabled = true;
            VideoEmptyState.Visibility = Visibility.Collapsed;
            if (isRenderedPreview) _videoPreviewPath = path;
        }
        catch (Exception ex)
        {
            VideoRenderStatusText.Text = $"Không mở được preview: {ex.Message}";
        }
    }

    private int GetVideoTimelinePositionMs()
    {
        int localMs = Math.Max(0, (int)Math.Round(VideoPreviewElement.Position.TotalMilliseconds));
        int totalMs = _videoSourceProbe is null ? int.MaxValue : Math.Max(1, (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds));
        return Math.Clamp(_videoPreviewOriginMs + localMs, 0, totalMs);
    }

    private TimeSpan ToVideoPlayerPosition(int sourceTimeMs)
    {
        int localMs = Math.Max(0, sourceTimeMs - _videoPreviewOriginMs);
        if (_videoPreviewDuration > TimeSpan.Zero)
            localMs = Math.Min(localMs, (int)Math.Round(_videoPreviewDuration.TotalMilliseconds));
        return TimeSpan.FromMilliseconds(localMs);
    }

    private void VideoPlay_Click(object sender, RoutedEventArgs e)
    {
        if (VideoPreviewElement.Source is null) return;
        _videoScenePreviewStartMs = _videoScenePreviewEndMs = null;
        _player.Pause();
        _playbackTimer.Stop();
        if (_videoIsPlaying)
        {
            VideoPreviewElement.Pause();
            _videoIsPlaying = false;
            VideoPlayButton.Content = "▶";
            _videoPlaybackTimer.Stop();
        }
        else
        {
            VideoPreviewElement.Play();
            _videoIsPlaying = true;
            VideoPlayButton.Content = "Ⅱ";
            _videoPlaybackTimer.Start();
        }
    }

    private void VideoStop_Click(object sender, RoutedEventArgs e)
    {
        _videoScenePreviewStartMs = _videoScenePreviewEndMs = null;
        VideoPreviewElement.Stop();
        _videoIsPlaying = false;
        VideoPlayButton.Content = "▶";
        _videoPlaybackTimer.Stop();
        UpdateVideoPlaybackUi();
    }

    private void VideoPreview_MediaOpened(object sender, RoutedEventArgs e)
    {
        _videoPreviewDuration = VideoPreviewElement.NaturalDuration.HasTimeSpan
            ? VideoPreviewElement.NaturalDuration.TimeSpan
            : _videoSourceProbe?.Duration ?? TimeSpan.Zero;
        VideoSeekSlider.Maximum = Math.Max(0.001, _videoPreviewDuration.TotalSeconds);
        VideoPlayButton.IsEnabled = VideoStopButton.IsEnabled = true;
        if (_pendingVideoPlayheadMs is int playhead)
        {
            VideoPreviewElement.Position = ToVideoPlayerPosition(playhead);
            _pendingVideoPlayheadMs = null;
        }
        UpdateVideoPlaybackUi();
    }

    private void VideoPreview_MediaEnded(object sender, RoutedEventArgs e)
    {
        _videoIsPlaying = false;
        VideoPlayButton.Content = "▶";
        _videoPlaybackTimer.Stop();
        UpdateVideoPlaybackUi();
    }

    private void VideoPreview_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _videoIsPlaying = false;
        _videoPlaybackTimer.Stop();
        VideoRenderStatusText.Text = $"Windows không phát được media này: {e.ErrorException.Message}. Hãy tạo bản xem trước H.264.";
    }

    private void VideoSeekSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_updatingVideoSeek || VideoPreviewElement.Source is null) return;
        _videoSeekDragging = false;
        _videoScenePreviewStartMs = _videoScenePreviewEndMs = null;
        VideoPreviewElement.Position = TimeSpan.FromSeconds(VideoSeekSlider.Value);
        UpdateVideoPlaybackUi();
    }

    private void UpdateVideoPlaybackUi()
    {
        if (VideoPlaybackTimeText is null) return;
        TimeSpan localPosition = VideoPreviewElement.Position;
        int sourcePositionMs = GetVideoTimelinePositionMs();
        if (_videoScenePreviewEndMs is int sceneEnd && sourcePositionMs >= sceneEnd)
        {
            VideoPreviewElement.Pause();
            VideoPreviewElement.Position = ToVideoPlayerPosition(_videoScenePreviewStartMs ?? 0);
            localPosition = VideoPreviewElement.Position;
            sourcePositionMs = GetVideoTimelinePositionMs();
            _videoIsPlaying = false;
            VideoPlayButton.Content = "▶";
            _videoPlaybackTimer.Stop();
            _videoScenePreviewStartMs = _videoScenePreviewEndMs = null;
        }
        if (!_videoSeekDragging)
        {
            _updatingVideoSeek = true;
            VideoSeekSlider.Value = Math.Clamp(localPosition.TotalSeconds, VideoSeekSlider.Minimum, VideoSeekSlider.Maximum);
            _updatingVideoSeek = false;
        }
        TimeSpan displayPosition = TimeSpan.FromMilliseconds(sourcePositionMs);
        TimeSpan displayDuration = _videoPreviewOriginMs > 0 && _videoSourceProbe is not null
            ? _videoSourceProbe.Duration
            : _videoPreviewDuration;
        VideoPlaybackTimeText.Text = $"{FormatVideoDuration(displayPosition)} / {FormatVideoDuration(displayDuration)}";
        UpdateVideoPlayheadOnly();
    }

    private void VideoSeek_MouseDown(object sender, MouseButtonEventArgs e) => _videoSeekDragging = true;
    private void VideoSeek_MouseUp(object sender, MouseButtonEventArgs e) => _videoSeekDragging = false;

    private void VideoTimelineCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _videoTimelineNeedsRebuild = true;
        DrawVideoTimeline();
    }

    private void VideoTimelineCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_videoSourceProbe is null || sender is not Canvas canvas || canvas.ActualWidth <= 0) return;
        int durationMs = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
        int timelineMs = VideoTimelineMath.XToTime(e.GetPosition(canvas).X, canvas.ActualWidth, durationMs, _videoTimelineZoom, _videoTimelinePanMs);
        VideoScenePlacement? hit = ReferenceEquals(sender, VideoTrackCanvas)
            ? _videoScenes.FirstOrDefault(x => timelineMs >= x.VideoStartMs && timelineMs <= x.VideoEndMs)
            : null;
        if (hit is not null)
        {
            VideoSceneList.SelectedItem = hit;
            _videoTimelineDragging = true;
            _videoTimelineDragScene = hit;
            _videoTimelineDragOriginMs = Math.Max(0, timelineMs - hit.VideoStartMs);
            canvas.CaptureMouse();
            e.Handled = true;
            return;
        }
        TimeSpan position = TimeSpan.FromMilliseconds(timelineMs);
        VideoPreviewElement.Position = ToVideoPlayerPosition((int)Math.Round(position.TotalMilliseconds));
        VideoScenePlacement? scene = _videoScenes.FirstOrDefault(x =>
            timelineMs >= x.VideoStartMs && timelineMs <= x.VideoStartMs + x.AudioDurationMs);
        if (scene is not null) VideoSceneList.SelectedItem = scene;
        UpdateVideoPlaybackUi();
    }

    private void VideoTimelineCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_videoTimelineDragging || _videoTimelineDragScene is null || _videoSourceProbe is null || sender is not Canvas canvas) return;
        int durationMs = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
        int pointerMs = VideoTimelineMath.XToTime(e.GetPosition(canvas).X, canvas.ActualWidth, durationMs, _videoTimelineZoom, _videoTimelinePanMs);
        int snapped = VideoTimelineMath.Snap(pointerMs - _videoTimelineDragOriginMs,
            _videoScenes.Where(x => x.Id != _videoTimelineDragScene.Id).SelectMany(x => new[] { x.VideoStartMs, x.VideoEndMs }).Concat(_videoTimelineMarkers.Select(x => x.TimeMs)));
        int newStart = Math.Max(0, snapped);
        if (newStart == _videoTimelineDragScene.VideoStartMs) return;
        if (!_videoTimelineDragChanged)
        {
            RecordVideoHistory();
            _videoTimelineDragChanged = true;
        }
        MoveSelectedScene(_videoTimelineDragScene, newStart, recordHistory: false);
        _videoTimelineDragScene = _videoScenes.FirstOrDefault(x => x.Id == _videoTimelineDragScene.Id);
    }

    private bool _videoTimelineDragChanged;

    private void VideoTimelineCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_videoTimelineDragging) return;
        if (sender is Canvas canvas && canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();
        _videoTimelineDragging = false;
        _videoTimelineDragScene = null;
        _videoTimelineDragChanged = false;
        ScheduleVideoStateSave();
    }

    private void VideoTimelineCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_videoSourceProbe is null || sender is not Canvas canvas) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            double oldZoom = _videoTimelineZoom;
            double next = VideoTimelineMath.ClampZoom(oldZoom * (e.Delta > 0 ? 1.25 : 0.8));
            int anchor = VideoTimelineMath.XToTime(e.GetPosition(canvas).X, canvas.ActualWidth,
                (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds), oldZoom, _videoTimelinePanMs);
            _videoTimelineZoom = next;
            _videoTimelinePanMs = Math.Max(0, anchor - (int)Math.Round(anchor / oldZoom * next));
            _videoTimelinePanMs = VideoTimelineMath.ClampPan(_videoTimelinePanMs, (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds), next);
            if (VideoTimelineZoomSlider is not null) VideoTimelineZoomSlider.Value = next;
            DrawVideoTimeline();
            e.Handled = true;
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            int durationMs = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
            int step = Math.Max(100, (int)Math.Round(durationMs / _videoTimelineZoom * 0.12));
            _videoTimelinePanMs = VideoTimelineMath.ClampPan(_videoTimelinePanMs + (e.Delta > 0 ? -step : step), durationMs, _videoTimelineZoom);
            DrawVideoTimeline();
            e.Handled = true;
        }
    }

    private void VideoTimelineZoom_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_videoUiReady || _videoSourceProbe is null) return;
        _videoTimelineZoom = VideoTimelineMath.ClampZoom(e.NewValue);
        _videoTimelinePanMs = VideoTimelineMath.ClampPan(_videoTimelinePanMs, (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds), _videoTimelineZoom);
        DrawVideoTimeline();
        ScheduleVideoStateSave();
    }

    private void VideoTimelineZoomOut_Click(object sender, RoutedEventArgs e)
    {
        if (VideoTimelineZoomSlider is not null) VideoTimelineZoomSlider.Value = VideoTimelineMath.ClampZoom(_videoTimelineZoom * 0.8);
    }

    private void VideoTimelineZoomIn_Click(object sender, RoutedEventArgs e)
    {
        if (VideoTimelineZoomSlider is not null) VideoTimelineZoomSlider.Value = VideoTimelineMath.ClampZoom(_videoTimelineZoom * 1.25);
    }

    private void VideoTimelineFit_Click(object sender, RoutedEventArgs e)
    {
        _videoTimelineZoom = 1.0;
        _videoTimelinePanMs = 0;
        if (VideoTimelineZoomSlider is not null) VideoTimelineZoomSlider.Value = 1.0;
        DrawVideoTimeline();
        ScheduleVideoStateSave();
    }

    private void DrawVideoTimeline()
    {
        if (VideoTrackCanvas is null || VideoVoiceTrackCanvas is null) return;
        string signature = $"{_videoSourcePath}|{_videoVoicePath}|{VideoTrackCanvas.ActualWidth:0.##}|{VideoTrackCanvas.ActualHeight:0.##}|{_videoScenes.Count}|{string.Join(';', _videoScenes.Select(x => $"{x.Id}:{x.VideoStartMs}:{x.AudioDurationMs}"))}|{VideoVoiceOffsetSlider?.Value:0.###}|{_videoNarrationCues.Count}|{_videoTimelineZoom:0.###}|{_videoTimelinePanMs}|{string.Join(';', _videoTimelineMarkers.Select(x => $"{x.Id}:{x.TimeMs}:{x.Label}"))}";
        if (_videoTimelineNeedsRebuild || !string.Equals(signature, _videoTimelineBuildSignature, StringComparison.Ordinal))
        {
            DrawTrackBackground(VideoTrackCanvas, "VIDEO", new SolidColorBrush(Color.FromRgb(46, 102, 140)));
            DrawTrackBackground(VideoVoiceTrackCanvas, "GIỌNG", new SolidColorBrush(Color.FromRgb(43, 177, 190)), isVoice: true);
            DrawTimelineMarkers();
            _videoTimelineBuildSignature = signature;
            _videoTimelineNeedsRebuild = false;
        }
        UpdateVideoPlayheadOnly();
        if (_videoSourceProbe is null)
        {
            VideoTimelineScaleText.Text = "Video và voice chưa được chọn";
            return;
        }
        VideoTimelineScaleText.Text = _videoScenes.Count > 0
            ? $"0:00 → {FormatVideoDuration(_videoSourceProbe.Duration)} · {_videoScenes.Count} câu đã đặt theo cảnh"
            : $"0:00 → {FormatVideoDuration(_videoSourceProbe.Duration)} · giọng tại {FormatVideoOffset(TimeSpan.FromSeconds(VideoVoiceOffsetSlider?.Value ?? 0))}";
    }

    private void DrawTrackBackground(Canvas canvas, string label, Brush fill, bool isVoice = false)
    {
        canvas.Children.Clear();
        double width = Math.Max(0, canvas.ActualWidth);
        double height = Math.Max(0, canvas.ActualHeight);
        if (width <= 2 || height <= 2) return;

        double startX = 0;
        double blockWidth = width;
        if (isVoice)
        {
            if (_videoSourceProbe is null || _videoVoicePath is null || _videoSourceProbe.Duration.TotalMilliseconds <= 0)
            {
                var empty = new TextBlock { Text = "GIỌNG · chọn WAV", Foreground = (Brush)FindResource("TextMuted"), FontSize = 9 };
                Canvas.SetLeft(empty, 8); Canvas.SetTop(empty, 6); canvas.Children.Add(empty);
                return;
            }
            if (_videoScenes.Count == 0 && !_videoWholeNarrationMode)
            {
                var empty = new TextBlock { Text = "GIỌNG · chưa đặt câu hoặc cả bài", Foreground = (Brush)FindResource("TextMuted"), FontSize = 9 };
                Canvas.SetLeft(empty, 8); Canvas.SetTop(empty, 6); canvas.Children.Add(empty);
                return;
            }
            if (_videoScenes.Count > 0)
            {
                double durationMs = _videoSourceProbe.Duration.TotalMilliseconds;
                foreach (VideoScenePlacement scene in _videoScenes)
                {
                    if (scene.VideoStartMs >= durationMs) continue;
                    double x = VideoTimelineMath.TimeToX(scene.VideoStartMs, (int)Math.Round(durationMs), width, _videoTimelineZoom, _videoTimelinePanMs);
                    double sceneEndX = VideoTimelineMath.TimeToX(scene.VideoStartMs + scene.AudioDurationMs, (int)Math.Round(durationMs), width, _videoTimelineZoom, _videoTimelinePanMs);
                    double sceneWidth = sceneEndX - x;
                    sceneWidth = Math.Max(4, Math.Min(sceneWidth, width - x));
                    var sceneBlock = new Rectangle
                    {
                        Width = sceneWidth,
                        Height = height - 4,
                        RadiusX = 3,
                        RadiusY = 3,
                        Fill = scene.FitBrush,
                        Opacity = 0.9,
                        ToolTip = $"Câu {scene.CueIndex} · {scene.RangeLabel}\n{scene.Text}\n{scene.FitLabel}"
                    };
                    Canvas.SetLeft(sceneBlock, x);
                    Canvas.SetTop(sceneBlock, 2);
                    canvas.Children.Add(sceneBlock);
                    if (sceneWidth >= 22)
                    {
                        var number = new TextBlock { Text = scene.CueIndex.ToString(), Foreground = Brushes.White, FontSize = 8, FontWeight = FontWeights.Bold };
                        Canvas.SetLeft(number, x + 4);
                        Canvas.SetTop(number, 6);
                        canvas.Children.Add(number);
                    }
                }
                var sceneTrackLabel = new TextBlock { Text = "GIỌNG", Foreground = Brushes.White, FontSize = 9, FontWeight = FontWeights.SemiBold, Opacity = 0.9 };
                Canvas.SetLeft(sceneTrackLabel, 8); Canvas.SetTop(sceneTrackLabel, 6); canvas.Children.Add(sceneTrackLabel);
                return;
            }

            int totalDurationMs = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
            startX = VideoTimelineMath.TimeToX((int)Math.Round(VideoVoiceOffsetSlider.Value * 1000), totalDurationMs, width, _videoTimelineZoom, _videoTimelinePanMs);
            double voiceEndX = VideoTimelineMath.TimeToX((int)Math.Round(VideoVoiceOffsetSlider.Value * 1000 + _videoVoiceDuration.TotalMilliseconds), totalDurationMs, width, _videoTimelineZoom, _videoTimelinePanMs);
            blockWidth = Math.Max(0, voiceEndX - startX);

            if (_videoNarrationCues.Count > 0)
            {
                double durationMs = _videoSourceProbe.Duration.TotalMilliseconds;
                double offsetMs = VideoVoiceOffsetSlider.Value * 1000;
                int colorIndex = 0;
                foreach (VideoNarrationCue cue in _videoNarrationCues)
                {
                    double cueStart = offsetMs + cue.Start.TotalMilliseconds;
                    if (cueStart >= durationMs) continue;
                    double x = VideoTimelineMath.TimeToX((int)Math.Round(cueStart), (int)Math.Round(durationMs), width, _videoTimelineZoom, _videoTimelinePanMs);
                    double cueEndX = VideoTimelineMath.TimeToX((int)Math.Round(cueStart + cue.Duration.TotalMilliseconds), (int)Math.Round(durationMs), width, _videoTimelineZoom, _videoTimelinePanMs);
                    double cueWidth = cueEndX - x;
                    cueWidth = Math.Max(3, Math.Min(cueWidth, width - x));
                    var cueBlock = new Rectangle
                    {
                        Width = cueWidth,
                        Height = height - 4,
                        RadiusX = 3,
                        RadiusY = 3,
                        Fill = colorIndex++ % 2 == 0 ? fill : new SolidColorBrush(Color.FromRgb(77, 202, 177)),
                        Opacity = 0.86,
                        ToolTip = $"Câu {cue.Index} · {cue.StartLabel}\n{cue.Text}"
                    };
                    Canvas.SetLeft(cueBlock, x);
                    Canvas.SetTop(cueBlock, 2);
                    canvas.Children.Add(cueBlock);
                    if (cueWidth >= 22)
                    {
                        var number = new TextBlock { Text = cue.Index.ToString(), Foreground = Brushes.White, FontSize = 8, FontWeight = FontWeights.Bold };
                        Canvas.SetLeft(number, x + 4);
                        Canvas.SetTop(number, 6);
                        canvas.Children.Add(number);
                    }
                }
                return;
            }
        }
        else if (_videoSourceProbe is null)
        {
            var empty = new TextBlock { Text = "VIDEO · chèn video", Foreground = (Brush)FindResource("TextMuted"), FontSize = 9 };
            Canvas.SetLeft(empty, 8); Canvas.SetTop(empty, 6); canvas.Children.Add(empty);
            return;
        }

        var rectangle = new Rectangle { Width = Math.Max(2, blockWidth), Height = height - 4, RadiusX = 5, RadiusY = 5, Fill = fill, Opacity = 0.8 };
        Canvas.SetLeft(rectangle, startX); Canvas.SetTop(rectangle, 2); canvas.Children.Add(rectangle);
        var text = new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 9, FontWeight = FontWeights.SemiBold };
        Canvas.SetLeft(text, startX + 8); Canvas.SetTop(text, 6); canvas.Children.Add(text);

        // Playhead is updated separately so playback ticks never rebuild blocks.
    }

    private void UpdateVideoPlayheadOnly()
    {
        if (_videoSourceProbe is null || _videoSourceProbe.Duration.TotalMilliseconds <= 0) return;
        int durationMs = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
        foreach ((Canvas canvas, Line line) in new[] { (VideoTrackCanvas, _videoPlayheadLine), (VideoVoiceTrackCanvas, _videoVoicePlayheadLine) })
        {
            if (!canvas.Children.Contains(line)) canvas.Children.Add(line);
            double x = VideoTimelineMath.TimeToX(GetVideoTimelinePositionMs(), durationMs, canvas.ActualWidth, _videoTimelineZoom, _videoTimelinePanMs);
            line.X1 = line.X2 = x;
            line.Y1 = 0;
            line.Y2 = canvas.ActualHeight;
        }
    }

    private void DrawTimelineMarkers()
    {
        if (_videoSourceProbe is null) return;
        int durationMs = (int)Math.Round(_videoSourceProbe.Duration.TotalMilliseconds);
        foreach ((Canvas canvas, bool showLabel) in new[] { (VideoTrackCanvas, true), (VideoVoiceTrackCanvas, false) })
        {
            foreach (VideoTimelineMarker marker in _videoTimelineMarkers)
            {
                double x = VideoTimelineMath.TimeToX(marker.TimeMs, durationMs, canvas.ActualWidth, _videoTimelineZoom, _videoTimelinePanMs);
                var line = new Line
                {
                    X1 = x, X2 = x, Y1 = 0, Y2 = canvas.ActualHeight,
                    Stroke = Brushes.Orange, StrokeThickness = 1, Opacity = 0.85,
                    ToolTip = $"{marker.Label} · {FormatVideoOffset(TimeSpan.FromMilliseconds(marker.TimeMs))}"
                };
                canvas.Children.Add(line);
                if (showLabel)
                {
                    var label = new TextBlock { Text = marker.Label, Foreground = Brushes.Orange, FontSize = 8, FontWeight = FontWeights.Bold };
                    Canvas.SetLeft(label, Math.Min(Math.Max(2, x + 3), Math.Max(2, canvas.ActualWidth - 45)));
                    Canvas.SetTop(label, 1);
                    canvas.Children.Add(label);
                }
            }
        }
    }

    private void OpenVideoOutput_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(VideoOutputDirectory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{VideoOutputDirectory}\"") { UseShellExecute = true });
    }

    private async Task RestoreVideoEditorStateAsync()
    {
        VideoEditorState? state = _videoStateStore.Load();
        if (state is null) return;
        if ((state.MediaAssets?.Count ?? 0) > 1 || !string.IsNullOrWhiteSpace(state.MusicPath))
        {
            // Do not silently collapse an old multi-source autosave. The user
            // can export that composition in CapCut and start a new one-video
            // Vang project without losing the old state file.
            VideoRenderStatusText.Text = "Có bản nháp video nhiều nguồn cũ · hãy xuất thành một video trên CapCut rồi tạo dự án Vang mới.";
            return;
        }
        _restoringVideoState = true;
        try
        {
            KeepOriginalAudioToggle.IsChecked = state.KeepOriginalAudio;
            DuckOriginalAudioToggle.IsChecked = state.DuckOriginalAudio;
            OriginalVolumeSlider.Value = Math.Clamp(state.OriginalVolume, 0, 1);
            VoiceVolumeSlider.Value = Math.Clamp(state.VoiceVolume, 0, 1.5);
            if (state.VideoPath is not null && File.Exists(state.VideoPath))
                await LoadVideoSourceAsync(state.VideoPath, showErrors: false);
            if (state.VoicePath is not null && File.Exists(state.VoicePath))
                SetVideoVoicePath(state.VoicePath, showErrors: false);
            _videoScenes.Clear();
            foreach (VideoSceneState scene in state.Scenes ?? Array.Empty<VideoSceneState>())
            {
                if (scene.VideoStartMs < 0 || scene.VideoEndMs <= scene.VideoStartMs ||
                    scene.AudioTrimStartMs < 0 || scene.AudioDurationMs <= 0) continue;
                _videoScenes.Add(VideoScenePlacement.FromState(scene));
            }
            _videoCaptions.Clear();
            foreach (VideoCaptionCue caption in state.Captions ?? Array.Empty<VideoCaptionCue>())
                if (!string.IsNullOrWhiteSpace(caption.Id) && caption.StartMs >= 0 && caption.DurationMs > 0 && !string.IsNullOrWhiteSpace(caption.Text))
                    _videoCaptions.Add(caption);
            _videoMediaAssets.Clear();
            if (_videoSourcePath is not null)
                _videoMediaAssets.Add(new VideoMediaAsset("primary", _videoSourcePath, VideoMediaAssetKind.Video,
                    (int)Math.Round(_videoSourceProbe?.Duration.TotalMilliseconds ?? 0)));
            _videoMusicPath = null;
            VideoMusicNameText.Text = string.Empty;
            _videoTimelineMarkers.Clear();
            foreach (VideoTimelineMarker marker in state.Markers ?? Array.Empty<VideoTimelineMarker>())
                _videoTimelineMarkers.Add(marker with { TimeMs = Math.Max(0, marker.TimeMs) });
            _videoTimelineZoom = VideoTimelineMath.ClampZoom(state.TimelineZoom);
            _videoTimelinePanMs = state.TimelinePanMs;
            if (VideoTimelineZoomSlider is not null) VideoTimelineZoomSlider.Value = _videoTimelineZoom;
            _videoWholeNarrationMode = _videoScenes.Count == 0 && state.WholeNarrationMode;
            VideoVoiceOffsetSlider.Value = Math.Clamp(state.VoiceStartMs / 1000D,
                VideoVoiceOffsetSlider.Minimum, VideoVoiceOffsetSlider.Maximum);
            bool savedPreviewValid = false;
            if (state.PreviewPath is not null && File.Exists(state.PreviewPath) &&
                !string.IsNullOrWhiteSpace(state.PreviewCacheKey) && state.VideoFingerprint is not null &&
                _videoSourcePath is not null && _videoVoicePath is not null && _videoSourceProbe is not null)
            {
                try
                {
                    VideoRenderSettings? restoredSettings = GetVideoRenderSettings(showErrors: false);
                    VideoRenderSettings previewSettings = restoredSettings is null ? restoredSettings! : restoredSettings with
                    {
                        VideoStartMs = Math.Max(0, state.PreviewStartMs),
                        VideoDurationMs = state.PreviewDurationMs > 0 ? state.PreviewDurationMs : restoredSettings.VideoDurationMs
                    };
                    savedPreviewValid = restoredSettings is not null &&
                        string.Equals(VideoComposer.BuildSettingsKey(previewSettings, preview: true), state.PreviewCacheKey, StringComparison.Ordinal) &&
                        state.VideoFingerprint.Matches(restoredSettings.VideoPath) &&
                        (state.AudioFingerprints ?? Array.Empty<MediaFileFingerprint>()).Count > 0 &&
                        (state.AudioFingerprints ?? Array.Empty<MediaFileFingerprint>()).All(x => x.Matches(x.FullPath));
                }
                catch { savedPreviewValid = false; }
            }
            if (savedPreviewValid)
            {
                _videoPreviewPath = state.PreviewPath;
                _videoPreviewDirty = false;
                _videoPreviewOriginMs = Math.Max(0, state.PreviewStartMs);
                _videoPreviewDuration = state.PreviewDurationMs > 0
                    ? TimeSpan.FromMilliseconds(state.PreviewDurationMs)
                    : TimeSpan.Zero;
                LoadVideoIntoPlayer(state.PreviewPath!, isRenderedPreview: true);
                ExportVideoButton.IsEnabled = true;
                VideoRenderProgress.Value = 100;
                VideoRenderStatusText.Text = "Đã khôi phục bản xem trước gần nhất.";
            }
            else if (_videoSourcePath is not null && _videoVoicePath is not null)
            {
                _videoPreviewDirty = true;
                VideoRenderStatusText.Text = _videoScenes.Count > 0
                    ? $"Đã khôi phục {_videoScenes.Count} câu theo cảnh · tạo bản xem trước để kiểm tra."
                    : "Đã khôi phục video và giọng đọc · tạo bản xem trước để kiểm tra.";
            }
        }
        finally
        {
            _restoringVideoState = false;
            UpdateSceneRangeUi();
            DrawVideoTimeline();
            UpdateVideoWorkflowUi();
        }
    }

    private void SaveVideoEditorState()
    {
        if (!_videoUiReady || _restoringVideoState || VideoVoiceOffsetSlider is null) return;
        try
        {
            string? previewKey = null;
            MediaFileFingerprint? videoFingerprint = null;
            IReadOnlyList<MediaFileFingerprint>? audioFingerprints = null;
            if (!_videoPreviewDirty && _videoPreviewPath is not null && _videoSourcePath is not null && _videoVoicePath is not null && _videoSourceProbe is not null)
            {
                try
                {
                    VideoRenderSettings? currentSettings = GetVideoRenderSettings(showErrors: false);
                    if (currentSettings is not null)
                    {
                    VideoRenderSettings previewSettings = currentSettings with
                    {
                        VideoStartMs = _videoPreviewOriginMs,
                        VideoDurationMs = _videoPreviewDuration > TimeSpan.Zero
                            ? (int)Math.Round(_videoPreviewDuration.TotalMilliseconds)
                            : currentSettings.VideoDurationMs
                    };
                    previewKey = _videoRenderSnapshotKey ?? VideoComposer.BuildSettingsKey(previewSettings, preview: true);
                        videoFingerprint = MediaFileFingerprint.Capture(currentSettings.VideoPath);
                        audioFingerprints = (currentSettings.VoiceClips is { Count: > 0 }
                            ? currentSettings.VoiceClips.Select(x => x.AudioPath)
                            : new[] { currentSettings.VoicePath }).Select(MediaFileFingerprint.Capture).ToArray();
                    }
                }
                catch { previewKey = null; videoFingerprint = null; audioFingerprints = null; }
            }
            _videoStateStore.Save(new VideoEditorState(3, _videoSourcePath, _videoVoicePath,
                (int)Math.Round(VideoVoiceOffsetSlider.Value * 1000), KeepOriginalAudioToggle.IsChecked == true,
                DuckOriginalAudioToggle.IsChecked == true, OriginalVolumeSlider.Value, VoiceVolumeSlider.Value,
                _videoPreviewDirty ? null : _videoPreviewPath,
                _videoScenes.Select(x => x.ToState()).ToArray(), _videoWholeNarrationMode,
                previewKey, videoFingerprint, audioFingerprints,
                _videoTimelineMarkers.ToArray(), _videoTimelineZoom, _videoTimelinePanMs,
                _videoMediaAssets.Take(1).ToArray(), null, _videoCaptions.ToArray(),
                _videoPreviewOriginMs,
                _videoPreviewDuration > TimeSpan.Zero ? (int)Math.Round(_videoPreviewDuration.TotalMilliseconds) : 0));
        }
        catch (Exception ex) { AppendLog($"[Video] Không lưu được trạng thái: {ex.Message}"); }
    }

    private static string FormatVideoOffset(TimeSpan time) => $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";
    private static string FormatVideoDuration(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}"
        : $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";

    private async Task ExportMp3Async(string input, string output)
    {
        var start = new ProcessStartInfo { FileName = FfmpegPath, WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        AddArg(start, "-hide_banner");
        AddArg(start, "-loglevel", "error");
        AddArg(start, "-y");
        AddArg(start, "-i", input);
        AddArg(start, "-codec:a", "libmp3lame");
        AddArg(start, "-b:a", "192k");
        AddArg(start, output);
        using var process = new Process { StartInfo = start };
        process.Start();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException($"FFmpeg không xuất được MP3: {error}");
    }

    private void OpenRecovery_Click(object sender, RoutedEventArgs e)
    {
        string recoveryDirectory = Path.Combine(_root, "data", "recovery");
        Directory.CreateDirectory(recoveryDirectory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{recoveryDirectory}\"") { UseShellExecute = true });
    }

    private void VoiceSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VoiceInfoText is null || VoiceSelector.SelectedItem is not VoiceProfile profile) return;
        VoiceInfoText.Text = string.IsNullOrWhiteSpace(profile.Notes)
            ? (profile.BuiltIn ? "Giọng tích hợp · âm mẫu 9 giây" : "Giọng người dùng")
            : profile.Notes;
        if (!File.Exists(GetVoiceAudioPath(profile)))
            VoiceInfoText.Text = $"⚠ Thiếu âm mẫu của {profile.Name}. Profile vẫn được giữ trong thư viện; hãy khôi phục file trước khi tạo giọng.";
        if (!_restoringState)
        {
            _draftSaveTimer.Stop();
            _draftSaveTimer.Start();
        }
    }

    private void ListenVoice_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceSelector.SelectedItem is not VoiceProfile profile) return;
        string path = GetVoiceAudioPath(profile);
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "Không tìm thấy tệp âm thanh mẫu.", "Thư viện giọng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        PlayFile(path, trackAsLatest: false);
    }

    private async void AddVoice_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is not null || _benchmarkCts is not null) return;
        string sampleDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        var dialog = new OpenFileDialog
        {
            Title = "Chọn âm thanh mẫu MP3 hoặc WAV",
            Filter = "Âm thanh (*.mp3;*.wav)|*.mp3;*.wav|MP3 (*.mp3)|*.mp3|WAV (*.wav)|*.wav",
            CheckFileExists = true,
            InitialDirectory = Directory.Exists(sampleDirectory) ? sampleDirectory : _root
        };
        if (dialog.ShowDialog(this) != true) return;

        string work = Path.Combine(_root, "data", "voice-import-staging", Guid.NewGuid().ToString("N"));
        string whisperDirectory = Path.Combine(_sharedAssetRoot, "runtime", "voice-import-asr");
        var importer = new VoiceImportService(FfmpegPath,
            Path.Combine(whisperDirectory, "whisper-v1.9.2", "Release", "whisper-cli.exe"),
            Path.Combine(whisperDirectory, "ggml-small-q5_1.bin"));
        try
        {
            SetBusy(true);
            SetProgress((int)GenerationProgress.Value, "Đang chuẩn bị âm mẫu…");
            string prepared = await importer.PrepareSampleAsync(dialog.FileName, work, CancellationToken.None);
            WavAnalysis analysis = VoiceLibraryStore.AnalyzeWav(prepared);
            var details = new VoiceImportWindow(dialog.FileName, prepared, work, analysis, importer) { Owner = this };
            if (details.ShowDialog() != true) return;
            if (_voices.Any(x => string.Equals(x.Name, details.VoiceName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Tên giọng này đã có trong thư viện. Hãy dùng tên khác.");

            VoiceProfile profile = _voiceStore.Import(prepared, details.VoiceName, details.Transcript, details.Notes);
            _voices.Add(profile);
            VoiceSelector.SelectedItem = profile;
            if (_engineReady)
            {
                SetProgress(0, $"Đang mã hóa và đăng ký giọng {profile.Name}…");
                try
                {
                    await RegisterVoiceAsync(profile);
                    SetProgress(0, $"Đã thêm giọng {profile.Name} · sẵn sàng tạo âm thanh");
                }
                catch (Exception ex)
                {
                    SetProgress(0, $"Đã lưu giọng {profile.Name}; cần thử kết nối lại engine");
                    MessageBox.Show(this, $"Giọng đã lưu trong thư viện, nhưng engine chưa đăng ký được.\n\n{ex.Message}",
                        "Giọng đã lưu", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Không thêm được giọng", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); } catch { }
            SetBusy(false);
        }
    }

    private void RefreshSegmentList()
    {
        if (StyleBox is null || TagStrengthBox is null || TagModeToggle is null) return;
        try
        {
            string globalInstruction = (StyleBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
            double strength = double.Parse((TagStrengthBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "1", System.Globalization.CultureInfo.InvariantCulture);
            ScriptParseResult parsed = ScriptParser.Parse(ScriptBox.Text, TagModeToggle.IsChecked == true, globalInstruction, strength);
            var reusable = _segments
                .GroupBy(x => SegmentSignature(x.Tag, x.Text))
                .ToDictionary(x => x.Key, x => new Queue<SegmentEntry>(x), StringComparer.Ordinal);
            IReadOnlyList<ProjectSegment>? imported = _pendingProjectSegments;
            List<ProjectSegment>? importedAvailable = imported?.ToList();
            _pendingProjectSegments = null;
            _segments.Clear();
            for (int i = 0; i < parsed.Segments.Count; i++)
            {
                SpeechSegment segment = parsed.Segments[i];
                SegmentEntry? entry = null;
                if (importedAvailable is not null)
                {
                    ProjectSegment? saved = importedAvailable.FirstOrDefault(x => x.Order == i + 1 &&
                        string.Equals(x.Tag, segment.Tag, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(x.Text, segment.Text, StringComparison.Ordinal));
                    saved ??= importedAvailable.FirstOrDefault(x =>
                        string.Equals(x.Tag, segment.Tag, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(x.Text, segment.Text, StringComparison.Ordinal));
                    if (saved is not null)
                    {
                        importedAvailable.Remove(saved);
                        entry = SegmentEntry.FromProject(saved, segment);
                    }
                }
                if (entry is null && reusable.TryGetValue(SegmentSignature(segment.Tag, segment.Text), out Queue<SegmentEntry>? queue) && queue.Count > 0)
                {
                    entry = queue.Dequeue();
                    entry.UpdateFromParser(i + 1, segment);
                }
                entry ??= new SegmentEntry(Guid.NewGuid().ToString("N"), i + 1, segment);
                _segments.Add(entry);
            }
            if (SegmentList.SelectedIndex < 0 && _segments.Count > 0) SegmentList.SelectedIndex = 0;
            UpdateSegmentTakeUi();
        }
        catch { _segments.Clear(); }
    }

    private void PreviewSegment_Click(object sender, RoutedEventArgs e)
    {
        if ((_workspaceBusy && _generationCts is null) || !_engineReady) return;
        if (SegmentList.SelectedItem is not SegmentEntry segment)
        {
            MessageBox.Show(this, "Hãy chọn một đoạn trong danh sách.", "Tạo thử đoạn", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _scriptOverride = segment.Tag == "neutral" ? segment.Text : $"[{segment.Tag}] {segment.Text}";
        _previewSegmentId = segment.Id;
        Generate_Click(sender, e);
    }

    private void SegmentList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSegmentTakeUi();

    private void PreviousTake_Click(object sender, RoutedEventArgs e)
    {
        if (SegmentList.SelectedItem is SegmentEntry segment) segment.MoveTake(-1);
        UpdateSegmentTakeUi();
    }

    private void NextTake_Click(object sender, RoutedEventArgs e)
    {
        if (SegmentList.SelectedItem is SegmentEntry segment) segment.MoveTake(1);
        UpdateSegmentTakeUi();
    }

    private void PlaySegmentTake_Click(object sender, RoutedEventArgs e)
    {
        if (SegmentList.SelectedItem is not SegmentEntry segment || segment.CurrentTake is null)
        {
            MessageBox.Show(this, "Câu này chưa có take. Hãy bấm 'Tạo take mới' trước.", "Take từng câu", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string path = ResolveTakePath(segment.CurrentTake.FilePath);
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "Không tìm thấy tệp âm thanh của take này.", "Take từng câu", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        PlayFile(path, trackAsLatest: false);
    }

    private void SelectSegmentTake_Click(object sender, RoutedEventArgs e)
    {
        if (SegmentList.SelectedItem is not SegmentEntry segment || segment.CurrentTake is null) return;
        segment.SelectCurrentTake();
        SaveSegmentWorkspace(showErrors: false);
        UpdateSegmentTakeUi();
    }

    private void BuildSelectedTakes_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is not null) return;
        if (_segments.Count == 0) return;
        List<SegmentTakeEntry?> selected = _segments.Select(x => x.SelectedTake).ToList();
        if (selected.Any(x => x is null))
        {
            int missing = selected.Count(x => x is null);
            MessageBox.Show(this, $"Còn {missing} câu chưa có take được chọn. Hãy tạo/chọn take cho đủ rồi dựng toàn bài.",
                "Chưa đủ take", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        List<string> files = selected.Select(x => ResolveTakePath(x!.FilePath)).ToList();
        if (files.Any(x => !File.Exists(x)))
        {
            MessageBox.Show(this, "Có take bị mất tệp WAV. Hãy tạo lại câu được báo thiếu.", "Thiếu tệp take", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string? work = null;
        try
        {
            string output = Path.Combine(OutputDirectory, $"vang_studio_takes_{DateTime.Now:yyyyMMdd_HHmmss}.wav");
            work = Path.Combine(_root, "data", "take-assembly", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            var adjusted = new List<string>();
            for (int i = 0; i < files.Count; i++)
            {
                string part = Path.Combine(work, $"part_{i:000}.wav");
                PcmWaveTools.RewriteTrailingPause(files[i], part, _segments[i].PauseAfterMs);
                adjusted.Add(part);
            }
            ConcatenatePcmWavs(adjusted, output);
            WriteSegmentSidecars(output, _segments.Select(x => x.ToSpeechSegment()).ToList(), adjusted,
                selected[0]!.Seed);
            _latestOutput = output;
            PlayButton.IsEnabled = StopButton.IsEnabled = ExportButton.IsEnabled = true;
            RefreshHistory();
            PlayFile(output);
            SetProgress(100, "Đã dựng toàn bài từ các take được chọn");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Không dựng được toàn bài", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (work is not null) try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private void UpdateSegmentTakeUi()
    {
        if (SegmentTakeStatusText is null) return;
        if (SegmentList.SelectedItem is not SegmentEntry segment)
        {
            SegmentTakeStatusText.Text = "Chọn một câu để tạo và so sánh take.";
            return;
        }
        SegmentTakeStatusText.Text = segment.CurrentTake is null
            ? $"Câu {segment.Index} · chưa có take · nghỉ sau câu {segment.PauseAfterMs} ms"
            : $"Câu {segment.Index} · {segment.TakeSummary} · nghỉ sau câu {segment.PauseAfterMs} ms";
    }

    private void RegisterTake(SegmentEntry segment, string sourcePath, int seed, VoiceProfile voice, string label)
    {
        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(TakeDirectory, segment.Id);
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, $"{DateTime.Now:yyyyMMdd_HHmmss}_{id[..8]}.wav");
        File.Copy(sourcePath, destination, overwrite: false);
        string relativePath = Path.GetRelativePath(_root, destination);
        segment.AddTake(new SegmentTakeEntry(id, relativePath, label, seed, voice.Id,
            EffectiveEngineLabel, "omnivoice-base-Q8_0", DateTimeOffset.Now));
        SaveSegmentWorkspace(showErrors: false);
        UpdateSegmentTakeUi();
    }

    private string ResolveTakePath(string path) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(_root, path));

    private static string SegmentSignature(string tag, string text) => $"{tag.Trim().ToLowerInvariant()}\u001f{text.Trim()}";

    private void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is not null || _benchmarkCts is not null) return;
        string projectDirectory = Path.Combine(_root, "projects");
        Directory.CreateDirectory(projectDirectory);
        var dialog = new OpenFileDialog { Title = "Mở dự án Vang Studio", Filter = "Dự án Vang Studio (*.gpuvoice.json)|*.gpuvoice.json", InitialDirectory = projectDirectory };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            VoiceProject project = ProjectStore.Load(dialog.FileName);
            ApplyProject(project);
            _currentProjectPath = dialog.FileName;
            _projectCreatedAt = project.CreatedAt;
            ProjectTitleText.Text = project.Name;
            SaveState(showErrors: false);
            RefreshSegmentList();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Không mở được dự án", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void SaveProject_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is not null || _benchmarkCts is not null) return;
        string projectDirectory = Path.Combine(_root, "projects");
        Directory.CreateDirectory(projectDirectory);
        if (_currentProjectPath is null)
        {
            var dialog = new SaveFileDialog
            {
                Title = "Lưu dự án Vang Studio",
                Filter = "Dự án Vang Studio (*.gpuvoice.json)|*.gpuvoice.json",
                InitialDirectory = projectDirectory,
                FileName = $"du_an_{DateTime.Now:yyyyMMdd_HHmm}.gpuvoice.json"
            };
            if (dialog.ShowDialog(this) != true) return;
            _currentProjectPath = dialog.FileName;
        }
        try
        {
            string name = Path.GetFileName(_currentProjectPath).Replace(".gpuvoice.json", "", StringComparison.OrdinalIgnoreCase);
            VoiceProject project = CaptureProject(name);
            ProjectStore.Save(_currentProjectPath, project);
            ProjectTitleText.Text = name;
            SetProgress((int)GenerationProgress.Value, $"Đã lưu dự án: {name}");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Không lưu được dự án", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private VoiceProject CaptureProject(string name)
    {
        int steps = int.Parse(((RadioButton)new[] { TurboQuality, FastQuality, BalancedQuality, BestQuality }.First(x => x.IsChecked == true)).Tag.ToString()!);
        return new VoiceProject(ProjectStore.CurrentSchemaVersion, name, ScriptBox.Text, (VoiceSelector.SelectedItem as VoiceProfile)?.Id ?? "builtin-adam",
            SeedBox.Text, SpeedSlider.Value, TagModeToggle.IsChecked == true, TagStrengthBox.SelectedIndex,
            StyleBox.SelectedIndex, steps, _projectCreatedAt, DateTimeOffset.Now,
            _segments.Select(x => x.ToProjectSegment()).ToArray(), _pronunciationRules.ToArray());
    }

    private void ApplyProject(VoiceProject project)
    {
        _restoringState = true;
        try
        {
            ScriptBox.Text = project.Script;
            SeedBox.Text = project.Seed;
            SpeedSlider.Value = Math.Clamp(project.Speed, SpeedSlider.Minimum, SpeedSlider.Maximum);
            TagModeToggle.IsChecked = project.InterpretTags;
            TagStrengthBox.SelectedIndex = Math.Clamp(project.TagStrengthIndex, 0, TagStrengthBox.Items.Count - 1);
            StyleBox.SelectedIndex = Math.Clamp(project.StyleIndex, 0, StyleBox.Items.Count - 1);
            RadioButton? quality = new[] { TurboQuality, FastQuality, BalancedQuality, BestQuality }
                .FirstOrDefault(x => x.Tag?.ToString() == project.QualitySteps.ToString());
            if (quality is not null) quality.IsChecked = true;
            VoiceSelector.SelectedItem = _voices.FirstOrDefault(x => x.Id == project.SelectedVoiceId) ?? _voices.FirstOrDefault();
            _pendingProjectSegments = project.Segments ?? Array.Empty<ProjectSegment>();
            _pronunciationRules = project.PronunciationRules ?? Array.Empty<PronunciationRule>();
        }
        finally { _restoringState = false; }
    }

    private void TryRestoreDraftProjectSegments()
    {
        try
        {
            if (!File.Exists(DraftProjectPath)) return;
            VoiceProject draft = ProjectStore.Load(DraftProjectPath);
            if (string.Equals(draft.Script, ScriptBox.Text, StringComparison.Ordinal))
            {
                _pendingProjectSegments = draft.Segments;
                _pronunciationRules = draft.PronunciationRules ?? Array.Empty<PronunciationRule>();
            }
        }
        catch (Exception ex) { AppendLog($"[Bản nháp câu] Không đọc được: {ex.Message}"); }
    }

    private void SaveSegmentWorkspace(bool showErrors)
    {
        try
        {
            if (_segments.Count == 0) return;
            string name = _currentProjectPath is null
                ? "Bản nháp tự động"
                : Path.GetFileName(_currentProjectPath).Replace(".gpuvoice.json", "", StringComparison.OrdinalIgnoreCase);
            ProjectStore.Save(DraftProjectPath, CaptureProject(name));
            if (_currentProjectPath is not null)
                ProjectStore.Save(_currentProjectPath, CaptureProject(name));
        }
        catch (Exception ex)
        {
            AppendLog($"[Bản nháp câu] Không lưu được: {ex.Message}");
            if (showErrors) MessageBox.Show(this, ex.Message, "Không lưu được take", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        bool videoWorkspace = RightTabs?.SelectedIndex == 2;
        bool textInputFocused = Keyboard.FocusedElement is TextBoxBase or ComboBox or ComboBoxItem;
        if (videoWorkspace && !textInputFocused && e.Key == Key.Space && VideoPreviewElement?.Source is not null)
        {
            VideoPlay_Click(sender, e);
            e.Handled = true;
        }
        else if (videoWorkspace && !textInputFocused && e.Key == Key.Delete && _videoRenderCts is null && VideoSceneList?.IsKeyboardFocusWithin == true)
        {
            RemoveSelectedScene_Click(sender, e);
            e.Handled = true;
        }
        else if (videoWorkspace && !textInputFocused && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.Z)
        {
            UndoVideo_Click(sender, e);
            e.Handled = true;
        }
        else if (videoWorkspace && !textInputFocused && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.Y)
        {
            RedoVideo_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && e.Key == Key.S)
        {
            if (videoWorkspace) SaveVideoProject_Click(sender, e);
            else SaveProject_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && e.Key == Key.S)
        {
            if (videoWorkspace) SaveAsVideoProject_Click(sender, e);
            else SaveProject_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.Enter)
        {
            PreviewSelection_Click(sender, e);
            e.Handled = true;
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleInspector_Click(object sender, RoutedEventArgs e)
    {
        _inspectorManuallyToggled = true;
        SetInspectorVisible(!_inspectorVisible);
    }

    private void WorkspaceTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RightTabs is null || InspectorToggleButton is null || !ReferenceEquals(e.OriginalSource, RightTabs)) return;
        bool editorPage = RightTabs.SelectedIndex == 0;
        InspectorToggleButton.Visibility = editorPage ? Visibility.Visible : Visibility.Collapsed;
        UpdateGenerationTransportVisibility();
        if (editorPage && !_inspectorManuallyToggled) ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout() => SetInspectorVisible(ActualWidth >= 1180);

    private void SetInspectorVisible(bool visible)
    {
        if (InspectorPanel is null || InspectorColumn is null || InspectorGap is null || InspectorToggleButton is null) return;
        _inspectorVisible = visible;
        InspectorPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        InspectorColumn.Width = visible ? new GridLength(306) : new GridLength(0);
        InspectorGap.Width = visible ? new GridLength(8) : new GridLength(0);
        InspectorToggleButton.Content = visible ? "Ẩn cài đặt" : "Hiện cài đặt";
    }

    private void QueueUiSnapshotIfRequested()
    {
        string? path = Environment.GetEnvironmentVariable("GPUVOICE_CAPTURE_PATH") ?? Environment.GetEnvironmentVariable("GPUVOICE_UI_SNAPSHOT");
        if (string.IsNullOrWhiteSpace(path)) return;
        bool maximize = Environment.GetEnvironmentVariable("GPUVOICE_UI_MAXIMIZED") == "1";
        if (maximize)
        {
            WindowState = WindowState.Maximized;
        }
        else
        {
            if (double.TryParse(Environment.GetEnvironmentVariable("GPUVOICE_UI_WIDTH"), out double width)) Width = Math.Max(MinWidth, width);
            if (double.TryParse(Environment.GetEnvironmentVariable("GPUVOICE_UI_HEIGHT"), out double height)) Height = Math.Max(MinHeight, height);
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("GPUVOICE_UI_TAB"), out int tab) && tab >= 0 && tab < RightTabs.Items.Count)
            RightTabs.SelectedIndex = tab;
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(700);
            UpdateLayout();
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int pixelWidth = Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX));
            int pixelHeight = Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
            var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            bitmap.Render(this);
            string fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (FileStream stream = File.Create(fullPath)) encoder.Save(stream);
            Close();
        }, DispatcherPriority.ApplicationIdle);
    }

    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaximizeButton is not null) MaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
    }

    private void PreviewSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_workspaceBusy || !_engineReady) return;
        string selection = ScriptBox.SelectedText.Trim();
        bool usedFirstSentence = false;
        if (selection.Length == 0)
        {
            // The primary action is novice-friendly: with no selection, use
            // the first parsed sentence instead of blocking on a modal dialog.
            RefreshSegmentList();
            SegmentEntry? first = _segments.FirstOrDefault();
            selection = first is null ? ScriptBox.Text.Trim() : (first.Tag == "neutral" ? first.Text : $"[{first.Tag}] {first.Text}");
            usedFirstSentence = first is not null;
            if (string.IsNullOrWhiteSpace(selection))
            {
                MessageBox.Show(this, "Hãy nhập ít nhất một câu để nghe thử.", "Nghe thử câu đầu", MessageBoxButton.OK, MessageBoxImage.Information);
                ScriptBox.Focus();
                return;
            }
        }
        _scriptOverride = selection;
        _previewSegmentId = usedFirstSentence ? _segments.FirstOrDefault()?.Id : null;
        Generate_Click(sender, e);
    }

    private void Paste_Click(object sender, RoutedEventArgs e) { if (!ScriptBox.IsReadOnly && Clipboard.ContainsText()) ScriptBox.SelectedText = Clipboard.GetText(); }
    private void OpenText_Click(object sender, RoutedEventArgs e)
    {
        if (ScriptBox.IsReadOnly) return;
        var dialog = new OpenFileDialog { Filter = "Văn bản UTF-8 (*.txt)|*.txt|Tất cả tệp (*.*)|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) ScriptBox.Text = File.ReadAllText(dialog.FileName, Encoding.UTF8);
    }
    private void SaveText_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "Văn bản UTF-8 (*.txt)|*.txt", FileName = $"kich_ban_{DateTime.Now:yyyyMMdd_HHmm}.txt" };
        if (dialog.ShowDialog(this) == true) File.WriteAllText(dialog.FileName, ScriptBox.Text, new UTF8Encoding(false));
    }
    private void CopyLog_Click(object sender, RoutedEventArgs e) { if (!string.IsNullOrWhiteSpace(LogBox.Text)) Clipboard.SetText(LogBox.Text); }
    private void ScriptBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (CharCount is not null) CharCount.Text = $"{ScriptBox.Text.Length:N0} ký tự · tự động lưu";
        if (_restoringState) return;
        _draftSaveTimer.Stop();
        _draftSaveTimer.Start();
    }

    private void RestoreState()
    {
        UserState? state = _stateStore.Load();
        if (state is null || state.SchemaVersion is not (1 or 2)) return;
        _restoringState = true;
        try
        {
            ScriptBox.Text = state.Script;
            SeedBox.Text = state.Seed;
            SpeedSlider.Value = Math.Clamp(state.Speed, SpeedSlider.Minimum, SpeedSlider.Maximum);
            TagModeToggle.IsChecked = state.InterpretTags;
            TagStrengthBox.SelectedIndex = Math.Clamp(state.TagStrengthIndex, 0, TagStrengthBox.Items.Count - 1);
            StyleBox.SelectedIndex = Math.Clamp(state.StyleIndex, 0, StyleBox.Items.Count - 1);
            RadioButton? quality = new[] { TurboQuality, FastQuality, BalancedQuality, BestQuality }
                .FirstOrDefault(x => x.Tag?.ToString() == state.QualitySteps.ToString());
            if (quality is not null) quality.IsChecked = true;
            VoiceProfile? selected = _voices.FirstOrDefault(x => x.Id == state.SelectedVoiceId);
            VoiceSelector.SelectedItem = selected ?? _voices.FirstOrDefault();
        }
        finally { _restoringState = false; }
    }

    private void SaveState(bool showErrors)
    {
        try
        {
            int steps = int.Parse(((RadioButton)new[] { TurboQuality, FastQuality, BalancedQuality, BestQuality }.First(x => x.IsChecked == true)).Tag.ToString()!);
            _stateStore.Save(new UserState(2, ScriptBox.Text, SeedBox.Text, SpeedSlider.Value,
                TagModeToggle.IsChecked == true, TagStrengthBox.SelectedIndex, StyleBox.SelectedIndex, steps,
                (VoiceSelector.SelectedItem as VoiceProfile)?.Id));
        }
        catch (Exception ex)
        {
            AppendLog($"[Tự động lưu] Không lưu được trạng thái: {ex.Message}");
            if (showErrors) MessageBox.Show(this, ex.Message, "Không lưu được trạng thái", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task<string> ComputeEngineIdentityAsync(CancellationToken token)
    {
        SetProgress((int)GenerationProgress.Value, "Đang xác minh model và runtime cho cache…");
        string identity = await Task.Run(() => SegmentCache.BuildKey(
            SegmentCache.HashFile(ServerPath), SegmentCache.HashFile(ModelPath), SegmentCache.HashFile(CodecPath),
            _activeNoFlashAttention ? EngineModes.VulkanNoFlashAttention : EngineModes.VulkanDefault,
            _confirmedBackend ?? "auto", _confirmedDeviceName ?? ""), token);
        token.ThrowIfCancellationRequested();
        return identity;
    }

    private string ComputeVoiceIdentity(VoiceProfile profile)
    {
        string referencePath = GetVoiceCodesPath(profile) ?? GetVoiceAudioPath(profile);
        string transcript = profile.Transcript;
        if (!string.IsNullOrWhiteSpace(profile.TranscriptFile))
        {
            string path = ResolveVoiceAsset(profile, profile.TranscriptFile);
            if (File.Exists(path)) transcript = File.ReadAllText(path, Encoding.UTF8).Trim();
        }
        return SegmentCache.BuildKey(profile.Id, SegmentCache.HashFile(referencePath), transcript.Trim());
    }

    private static void WriteSegmentSidecars(string outputPath, IReadOnlyList<SpeechSegment> segments, IReadOnlyList<string> rendered, int seed)
    {
        if (segments.Count != rendered.Count) throw new InvalidOperationException("Không đủ đoạn để tạo phụ đề.");
        var timing = new List<SegmentTiming>();
        var srt = new StringBuilder();
        TimeSpan position = TimeSpan.Zero;
        for (int i = 0; i < segments.Count; i++)
        {
            WavePart wave = ReadWave(rendered[i]);
            double bytesPerSecond = wave.SampleRate * wave.Channels * (wave.BitsPerSample / 8D);
            TimeSpan duration = TimeSpan.FromSeconds(wave.Data.Length / bytesPerSecond);
            TimeSpan end = position + duration;
            timing.Add(new SegmentTiming(i + 1, segments[i].Text, segments[i].Tag, seed + i, position, end, duration));
            srt.AppendLine((i + 1).ToString());
            srt.AppendLine($"{FormatSrtTime(position)} --> {FormatSrtTime(end)}");
            srt.AppendLine(segments[i].Text.Trim());
            srt.AppendLine();
            position = end;
        }

        string srtPath = Path.ChangeExtension(outputPath, ".srt");
        string metadataPath = Path.ChangeExtension(outputPath, ".segments.json");
        File.WriteAllText(srtPath, srt.ToString(), new UTF8Encoding(true));
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(timing, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private static string FormatSrtTime(TimeSpan value)
    {
        int hours = (int)value.TotalHours;
        return $"{hours:00}:{value.Minutes:00}:{value.Seconds:00},{value.Milliseconds:000}";
    }

    private static void WriteRecoveryManifest(string workDirectory, RecoveryManifest manifest)
    {
        string path = Path.Combine(workDirectory, "job.json");
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private (string Directory, RecoveryManifest Manifest)? FindLatestRecovery()
    {
        string recoveryRoot = Path.Combine(_root, "data", "recovery");
        if (!Directory.Exists(recoveryRoot)) return null;
        foreach (string path in Directory.EnumerateFiles(recoveryRoot, "job.json", SearchOption.AllDirectories)
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            try
            {
                RecoveryManifest? manifest = JsonSerializer.Deserialize<RecoveryManifest>(File.ReadAllText(path, Encoding.UTF8));
                if (manifest is null || manifest.SchemaVersion != 2 || manifest.CompletedSegments > manifest.TotalSegments ||
                    (manifest.Plan is not null && manifest.Plan.Count != manifest.TotalSegments) ||
                    manifest.TotalSegments <= 0 || string.IsNullOrWhiteSpace(manifest.Script) || File.Exists(manifest.OutputPath)) continue;
                string directory = Path.GetDirectoryName(path)!;
                bool completedFilesExist = Enumerable.Range(0, manifest.CompletedSegments)
                    .All(i => File.Exists(Path.Combine(directory, $"seg_{i:000}_final.wav")));
                if (completedFilesExist) return (directory, manifest);
            }
            catch { }
        }
        return null;
    }

    private void UpdateRecoveryButton()
    {
        if (ResumeJobButton is null) return;
        (string Directory, RecoveryManifest Manifest)? recovery = FindLatestRecovery();
        ResumeJobButton.IsEnabled = _generationCts is null && _engineReady && recovery is not null;
        ResumeJobButton.Content = recovery is null ? "Tiếp tục" : $"Tiếp tục {recovery.Value.Manifest.CompletedSegments}/{recovery.Value.Manifest.TotalSegments}";
    }

    private static int FindFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private bool TryAcquireInstanceLock()
    {
        string canonicalRoot;
        try { canonicalRoot = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant(); }
        catch { canonicalRoot = _root.ToUpperInvariant(); }
        string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRoot)))[..16];
        string name = $"Local\\VangStudio.Data.{suffix}";
        try
        {
            _instanceMutex = new Mutex(true, name, out bool createdNew);
            if (createdNew) return true;
            _instanceMutex.Dispose();
            _instanceMutex = null;
            return false;
        }
        catch (Exception ex)
        {
            // A mutex failure must not make a portable copy unusable. Keep a
            // diagnostic trail and fall back to the old best-effort check.
            AppendLog($"[Storage] Không tạo được khóa phiên: {ex.Message}");
            return true;
        }
    }

    private static void AddArg(ProcessStartInfo start, string value) => start.ArgumentList.Add(value);
    private static void AddArg(ProcessStartInfo start, string name, string value) { start.ArgumentList.Add(name); start.ArgumentList.Add(value); }
    private static string DisplayTag(string tag) => tag == "neutral" ? "tự nhiên" : tag;
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
    private static void TryDeleteDirectory(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { } }
}

public sealed record HistoryEntry(string Path, string Name, string Time);
public sealed record WavePart(short AudioFormat, short Channels, int SampleRate, short BitsPerSample, byte[] Data);
public sealed record WaveInfo(short AudioFormat, short Channels, int SampleRate, short BitsPerSample, long DataOffset, int DataLength);
public sealed record RecoveryManifest(int SchemaVersion, DateTimeOffset CreatedAt, string Script, string OutputPath,
    int Steps, double Speed, int Seed, int CompletedSegments, int TotalSegments, string Backend,
    string VoiceId, string VoiceName, bool InterpretTags, int TagStrengthIndex, int StyleIndex, bool PreviewOnly,
    IReadOnlyList<PlannedSpeech>? Plan = null);
public sealed record PlannedSpeech(SpeechSegment Segment, string EngineText, string? WorkspaceSegmentId);
public sealed record SegmentTiming(int Index, string Text, string Tag, int Seed, TimeSpan Start, TimeSpan End, TimeSpan Duration);
public sealed record VideoNarrationCue(int Index, string Text, string Tag, TimeSpan Start, TimeSpan Duration)
{
    public string StartLabel => $"{(int)Start.TotalMinutes:00}:{Start.Seconds:00}";
    public string DetailLabel => $"{Tag} · {Duration.TotalSeconds:0.0}s";
}
public sealed record VideoScenePlacement(
    string Id,
    int CueIndex,
    string Text,
    string Tag,
    int VideoStartMs,
    int VideoEndMs,
    int AudioTrimStartMs,
    int AudioDurationMs)
{
    public int SceneDurationMs => VideoEndMs - VideoStartMs;
    public string RangeLabel => $"{FormatMs(VideoStartMs)}–{FormatMs(VideoEndMs)}";
    public string FitLabel
    {
        get
        {
            int delta = SceneDurationMs - AudioDurationMs;
            if (Math.Abs(delta) <= 300) return "Khớp cảnh";
            return delta > 0 ? $"Cảnh dư {delta / 1000D:0.0}s" : $"Lời dài hơn {Math.Abs(delta) / 1000D:0.0}s";
        }
    }
    public Brush FitBrush => AudioDurationMs <= SceneDurationMs
        ? new SolidColorBrush(Color.FromRgb(50, 177, 158))
        : AudioDurationMs - SceneDurationMs <= 1000
            ? new SolidColorBrush(Color.FromRgb(220, 161, 70))
            : new SolidColorBrush(Color.FromRgb(207, 103, 132));

    public VideoSceneState ToState() => new(Id, CueIndex, Text, Tag, VideoStartMs, VideoEndMs, AudioTrimStartMs, AudioDurationMs);
    public static VideoScenePlacement FromState(VideoSceneState state) => new(state.Id, state.CueIndex, state.Text, state.Tag,
        state.VideoStartMs, state.VideoEndMs, state.AudioTrimStartMs, state.AudioDurationMs);
    private static string FormatMs(int milliseconds)
    {
        TimeSpan time = TimeSpan.FromMilliseconds(milliseconds);
        return $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds / 100}";
    }
}
public sealed class SegmentEntry : INotifyPropertyChanged
{
    private int _index;
    private SpeechSegment _speech;
    private string _engineText;
    private int _pauseAfterMs;
    private int _currentTakeIndex = -1;
    private string? _selectedTakeId;

    public SegmentEntry(string id, int index, SpeechSegment speech)
    {
        Id = id;
        _index = index;
        _speech = speech;
        _engineText = ScriptParser.BuildEngineText(speech);
        _pauseAfterMs = speech.PauseAfterMs;
    }

    public string Id { get; }
    public int Index { get => _index; private set { _index = value; OnChanged(nameof(Index)); } }
    public string Tag => _speech.Tag;
    public string Text => _speech.Text;
    public string EngineText
    {
        get => _engineText;
        set
        {
            _engineText = string.IsNullOrWhiteSpace(value) ? ScriptParser.BuildEngineText(ToSpeechSegment()) : value.Trim();
            OnChanged(nameof(EngineText));
        }
    }
    public ObservableCollection<SegmentTakeEntry> Takes { get; } = new();
    public int PauseAfterMs
    {
        get => _pauseAfterMs;
        set
        {
            _pauseAfterMs = Math.Clamp(value, 0, 5000);
            OnChanged(nameof(PauseAfterMs));
        }
    }
    public SegmentTakeEntry? CurrentTake => _currentTakeIndex >= 0 && _currentTakeIndex < Takes.Count ? Takes[_currentTakeIndex] : null;
    public SegmentTakeEntry? SelectedTake => Takes.FirstOrDefault(x => x.Id == _selectedTakeId);
    public string TakeSummary => CurrentTake is null
        ? "Chưa có take"
        : $"Take {_currentTakeIndex + 1}/{Takes.Count}{(CurrentTake.Id == _selectedTakeId ? " · ĐANG DÙNG" : " · chưa chọn")}";
    public string SelectedTakeSummary => SelectedTake is null ? "Chưa chọn bản dùng" : $"Đang dùng: {SelectedTake.Label}";

    public void UpdateFromParser(int index, SpeechSegment speech)
    {
        Index = index;
        _speech = speech;
        OnChanged(nameof(Tag));
        OnChanged(nameof(Text));
    }

    public void AddTake(SegmentTakeEntry take)
    {
        Takes.Add(take);
        _currentTakeIndex = Takes.Count - 1;
        _selectedTakeId = take.Id;
        NotifyTakeState();
    }

    public void MoveTake(int delta)
    {
        if (Takes.Count == 0) return;
        _currentTakeIndex = (_currentTakeIndex + delta + Takes.Count) % Takes.Count;
        NotifyTakeState();
    }

    public void SelectCurrentTake()
    {
        if (CurrentTake is null) return;
        _selectedTakeId = CurrentTake.Id;
        NotifyTakeState();
    }

    public SpeechSegment ToSpeechSegment() => _speech with { PauseAfterMs = PauseAfterMs };

    public ProjectSegment ToProjectSegment() => new(Id, Index, Tag, Text, EngineText, PauseAfterMs, _selectedTakeId,
        Takes.Select(x => new ProjectTake(x.Id, x.FilePath, x.Label, x.Seed, x.VoiceId, x.Engine, x.Model, x.CreatedAt)).ToArray());

    public static SegmentEntry FromProject(ProjectSegment saved, SpeechSegment speech)
    {
        var entry = new SegmentEntry(string.IsNullOrWhiteSpace(saved.Id) ? Guid.NewGuid().ToString("N") : saved.Id, saved.Order, speech)
        {
            PauseAfterMs = saved.PauseAfterMs,
            EngineText = string.IsNullOrWhiteSpace(saved.EngineText) ? ScriptParser.BuildEngineText(speech) : saved.EngineText,
            _selectedTakeId = saved.SelectedTakeId
        };
        foreach (ProjectTake take in saved.Takes ?? Array.Empty<ProjectTake>())
            entry.Takes.Add(new SegmentTakeEntry(take.Id, take.FilePath, take.Label, take.Seed, take.VoiceId, take.Engine, take.Model, take.CreatedAt));
        entry._currentTakeIndex = entry.Takes.Count == 0 ? -1 : Math.Max(0, entry.Takes.ToList().FindIndex(x => x.Id == entry._selectedTakeId));
        if (entry._currentTakeIndex < 0 && entry.Takes.Count > 0) entry._currentTakeIndex = 0;
        entry.NotifyTakeState();
        return entry;
    }

    private void NotifyTakeState()
    {
        OnChanged(nameof(CurrentTake));
        OnChanged(nameof(SelectedTake));
        OnChanged(nameof(TakeSummary));
        OnChanged(nameof(SelectedTakeSummary));
    }

    private void OnChanged(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record SegmentTakeEntry(
    string Id,
    string FilePath,
    string Label,
    int Seed,
    string VoiceId,
    string Engine,
    string Model,
    DateTimeOffset CreatedAt);
public sealed record BenchmarkMeasurement(double Seconds, double Rtf, double AudioSeconds);
