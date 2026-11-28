using System.IO;
using System.Text;
using System.Text.Json;

namespace GPUVoiceWpf;

public sealed class PortableStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _statePath;

    public PortableStateStore(string applicationRoot)
    {
        _statePath = Path.Combine(applicationRoot, "data", "user-state.json");
    }

    public UserState? Load()
    {
        try
        {
            if (!File.Exists(_statePath)) return null;
            return JsonSerializer.Deserialize<UserState>(File.ReadAllText(_statePath, Encoding.UTF8), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public void Save(UserState state)
    {
        string? directory = Path.GetDirectoryName(_statePath);
        if (directory is null) throw new InvalidOperationException("Không xác định được thư mục lưu trạng thái.");
        Directory.CreateDirectory(directory);
        string tempPath = _statePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(state, JsonOptions), new UTF8Encoding(false));
        File.Move(tempPath, _statePath, overwrite: true);
    }
}

public sealed record UserState(
    int SchemaVersion,
    string Script,
    string Seed,
    double Speed,
    bool InterpretTags,
    int TagStrengthIndex,
    int StyleIndex,
    int QualitySteps,
    string? SelectedVoiceId = null);
