using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>
/// The window a call (or the voicemail recorder, or the camera and microphone test) runs in. The calling engine is a
/// web page (Web/call.html) in WebView2, which gives RingHawk WebRTC: echo cancellation, video, screen sharing.
/// Messages go both ways as JSON (see the top of call.js).
/// </summary>
public sealed class CallWindow : Window
{
    public const string Host = "call.ringhawk.local";
    private readonly WebView2 _web = new();
    private readonly List<string> _pending = [];
    private bool _ready;

    /// <summary>A message from the page: its "type" and the whole message.</summary>
    public event Action<string, JsonObject>? PageMessage;

    public CallWindow(string title, double width = 1040, double height = 700)
    {
        Title = title;
        Width = width;
        Height = height;
        MinWidth = 420;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0F, 0x1B, 0x2D));
        try { Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/ringhawk.ico")); } catch { /* ignore */ }
        _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x0F, 0x1B, 0x2D);
        Content = _web;
        SourceInitialized += (_, _) => SystemTheme.ApplyTitleBar(this, true);
        Loaded += async (_, _) => await StartAsync();
    }

    private static CoreWebView2Environment? _env;

    /// <summary>One WebView2 profile for RingHawk (in %LocalAppData%\RingHawk\WebView2), with sound allowed to start on its own.</summary>
    public static async Task<CoreWebView2Environment> EnvironmentAsync()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RingHawk");
        return _env ??= await CoreWebView2Environment.CreateAsync(null, Path.Combine(root, "WebView2"),
            new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
    }

    private async Task StartAsync()
    {
        try
        {
            await _web.EnsureCoreWebView2Async(await EnvironmentAsync());
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.SetVirtualHostNameToFolderMapping(Host, WebFolder(), CoreWebView2HostResourceAccessKind.DenyCors);
            core.PermissionRequested += (_, e) =>
            {
                // Only our own page, and only what a call needs
                if (new Uri(e.Uri).Host == Host && e.PermissionKind is CoreWebView2PermissionKind.Camera or CoreWebView2PermissionKind.Microphone)
                    e.State = CoreWebView2PermissionState.Allow;
                else e.State = CoreWebView2PermissionState.Deny;
            };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
            core.WebMessageReceived += OnWebMessage;
            core.Navigate($"https://{Host}/call.html");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Dialog.Show("Calls need Microsoft Edge WebView2",
                "RingHawk uses the Microsoft Edge WebView2 Runtime for calls. It comes with Windows 11; on Windows 10 you can get it free from Microsoft (search for \"WebView2 Runtime\"). Install it and try the call again.");
            Close();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Dialog.Show("Couldn't start the call", e.Message);
            Close();
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonObject? msg;
        try { msg = JsonNode.Parse(e.WebMessageAsJson) as JsonObject; } catch (JsonException) { return; }
        if (msg?["type"]?.GetValue<string>() is not string type) return;
        if (type == "ready")
        {
            _ready = true;
            foreach (var p in _pending) _web.CoreWebView2.PostWebMessageAsJson(p);
            _pending.Clear();
        }
        if (type == "log") { System.Diagnostics.Debug.WriteLine("[call] " + msg["text"]); return; }
        PageMessage?.Invoke(type, msg);
    }

    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    /// <summary>Sends a message to the page (queued until the page says it's ready).</summary>
    public void Post(object message)
    {
        string json = message is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(message, Camel);
        if (_ready && _web.CoreWebView2 != null) _web.CoreWebView2.PostWebMessageAsJson(json);
        else _pending.Add(json);
    }

    /// <summary>Resets the page (for example to switch from a call to the voicemail recorder): the next "ready" re-inits.</summary>
    public void Reload()
    {
        _ready = false;
        _web.CoreWebView2?.Reload();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        try { _web.Dispose(); } catch { /* ignore */ }
    }

    // ----- The page's files -----

    private static string? _webFolder;

    /// <summary>Writes the embedded call page (Web/*) to %LocalAppData%\RingHawk\Web\{version} once per version.</summary>
    public static string WebFolder()
    {
        if (_webFolder != null) return _webFolder;
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RingHawk", "Web", App.VersionText);
        Directory.CreateDirectory(folder);
        var asm = Assembly.GetExecutingAssembly();
        foreach (string res in asm.GetManifestResourceNames().Where(n => n.StartsWith("RingHawk.Web.", StringComparison.Ordinal)))
        {
            string file = Path.Combine(folder, res["RingHawk.Web.".Length..]);
            using var s = asm.GetManifestResourceStream(res)!;
            using var f = File.Create(file);
            s.CopyTo(f);
        }
        return _webFolder = folder;
    }
}
