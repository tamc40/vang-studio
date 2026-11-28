using System.IO;
using System.Text;
using System.Text.Json;

namespace GPUVoiceWpf;

public sealed class VoiceLibraryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _root;
    private readonly string _libraryPath;
    private readonly string _voiceDirectory;

    public VoiceLibraryStore(string applicationRoot)
    {
        _root = applicationRoot;
        _libraryPath = Path.Combine(_root, "data", "voices.json");
        _voiceDirectory = Path.Combine(_root, "voices");
    }

    public IReadOnlyList<VoiceProfile> Load()
    {
        var result = new List<VoiceProfile> { CreateAdamProfile() };
        try
        {
            if (!File.Exists(_libraryPath)) return result;
            List<VoiceProfile>? stored = JsonSerializer.Deserialize<List<VoiceProfile>>(File.ReadAllText(_libraryPath, Encoding.UTF8), JsonOptions);
            if (stored is null) throw new InvalidDataException("Thư viện giọng rỗng hoặc không hợp lệ.");
            // Keep missing samples visible. Silently dropping them would allow the next
            // import to overwrite voices.json without the user's existing profiles.
            result.AddRange(stored.Where(x => x is not null && !x.BuiltIn));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Không đọc được thư viện giọng: {_libraryPath}. Hãy khôi phục voices.json từ bản sao lưu trước khi thêm giọng mới.", ex);
        }
        return result;
    }

    public VoiceProfile Import(string sourceWav, string name, string transcript, string notes)
    {
        if (!File.Exists(sourceWav)) throw new FileNotFoundException("Không tìm thấy âm thanh mẫu.", sourceWav);
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Tên giọng không được để trống.");
        if (string.IsNullOrWhiteSpace(transcript)) throw new InvalidOperationException("Cần nhập đúng lời đã nói trong âm thanh mẫu.");

        // Validate the existing JSON before copying anything or writing a new library.
        List<VoiceProfile> profiles = Load().Where(x => !x.BuiltIn).ToList();
        Directory.CreateDirectory(_voiceDirectory);
        string id = Guid.NewGuid().ToString("N");
        string relative = Path.Combine("voices", $"{id}.wav");
        string destination = Path.Combine(_root, relative);
        File.Copy(sourceWav, destination, overwrite: false);

        var profile = new VoiceProfile(id, name.Trim(), relative, transcript.Trim(), notes.Trim(), false, false, DateTimeOffset.Now);
        profiles.Add(profile);
        try { Save(profiles); }
        catch { File.Delete(destination); throw; }
        return profile;
    }

    public string GetAudioPath(VoiceProfile profile) => Path.GetFullPath(Path.Combine(_root, profile.AudioFile));

    public string? GetCodesPath(VoiceProfile profile) => string.IsNullOrWhiteSpace(profile.CodesFile)
        ? null
        : Path.GetFullPath(Path.Combine(_root, profile.CodesFile));

    public static WavAnalysis AnalyzeWav(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length < 44 || Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF" || Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
            throw new InvalidOperationException("Âm thanh mẫu phải là tệp WAV hợp lệ.");

        short format = 0, channels = 0, bits = 0;
        int sampleRate = 0, dataOffset = 0, dataSize = 0;
        for (int p = 12; p + 8 <= bytes.Length;)
        {
            string id = Encoding.ASCII.GetString(bytes, p, 4);
            int size = BitConverter.ToInt32(bytes, p + 4);
            int start = p + 8;
            if (size < 0 || start + size > bytes.Length) break;
            if (id == "fmt " && size >= 16)
            {
                format = BitConverter.ToInt16(bytes, start);
                channels = BitConverter.ToInt16(bytes, start + 2);
                sampleRate = BitConverter.ToInt32(bytes, start + 4);
                bits = BitConverter.ToInt16(bytes, start + 14);
            }
            else if (id == "data")
            {
                dataOffset = start;
                dataSize = size;
            }
            p = start + size + (size & 1);
        }

        if (format != 1 || channels <= 0 || sampleRate <= 0 || bits != 16 || dataSize <= 0)
            throw new InvalidOperationException("Hiện chỉ hỗ trợ WAV PCM 16-bit để sao giọng.");

        long sampleCount = dataSize / 2;
        double sumSquares = 0;
        int peak = 0, clipped = 0;
        for (int p = dataOffset; p + 1 < dataOffset + dataSize; p += 2)
        {
            int value = Math.Abs((int)BitConverter.ToInt16(bytes, p));
            peak = Math.Max(peak, value);
            if (value >= 32700) clipped++;
            double normalized = value / 32768D;
            sumSquares += normalized * normalized;
        }

        double duration = dataSize / (double)(sampleRate * channels * 2);
        double rms = sampleCount == 0 ? 0 : Math.Sqrt(sumSquares / sampleCount);
        double clippingRatio = sampleCount == 0 ? 0 : clipped / (double)sampleCount;
        return new(duration, sampleRate, channels, rms, peak / 32768D, clippingRatio);
    }

    private void Save(IReadOnlyList<VoiceProfile> profiles)
    {
        string? directory = Path.GetDirectoryName(_libraryPath);
        if (directory is null) throw new InvalidOperationException("Không xác định được thư mục thư viện giọng.");
        Directory.CreateDirectory(directory);
        string temp = _libraryPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(profiles, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, _libraryPath, overwrite: true);
    }

    public static VoiceProfile CreateAdamProfile() => new(
        "builtin-adam", "Adam", Path.Combine("references", "adam_9s.wav"),
        "", "Dominant · Firm · âm mẫu 9 giây", false, true, DateTimeOffset.MinValue,
        Path.Combine("references", "adam_9s.rvq"), Path.Combine("references", "adam_9s.txt"));
}

public sealed record VoiceProfile(
    string Id,
    string Name,
    string AudioFile,
    string Transcript,
    string Notes,
    bool Favorite,
    bool BuiltIn,
    DateTimeOffset CreatedAt,
    string? CodesFile = null,
    string? TranscriptFile = null);

public sealed record WavAnalysis(double DurationSeconds, int SampleRate, int Channels, double Rms, double Peak, double ClippingRatio)
{
    public IReadOnlyList<string> Warnings()
    {
        var warnings = new List<string>();
        if (DurationSeconds < 3) warnings.Add("Âm mẫu ngắn hơn 3 giây; độ giống giọng có thể kém.");
        if (DurationSeconds > 20) warnings.Add("Âm mẫu dài hơn 20 giây; nên cắt một đoạn rõ và ổn định.");
        if (Rms < 0.012) warnings.Add("Âm lượng mẫu rất nhỏ hoặc gần như im lặng.");
        if (ClippingRatio > 0.002) warnings.Add("Âm mẫu có dấu hiệu vỡ tiếng/clipping.");
        return warnings;
    }
}
