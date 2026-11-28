using System.IO;
using System.Windows;
using System.Windows.Media;

namespace GPUVoiceWpf;

public partial class VoiceImportWindow : Window
{
    public string VoiceName => NameBox.Text.Trim();
    public string Transcript => TranscriptBox.Text.Trim();
    public string Notes => NotesBox.Text.Trim();
    private readonly string _samplePath;
    private readonly string _workDirectory;
    private readonly VoiceImportService _importer;
    private readonly MediaPlayer _player = new();
    private readonly CancellationTokenSource _asrCancel = new();

    public VoiceImportWindow(string originalPath, string samplePath, string workDirectory, WavAnalysis analysis, VoiceImportService importer)
    {
        InitializeComponent();
        _samplePath = samplePath;
        _workDirectory = workDirectory;
        _importer = importer;
        FileText.Text = originalPath;
        AnalysisText.Text = $"{analysis.DurationSeconds:0.0}s · {analysis.SampleRate:N0} Hz · {analysis.Channels} kênh · peak {analysis.Peak:P0}";
        NameBox.Text = Path.GetFileNameWithoutExtension(originalPath);
        WarningText.Text = string.Join(Environment.NewLine, analysis.Warnings().Select(x => "• " + x));
        AsrButton.IsEnabled = importer.CanTranscribe;
        if (!importer.CanTranscribe) TranscriptHint.Text = "Whisper chưa sẵn sàng. Hãy tự nhập đúng lời nói trong mẫu.";
        Loaded += (_, _) => NameBox.Focus();
        Closed += (_, _) => { _asrCancel.Cancel(); _player.Close(); };
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        _player.Stop();
        _player.Open(new Uri(_samplePath));
        _player.Play();
    }

    private async void Transcribe_Click(object sender, RoutedEventArgs e)
    {
        AsrButton.IsEnabled = AddButton.IsEnabled = false;
        TranscriptHint.Text = "Đang nhận lời bằng Whisper cục bộ…";
        try
        {
            string suggestion = await _importer.SuggestTranscriptAsync(_samplePath, _workDirectory, _asrCancel.Token);
            TranscriptBox.Text = suggestion;
            TranscriptHint.Text = "Đã gợi ý. Hãy nghe lại, sửa tên riêng và dấu câu trước khi thêm giọng.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TranscriptHint.Text = "Không nhận được lời. Bạn vẫn có thể nhập transcript thủ công.";
            MessageBox.Show(this, ex.Message, "Whisper", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (IsLoaded) { AsrButton.IsEnabled = _importer.CanTranscribe; AddButton.IsEnabled = true; }
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceName.Length == 0)
        {
            MessageBox.Show(this, "Hãy nhập tên giọng.", "Thiếu tên giọng", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (Transcript.Length == 0)
        {
            MessageBox.Show(this, "Hãy nhập đúng lời nói trong âm thanh mẫu.", "Thiếu transcript", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
