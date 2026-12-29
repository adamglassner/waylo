using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using RingHawk.Models;

namespace RingHawk.Services;

/// <summary>
/// Headless checks run by CI: <c>RingHawk.exe --self-test result.txt</c>.
/// Opens every page in both themes and checks the navigation. Exit code = number of failures.
/// </summary>
public static class SelfTest
{
    public static string? OutputFile { get; set; }
    public static bool IsRunning => OutputFile != null;

    private static readonly StringBuilder Report = new();
    private static int _failed;

    /// <summary>Called by App's unhandled-exception handler while the self-test runs.</summary>
    public static void RecordUnhandled(Exception ex)
    {
        _failed++;
        Report.AppendLine($"FAIL  Unhandled exception — {ex}");
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (!ok) _failed++;
        Report.AppendLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  — " + detail : "")}");
    }

    private static async Task Step(string name, Action action)
    {
        try
        {
            action();
            // Let layout, data binding and rendering run so XAML errors surface here.
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Application.Current.MainWindow?.UpdateLayout();
            Check(name, true);
        }
        catch (Exception ex)
        {
            Check(name, false, ex.ToString());
        }
    }

    public static async Task<int> RunAsync(MainWindow window)
    {
        Report.AppendLine($"RingHawk {App.VersionText} self-test {DateTime.Now:u}");

        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            await Step($"[{theme}] Apply theme", () => App.ApplyTheme(theme));
            foreach (var module in ModuleCatalog.Sidebar)
            {
                await Step($"[{theme}] Page: {module.Title}", () => window.GoTo(module.Key));
                Check($"[{theme}] {module.Title} is selected in the sidebar",
                    module.IsSelected && ModuleCatalog.Sidebar.Count(m => m.IsSelected) == 1);
            }
            await Step($"[{theme}] Page: Settings", () => window.ShowSettings());
            Check($"[{theme}] Settings clears the sidebar selection", ModuleCatalog.Sidebar.All(m => !m.IsSelected));
            await Step($"[{theme}] Toast", () => window.ShowToast("Self-test toast"));
        }

        Check("Nothing in the sidebar is marked coming soon", ModuleCatalog.Sidebar.All(m => !m.IsComingSoon));
        Check("Chats, Calls, Contacts, Meetings and Voicemail are in the sidebar, in that order",
            ModuleCatalog.Sidebar.Select(m => m.Key).SequenceEqual(new[] { "chats", "calls", "contacts", "meetings", "voicemail" }));
        Check("The sign-in page shows while signed out", window.SignInVisible);
        Check("Sounds are built in", new[] { Sounds.Ringtone, Sounds.Outgoing, Sounds.Message, Sounds.EndCall }
            .All(n => typeof(SelfTest).Assembly.GetManifestResourceStream($"RingHawk.Sounds.{n}.wav") != null));
        Check("The calling page is built in", typeof(SelfTest).Assembly.GetManifestResourceNames().Contains("RingHawk.Web.call.js")
            && typeof(SelfTest).Assembly.GetManifestResourceNames().Contains("RingHawk.Web.call.html"));
        await Step("Calling page files are written out", () =>
        {
            string folder = Views.CallWindow.WebFolder();
            if (!File.Exists(Path.Combine(folder, "call.html")) || !File.Exists(Path.Combine(folder, "player.html"))) throw new FileNotFoundException("call.html or player.html");
        });
        await Step("Dialogs build", () =>
        {
            var d = new Views.Dialog("Self-test") { Body = Views.Dialog.Message("Hello") };
            d.AddButton("OK", isDefault: true, result: true);
            d.Measure(new Size(600, 400));
        });
        await Step("Picture resize", () =>
        {
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(4, 2, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, new byte[4 * 2 * 4], 16);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            enc.Save(ms);
            if (Views.SettingsView.SquarePng(ms.ToArray(), 16).Length == 0) throw new InvalidOperationException("empty");
        });
        foreach (var t in new[] { AppTheme.Light, AppTheme.Dark })
        {
            App.ApplyTheme(t);
            await Step($"[{t}] Search page", () => window.ShowSearchForTest("hawk"));
            await Step($"[{t}] Sign-in page", () => window.ShowSignInForTest());
        }
        Check("Section keys are unique",
            ModuleCatalog.Sidebar.Select(m => m.Key).Distinct().Count() == ModuleCatalog.Sidebar.Count);
        Check("Version is set", App.VersionText != "0.0.0", App.VersionText);

        await Step("Unknown page falls back to Chats", () => window.GoTo("no-such-page"));
        Check("Chats selected after unknown page", ModuleCatalog.Home.IsSelected);

        Report.AppendLine(_failed == 0 ? "ALL PASSED" : $"{_failed} FAILED");
        try { File.WriteAllText(OutputFile!, Report.ToString()); } catch { /* ignore */ }
        return _failed;
    }
}
