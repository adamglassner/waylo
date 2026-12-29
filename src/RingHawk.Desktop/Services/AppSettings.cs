using System.IO;
using System.Text.Json;

namespace RingHawk.Services;

public static class AppTheme
{
    public const string System = "System";
    public const string Light = "Light";
    public const string Dark = "Dark";
}

/// <summary>Per-user preferences saved to %AppData%\RingHawk\settings.json.</summary>
public sealed class AppSettings
{
    public string Theme { get; set; } = AppTheme.System;

    // Notifications and sounds
    public bool DoNotDisturb { get; set; }
    public bool MessageSounds { get; set; } = true;
    public bool CallSounds { get; set; } = true;
    public bool DesktopNotifications { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool StartMinimizedHint { get; set; } = true;

    // Calls
    public string? Camera { get; set; }
    public string? Microphone { get; set; }
    public string? Speaker { get; set; }
    public bool NoiseSuppression { get; set; } = true;
    public bool StartMuted { get; set; }
    public bool StartCameraOff { get; set; }

    /// <summary>Missed calls before this were looked at on the Calls page (for the sidebar count).</summary>
    public DateTime MissedCallsSeen { get; set; }

    /// <summary>The server address typed last time, filled in on the sign-in page.</summary>
    public string LastServer { get; set; } = "";
    public string LastUsername { get; set; } = "";

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RingHawk", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // Corrupt or unreadable settings fall back to defaults.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Settings are a convenience; never crash over them.
        }
    }
}
