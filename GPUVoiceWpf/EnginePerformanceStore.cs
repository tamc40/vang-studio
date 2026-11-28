using System.IO;
using System.Text;
using System.Text.Json;

namespace GPUVoiceWpf;

public static class EngineModes
{
    public const string Auto = "Auto";
    public const string VulkanDefault = "VulkanDefault";
    public const string VulkanNoFlashAttention = "VulkanNoFlashAttention";

    public static bool UsesNoFlashAttention(string selectedMode, string? benchmarkWinner) =>
        selectedMode == VulkanNoFlashAttention ||
        (selectedMode == Auto && benchmarkWinner == VulkanNoFlashAttention);

    public static string Normalize(string? mode) => mode is VulkanDefault or VulkanNoFlashAttention ? mode : Auto;
}

public sealed record EngineBenchmarkResult(
    DateTimeOffset MeasuredAt,
    string VoiceName,
    int Steps,
    double? VulkanDefaultSeconds,
    double? VulkanDefaultRtf,
    double? VulkanNoFaSeconds,
    double? VulkanNoFaRtf,
    string Winner);

public sealed record EnginePerformanceProfile(
    int SchemaVersion,
    string SelectedMode,
    string? BenchmarkWinner,
    EngineBenchmarkResult? LastBenchmark)
{
    public static EnginePerformanceProfile Default { get; } = new(1, EngineModes.Auto, null, null);
}

public sealed class EnginePerformanceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;

    public EnginePerformanceStore(string applicationRoot)
    {
        _path = Path.Combine(applicationRoot, "data", "engine-performance.json");
    }

    public EnginePerformanceProfile Load()
    {
        try
        {
            if (!File.Exists(_path)) return EnginePerformanceProfile.Default;
            EnginePerformanceProfile? value = JsonSerializer.Deserialize<EnginePerformanceProfile>(File.ReadAllText(_path, Encoding.UTF8), JsonOptions);
            if (value is null || value.SchemaVersion != 1) return EnginePerformanceProfile.Default;
            return value with { SelectedMode = EngineModes.Normalize(value.SelectedMode) };
        }
        catch
        {
            return EnginePerformanceProfile.Default;
        }
    }

    public void Save(EnginePerformanceProfile profile)
    {
        string? directory = Path.GetDirectoryName(_path);
        if (directory is null) throw new InvalidOperationException("Không xác định được thư mục lưu cấu hình engine.");
        Directory.CreateDirectory(directory);
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(profile, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, _path, overwrite: true);
    }
}
