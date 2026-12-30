using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Plays voice and video messages (WebM from the voicemail recorder plays everywhere WebView2 does).</summary>
public sealed class MediaPlayerWindow : Window
{
    private readonly WebView2 _web = new();
    private readonly string _file;

    private MediaPlayerWindow(string title, string file, bool audio)
    {
        _file = file;
        Title = title;
        Width = audio ? 560 : 860;
        Height = audio ? 220 : 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Owner = MainWindow.Instance is { IsVisible: true } w ? w : null;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0F, 0x1B, 0x2D));
        _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x0F, 0x1B, 0x2D);
        Content = _web;
        SourceInitialized += (_, _) => SystemTheme.ApplyTitleBar(this, true);
        Loaded += async (_, _) =>
        {
            try
            {
                await _web.EnsureCoreWebView2Async(await CallWindow.EnvironmentAsync());
                _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                _web.CoreWebView2.SetVirtualHostNameToFolderMapping(CallWindow.Host, CallWindow.WebFolder(), CoreWebView2HostResourceAccessKind.DenyCors);
                string rel = "media/" + Path.GetFileName(file);
                _web.CoreWebView2.Navigate($"https://{CallWindow.Host}/player.html?src={Uri.EscapeDataString(rel)}&title={Uri.EscapeDataString(title)}&audio={(audio ? 1 : 0)}");
            }
            catch (WebView2RuntimeNotFoundException)
            {
                Dialog.Show("Can't play this here", "Playing messages needs the Microsoft Edge WebView2 Runtime. Right-click the message in the chat to save it instead.");
                Close();
            }
        };
        Closed += (_, _) =>
        {
            try { _web.Dispose(); } catch { /* ignore */ }
            try { File.Delete(_file); } catch { /* still in use */ }
        };
    }

    public static async Task PlayAsync(FileRef file, string title)
    {
        await Ui.Try(async () =>
        {
            var bytes = await Files.GetAsync(file);
            string dir = Path.Combine(CallWindow.WebFolder(), "media");
            Directory.CreateDirectory(dir);
            string ext = file.Mime.Contains("mp4") ? ".mp4" : file.Mime.Contains("mpeg") ? ".mp3" : file.Mime.Contains("wav") ? ".wav" : file.Mime.Contains("ogg") ? ".ogg" : ".webm";
            string path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ext);
            await File.WriteAllBytesAsync(path, bytes);
            new MediaPlayerWindow(title, path, !(file.Video || file.Mime.StartsWith("video/"))).Show();
        });
    }
}
