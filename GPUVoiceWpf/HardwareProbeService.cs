using System.Diagnostics;
using System.Text.Json;

namespace GPUVoiceWpf;

/// <summary>
/// Lightweight Windows adapter probe. It is deliberately advisory: the
/// native GGML runtime remains the source of truth for the backend it can
/// actually load. This avoids coupling the WPF app to a vendor-specific SDK.
/// </summary>
public sealed record HardwareAdapterInfo(
    string Name,
    string? DriverVersion,
    string? PnpDeviceId,
    long? DedicatedMemoryBytes,
    bool IsGpu);

public sealed record HardwareProbeResult(
    IReadOnlyList<HardwareAdapterInfo> Adapters,
    string Summary,
    bool IsWindows,
    string? Error)
{
    public static HardwareProbeResult Empty(string? error = null) =>
        new(Array.Empty<HardwareAdapterInfo>(), "Chưa đọc được thiết bị Windows", OperatingSystem.IsWindows(), error);
}

public static class HardwareProbeService
{
    public static async Task<HardwareProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) return HardwareProbeResult.Empty("Probe GPU chỉ được bật trên Windows.");

        try
        {
            // Win32_VideoController is available on supported Windows versions
            // and does not require a vendor SDK or a new NuGet dependency.
            const string script =
                "Get-CimInstance Win32_VideoController | " +
                "Select-Object Name,DriverVersion,PNPDeviceID,AdapterRAM | " +
                "ConvertTo-Json -Compress";
            var start = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            using var process = new Process { StartInfo = start };
            if (!process.Start()) return HardwareProbeResult.Empty("Không khởi động được bộ đọc thiết bị Windows.");

            string output = await process.StandardOutput.ReadToEndAsync();
            string error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                return HardwareProbeResult.Empty(string.IsNullOrWhiteSpace(error) ? "Windows không trả về adapter." : error.Trim());

            using JsonDocument document = JsonDocument.Parse(output);
            var rows = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToArray()
                : new[] { document.RootElement };
            var adapters = rows
                .Select(ReadAdapter)
                .Where(x => x is not null)
                .Cast<HardwareAdapterInfo>()
                .ToArray();
            string summary = adapters.Length == 0
                ? "Không tìm thấy adapter đồ họa"
                : string.Join(" · ", adapters.Select(FormatAdapter));
            return new HardwareProbeResult(adapters, summary, true, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return HardwareProbeResult.Empty(ex.Message);
        }
    }

    private static HardwareAdapterInfo? ReadAdapter(JsonElement row)
    {
        string name = ReadString(row, "Name");
        if (name.Length == 0) return null;
        long? memory = null;
        if (row.TryGetProperty("AdapterRAM", out JsonElement memoryValue) &&
            memoryValue.ValueKind == JsonValueKind.Number && memoryValue.TryGetInt64(out long parsed) && parsed > 0)
            memory = parsed;
        return new HardwareAdapterInfo(
            name,
            ReadNullableString(row, "DriverVersion"),
            ReadNullableString(row, "PNPDeviceID"),
            memory,
            IsGpuName(name));
    }

    private static string ReadString(JsonElement row, string property) =>
        row.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static string? ReadNullableString(JsonElement row, string property)
    {
        string value = ReadString(row, property);
        return value.Length == 0 ? null : value;
    }

    private static bool IsGpuName(string name) =>
        !name.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("Remote Display", StringComparison.OrdinalIgnoreCase);

    private static string FormatAdapter(HardwareAdapterInfo adapter)
    {
        string memory = adapter.DedicatedMemoryBytes is > 0
            ? $"{adapter.DedicatedMemoryBytes.Value / 1024d / 1024d / 1024d:0.#} GB"
            : "VRAM không rõ";
        return $"{adapter.Name} ({memory})";
    }
}
