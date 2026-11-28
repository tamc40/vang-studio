using System.IO;
using System.Text;
using System.Text.Json;

namespace GPUVoiceWpf;

public static class ProjectStore
{
    public const int CurrentSchemaVersion = 2;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static VoiceProject Load(string path)
    {
        VoiceProject? project = JsonSerializer.Deserialize<VoiceProject>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        if (project is null || project.SchemaVersion is < 1 or > CurrentSchemaVersion)
            throw new InvalidOperationException("Dự án không hợp lệ hoặc thuộc phiên bản chưa được hỗ trợ.");
        return project.SchemaVersion == CurrentSchemaVersion
            ? project with { Segments = project.Segments ?? Array.Empty<ProjectSegment>() }
            : project with
            {
                SchemaVersion = CurrentSchemaVersion,
                Segments = Array.Empty<ProjectSegment>()
            };
    }

    public static void Save(string path, VoiceProject project)
    {
        string? directory = Path.GetDirectoryName(path);
        if (directory is null) throw new InvalidOperationException("Không xác định được thư mục dự án.");
        Directory.CreateDirectory(directory);
        string temp = path + ".tmp";
        VoiceProject current = project with
        {
            SchemaVersion = CurrentSchemaVersion,
            Segments = project.Segments ?? Array.Empty<ProjectSegment>()
        };
        File.WriteAllText(temp, JsonSerializer.Serialize(current, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}

public sealed record VoiceProject(
    int SchemaVersion,
    string Name,
    string Script,
    string SelectedVoiceId,
    string Seed,
    double Speed,
    bool InterpretTags,
    int TagStrengthIndex,
    int StyleIndex,
    int QualitySteps,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    IReadOnlyList<ProjectSegment>? Segments = null,
    IReadOnlyList<PronunciationRule>? PronunciationRules = null);

public sealed record ProjectSegment(
    string Id,
    int Order,
    string Tag,
    string Text,
    string EngineText,
    int PauseAfterMs,
    string? SelectedTakeId,
    IReadOnlyList<ProjectTake> Takes);

public sealed record ProjectTake(
    string Id,
    string FilePath,
    string Label,
    int Seed,
    string VoiceId,
    string Engine,
    string Model,
    DateTimeOffset CreatedAt);
