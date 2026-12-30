using System.IO;
using RingHawk.Core;

namespace RingHawk.Services;

/// <summary>Shared photos and files: downloading and unlocking them, a small in-memory cache, opening and saving.</summary>
public static class Files
{
    private static readonly Dictionary<string, byte[]> Cache = [];
    private static long _cached;
    private const long CacheLimit = 120L * 1024 * 1024;

    public static void Remember(FileRef file, byte[] bytes)
    {
        if (bytes.Length > 25 * 1024 * 1024 || Cache.ContainsKey(file.BlobId)) return;
        if (_cached + bytes.Length > CacheLimit) { Cache.Clear(); _cached = 0; }
        Cache[file.BlobId] = bytes;
        _cached += bytes.Length;
    }

    public static async Task<byte[]> GetAsync(FileRef file)
    {
        if (Cache.TryGetValue(file.BlobId, out var b)) return b;
        var bytes = await RingClient.Current.Keys!.DownloadFileAsync(file);
        Remember(file, bytes);
        return bytes;
    }

    /// <summary>A file name that's safe to write on Windows.</summary>
    public static string SafeName(string name)
    {
        foreach (char ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
        name = name.Trim().TrimEnd('.');
        return name.Length == 0 ? "file" : name.Length > 120 ? name[..120] : name;
    }

    /// <summary>Opens the file in its usual app (from a private temp folder, deleted when RingHawk next starts).</summary>
    public static async Task OpenAsync(FileRef file)
    {
        string name = SafeName(file.Name);
        string ext = Path.GetExtension(name).ToLowerInvariant();
        if (Dangerous.Contains(ext))
        {
            if (!Views.Dialog.Ask("Open this file?", $"{name} is a program or script. Only open it if you trust the person who sent it. Save it instead?", "Save it"))
                return;
            await SaveAsAsync(file);
            return;
        }
        await Ui.Try(async () =>
        {
            var bytes = await GetAsync(file);
            string dir = Path.Combine(TempRoot, Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name);
            await File.WriteAllBytesAsync(path, bytes);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        });
    }

    public static async Task SaveAsAsync(FileRef file)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = SafeName(file.Name), Title = "Save file" };
        if (dlg.ShowDialog() != true) return;
        await Ui.Try(async () => await File.WriteAllBytesAsync(dlg.FileName, await GetAsync(file)), "Saved.");
    }

    public static string TempRoot => Path.Combine(Path.GetTempPath(), "RingHawk");

    public static void CleanTemp()
    {
        try { if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, true); } catch { /* files still open */ }
    }

    private static readonly HashSet<string> Dangerous = [".exe", ".msi", ".bat", ".cmd", ".com", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".scr", ".lnk", ".reg", ".hta", ".cpl", ".msc", ".jar", ".pif"];

    public static string MimeFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".pdf" => "application/pdf",
        ".txt" => "text/plain",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".wav" => "audio/wav",
        ".ogg" => "audio/ogg",
        ".webm" => "video/webm",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".zip" => "application/zip",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _ => "application/octet-stream",
    };
}
