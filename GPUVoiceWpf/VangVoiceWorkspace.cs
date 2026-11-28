using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace GPUVoiceWpf;

// Small voice-workspace actions live in a separate partial file so the large
// engine/video controller stays stable while the product moves to a simpler
// voice-first workflow.
public partial class MainWindow
{
    private void NewVoiceProject_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is not null || _benchmarkCts is not null) return;
        if (!string.IsNullOrWhiteSpace(ScriptBox.Text) &&
            MessageBox.Show(this, "Tạo bản nháp mới và bỏ nội dung hiện tại? Bản đã lưu trong Lịch sử/Dự án vẫn giữ nguyên.",
                "Bản nháp mới", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _restoringState = true;
        try
        {
            ScriptBox.Text = string.Empty;
            SeedBox.Text = "42";
            SpeedSlider.Value = 1.0;
            TagModeToggle.IsChecked = true;
            TagStrengthBox.SelectedIndex = Math.Min(1, TagStrengthBox.Items.Count - 1);
            StyleBox.SelectedIndex = 0;
            BalancedQuality.IsChecked = true;
            VoiceSelector.SelectedIndex = _voices.Count > 0 ? 0 : -1;
            _currentProjectPath = null;
            _pronunciationRules = Array.Empty<PronunciationRule>();
            _pendingProjectSegments = null;
            _projectCreatedAt = DateTimeOffset.Now;
            ProjectTitleText.Text = "Bản nháp mới";
            _latestOutput = null;
            _selectedHistoryPath = null;
            _currentAudioPath = null;
            _player.Stop();
            PlayButton.IsEnabled = StopButton.IsEnabled = ExportButton.IsEnabled = false;
            PlaybackTimeText.Text = "00:00 / 00:00";
            WaveformCanvas.Children.Clear();
        }
        finally { _restoringState = false; }

        RefreshSegmentList();
        SaveState(showErrors: false);
        SetProgress(0, "Đã tạo bản nháp mới");
        ScriptBox.Focus();
    }

    private void SaveVoiceProjectAs_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is not null || _benchmarkCts is not null) return;
        string projectDirectory = Path.Combine(_root, "projects");
        Directory.CreateDirectory(projectDirectory);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Lưu thành dự án Vang Studio",
            Filter = "Dự án Vang Studio (*.gpuvoice.json)|*.gpuvoice.json",
            InitialDirectory = projectDirectory,
            FileName = $"vang_{DateTime.Now:yyyyMMdd_HHmm}.gpuvoice.json",
            DefaultExt = ".gpuvoice.json",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        _currentProjectPath = dialog.FileName;
        SaveProject_Click(sender, e);
    }

    private void GoCompose_Click(object sender, RoutedEventArgs e)
    {
        if (RightTabs is not null) RightTabs.SelectedIndex = 0;
        ScriptBox.Focus();
    }

    private void Pronunciation_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCts is not null || _benchmarkCts is not null) return;
        RefreshSegmentList();
        if (_segments.Count == 0)
        {
            MessageBox.Show(this, "Hãy nhập ít nhất một câu trước khi xem cách đọc.", "Cách đọc", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new PronunciationWindow(_segments.Select(x => x.EngineText).ToArray(), _pronunciationRules) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _pronunciationRules = dialog.ResultRules;
        SaveSegmentWorkspace(showErrors: true);
        SetProgress((int)GenerationProgress.Value, $"Đã lưu {_pronunciationRules.Count} quy tắc cách đọc cho dự án");
    }

    private void HistorySearch_Changed(object sender, TextChangedEventArgs e) => RefreshHistory();

    private async void RetryEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_serverStarting || _engineReady) return;
        RetryEngineButton.Visibility = Visibility.Collapsed;
        await StartServerAsync();
    }

    // Exposed as a small diagnostic helper for future toolbar wiring and for
    // QA smoke runs. It intentionally reports parser notes without changing
    // the script or starting the engine.
    private void CheckScript_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string instruction = StyleBox.SelectedItem is ComboBoxItem style ? style.Tag?.ToString() ?? string.Empty : string.Empty;
            double strength = TagStrengthBox.SelectedItem is ComboBoxItem tag && double.TryParse(tag.Tag?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedStrength)
                ? parsedStrength : 1.0;
            ScriptParseResult parsed = ScriptParser.Parse(ScriptBox.Text, TagModeToggle.IsChecked == true, instruction, strength);
            var warnings = parsed.Notes.Select(x => "• " + x).ToList();
            if (parsed.UnknownTags.Count > 0)
                warnings.Insert(0, "⚠ Tag chưa hỗ trợ: " + string.Join(", ", parsed.UnknownTags.Select(x => $"[{x}]")));
            string notes = warnings.Count == 0 ? "Không có cảnh báo." : string.Join(Environment.NewLine, warnings);
            MessageBox.Show(this, $"Đã nhận {parsed.Segments.Count} đoạn.\n\n{notes}", "Kiểm tra kịch bản", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Kịch bản cần sửa", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
