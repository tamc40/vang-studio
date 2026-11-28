using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GPUVoiceWpf;

public sealed class SegmentCache
{
    private readonly string _directory;

    public SegmentCache(string applicationRoot)
    {
        _directory = Path.Combine(applicationRoot, "data", "cache", "segments");
    }

    public static string BuildKey(params string[] values)
    {
        byte[] data = Encoding.UTF8.GetBytes(string.Join('\u001f', values));
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    public bool TryRestore(string key, string destination)
    {
        string source = GetPath(key);
        if (!File.Exists(source)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
        return true;
    }

    public void Store(string key, string source)
    {
        Directory.CreateDirectory(_directory);
        string destination = GetPath(key);
        if (File.Exists(destination)) return;
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.Copy(source, temp, overwrite: false);
        try { File.Move(temp, destination, overwrite: false); }
        catch (IOException) { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Remove(string key)
    {
        string path = GetPath(key);
        if (File.Exists(path)) File.Delete(path);
    }

    public static string HashFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        using SHA256 sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private string GetPath(string key) => Path.Combine(_directory, key + ".wav");
}
