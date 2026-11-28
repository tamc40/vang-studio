using System.Diagnostics;
using System.IO;
using System.Text;

namespace GPUVoiceWpf;

public sealed class VoiceImportService
{
    private readonly string _ffmpeg;
    private readonly string _whisper;
    private readonly string _model;

    public VoiceImportService(string ffmpeg, string whisper, string model)
    {
        _ffmpeg = ffmpeg;
        _whisper = whisper;
        _model = model;
    }

    public bool CanTranscribe => File.Exists(_ffmpeg) && File.Exists(_whisper) && File.Exists(_model);

    public async Task<string> PrepareSampleAsync(string input, string workDirectory, CancellationToken token)
    {
        if (!File.Exists(_ffmpeg)) throw new FileNotFoundException("Thiếu FFmpeg để nhập MP3/WAV.", _ffmpeg);
        if (!File.Exists(input)) throw new FileNotFoundException("Không thấy âm mẫu.", input);
        Directory.CreateDirectory(workDirectory);
        string output = Path.Combine(workDirectory, "reference_24k.wav");
        await RunAsync(_ffmpeg, Path.GetDirectoryName(_ffmpeg)!, new[]
        {
            "-hide_banner", "-loglevel", "error", "-y", "-i", input,
            "-vn", "-ac", "1", "-ar", "24000", "-c:a", "pcm_s16le", output
        }, token);
        _ = VoiceLibraryStore.AnalyzeWav(output);
        return output;
    }

    public async Task<string> SuggestTranscriptAsync(string sample, string workDirectory, CancellationToken token)
    {
        if (!CanTranscribe) throw new InvalidOperationException("Chưa có đủ FFmpeg, Whisper CLI và model ASR cục bộ.");
        string asrWav = Path.Combine(workDirectory, "asr_16k.wav");
        string textBase = Path.Combine(workDirectory, "asr_result");
        await RunAsync(_ffmpeg, Path.GetDirectoryName(_ffmpeg)!, new[]
        {
            "-hide_banner", "-loglevel", "error", "-y", "-i", sample,
            "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", asrWav
        }, token);
        await RunAsync(_whisper, Path.GetDirectoryName(_whisper)!, new[]
        {
            "-m", _model, "-f", asrWav, "-l", "vi", "-ng", "-nt", "-otxt", "-of", textBase
        }, token);
        string textPath = textBase + ".txt";
        if (!File.Exists(textPath)) throw new InvalidDataException("Whisper chưa tạo bản chép lời.");
        string result = (await File.ReadAllTextAsync(textPath, Encoding.UTF8, token)).Trim();
        if (result.Length == 0) throw new InvalidDataException("Whisper không nghe được lời nói trong âm mẫu này.");
        return result;
    }

    private static async Task RunAsync(string executable, string workingDirectory, IEnumerable<string> arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Không mở được " + Path.GetFileName(executable));
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        string error = await stderr;
        _ = await stdout;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(executable)} lỗi ({process.ExitCode}): {error.Trim()}");
    }
}
