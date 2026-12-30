using System.IO;
using System.Windows.Media;

namespace RingHawk.Services;

/// <summary>
/// RingHawk's own sounds (made for it: tools/sounds). Each plays on its own player so a message sound doesn't cut
/// off a ringing call. The ringtone and outgoing-call tone loop until stopped.
/// </summary>
public static class Sounds
{
    public const string Ringtone = "ringhawk-ringtone", Outgoing = "ringhawk-outgoing-call", Message = "ringhawk-new-message", EndCall = "ringhawk-end-call";

    private static readonly Dictionary<string, MediaPlayer> Players = [];
    private static readonly HashSet<string> Looping = [];
    private static string? _folder;

    /// <summary>Writes the embedded sounds to %LocalAppData%\RingHawk\Sounds\{version} (MediaPlayer plays files).</summary>
    private static string Folder()
    {
        if (_folder != null) return _folder;
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RingHawk", "Sounds", App.VersionText);
        Directory.CreateDirectory(dir);
        var asm = typeof(Sounds).Assembly;
        foreach (string name in new[] { Ringtone, Outgoing, Message, EndCall })
        {
            string path = Path.Combine(dir, name + ".wav");
            if (File.Exists(path)) continue;
            using var s = asm.GetManifestResourceStream($"RingHawk.Sounds.{name}.wav");
            if (s == null) continue;
            using var f = File.Create(path);
            s.CopyTo(f);
        }
        return _folder = dir;
    }

    public static void Play(string name, bool loop = false, double volume = 0.8)
    {
        if (SelfTest.IsRunning) return;
        try
        {
            if (!Players.TryGetValue(name, out var p))
            {
                p = new MediaPlayer();
                p.MediaEnded += (_, _) =>
                {
                    if (Looping.Contains(name)) { p.Position = TimeSpan.Zero; p.Play(); }
                };
                p.Open(new Uri(Path.Combine(Folder(), name + ".wav")));
                Players[name] = p;
            }
            if (loop) Looping.Add(name); else Looping.Remove(name);
            p.Volume = volume;
            p.Position = TimeSpan.Zero;
            p.Play();
        }
        catch { /* sound is never worth an error */ }
    }

    public static void Stop(string name)
    {
        Looping.Remove(name);
        if (Players.TryGetValue(name, out var p)) try { p.Stop(); } catch { /* ignore */ }
    }

    public static void StopAll()
    {
        foreach (var name in Players.Keys.ToList()) Stop(name);
    }
}
