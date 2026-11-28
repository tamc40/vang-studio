using System.Windows;
using System.Windows.Controls;

namespace GPUVoiceWpf;

public partial class MainWindow
{
    private async Task RunGenerationQueueAsync(GenerationJob first)
    {
        if (_processingQueue) return;
        _processingQueue = true;
        try
        {
            GenerationJob job = first;
            while (!_closing && _engineReady)
            {
                _activeGeneration = job;
                UpdateGenerationQueueUi();
                if (!await RunGenerationAsync(job) || _closing || !_engineReady || _generationQueue.Count == 0) break;
                job = TakeNextGeneration();
            }
        }
        finally
        {
            _activeGeneration = null;
            _processingQueue = false;
            UpdateGenerationQueueUi();
        }
    }

    private GenerationJob TakeNextGeneration()
    {
        GenerationJob next = _generationQueue[0];
        _generationQueue.RemoveAt(0);
        return next;
    }

    private async void ContinueQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_processingQueue || _workspaceBusy ||
            _serverStarting || !_engineReady || _closing || _generationQueue.Count == 0) return;
        await RunGenerationQueueAsync(TakeNextGeneration());
    }

    private void RemoveQueuedGeneration_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: GenerationJob job })
            _generationQueue.Remove(job);
        UpdateGenerationQueueUi();
    }

    private void ClearQueue_Click(object sender, RoutedEventArgs e)
    {
        _generationQueue.Clear();
        UpdateGenerationQueueUi();
    }

    private async void SwitchCpu_Click(object sender, RoutedEventArgs e)
    {
        if (_workspaceBusy || _processingQueue || _serverStarting || _closing || !ComponentsReady()) return;
        _cpuOnly = !_cpuOnly;
        StopServer();
        await StartServerAsync();
    }

    private async void SwitchEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_workspaceBusy || _processingQueue || _serverStarting || _closing || !HasTwoEngines) return;
        _useSharedEngine = !_useSharedEngine;
        StopServer();
        await StartServerAsync();
    }

    private void UpdateGenerationQueueUi()
    {
        if (GenerationQueueTab is null) return;
        int waiting = _generationQueue.Count;
        GenerationQueueTab.Header = waiting == 0 ? "☰  Hàng đợi" : $"☰  Hàng đợi ({waiting})";
        ClearQueueButton.IsEnabled = waiting > 0;
        ContinueQueueButton.IsEnabled = waiting > 0 && _engineReady && !_processingQueue && !_workspaceBusy;
        SwitchCpuButton.IsEnabled = !_workspaceBusy && !_processingQueue && !_serverStarting && ComponentsReady();
        SwitchCpuButton.Content = _cpuOnly ? "Quay về tự chọn GPU" : "Chạy bằng CPU";
        SwitchEngineButton.Visibility = HasTwoEngines ? Visibility.Visible : Visibility.Collapsed;
        SwitchEngineButton.IsEnabled = SwitchCpuButton.IsEnabled;
        SwitchEngineButton.Content = _useSharedEngine ? "Quay về engine mới" : "Dùng engine trước";
        QueueSummaryText.Text = _activeGeneration is { } active
            ? $"Đang tạo: {active.Title} · {active.Voice.Name} · {waiting} bài chờ"
            : waiting > 0
                ? $"{waiting} bài đang chờ. Bấm Chạy hàng đợi để bắt đầu."
                : "Khi một bài đang chạy, nhập bài kế tiếp rồi bấm Thêm vào hàng đợi.";
        GenerateButton.Content = _benchmarkCts is not null ? "Đang đo hiệu năng GPU…"
            : _workspaceBusy && _activeGeneration is null ? "Đang xử lý…"
            : _activeGeneration is not null || waiting > 0 ? "+  Thêm vào hàng đợi" : "▶  Tạo toàn bài";
    }
}

internal sealed record GenerationJob(
    string WorkDirectory, RecoveryManifest Snapshot, VoiceProfile Voice, IReadOnlyList<string> Notes, bool PlayFirstSentence)
{
    public string Title
    {
        get
        {
            string firstLine = Snapshot.Plan![0].Segment.Text;
            return firstLine.Length <= 72 ? firstLine : firstLine[..72].TrimEnd() + "…";
        }
    }

    public string Details => $"{Voice.Name} · {Snapshot.TotalSegments} đoạn · {Snapshot.Steps} bước · {Snapshot.Speed:0.00}× · seed {Snapshot.Seed}";
}
