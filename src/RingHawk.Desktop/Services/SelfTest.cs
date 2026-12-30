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
    /// <summary>With a RingHawk Server and two invite codes, the self-test also signs in and chats, calls and so on for real.</summary>
    public static string? Server { get; set; }
    public static string[] Invites { get; set; } = [];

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

        if (Server != null && Invites.Length >= 2)
        {
            try { await SignedInAsync(window); }
            catch (Exception ex) { Check("Signed-in checks finished", false, ex.ToString()); }
        }

        Report.AppendLine(_failed == 0 ? "ALL PASSED" : $"{_failed} FAILED");
        try { File.WriteAllText(OutputFile!, Report.ToString()); } catch { /* ignore */ }
        return _failed;
    }

    // ----- Signed in, against a real RingHawk Server -----

    private static async Task<bool> WaitUntil(string name, Func<bool> ok, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (ok()) { Check(name, true); return true; }
            await Task.Delay(200);
        }
        Check(name, false, "timed out");
        return false;
    }

    /// <summary>True when some text on screen in the window contains <paramref name="text"/>.</summary>
    private static bool Shows(DependencyObject root, string text)
    {
        if (root is TextBlock tb && tb.Text.Contains(text)) return true;
        if (root is TextBox box && box.Text.Contains(text)) return true;
        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
            if (Shows(System.Windows.Media.VisualTreeHelper.GetChild(root, i), text)) return true;
        return false;
    }

    private static async Task SignedInAsync(MainWindow window)
    {
        Report.AppendLine("--- Signed in, against " + Server);
        var c = RingClient.Current;
        string stamp = DateTime.UtcNow.ToString("HHmmss");
        string a = "rhtest-a" + stamp, b = "rhtest-b" + stamp, pw = "self-test-password-1";

        string recovery = await c.RegisterAsync(Server!, a, "Test Ann", pw, Invites[0]);
        Check("Account created, with a recovery key", c.IsSignedIn && recovery.Length > 10);
        await WaitUntil("Live connection", () => c.IsConnected);
        await WaitUntil("Sign-in page hidden", () => !window.SignInVisible, 5);

        // A second person, using the same library the app does
        using var bApi = new Core.SyncApiClient(Server!);
        var (bSigned, _) = await Core.SyncAccount.RegisterAsync(bApi, b, pw, Invites[1], new Core.DeviceInfo("SELFTEST-B", "Windows", App.VersionText), displayName: "Test Ben");
        var bKeys = new Core.KeyRing(bSigned, bApi);
        await using var bLive = Core.LiveClient.For(bApi);
        bLive.Start();

        await bApi.AddContactAsync(a);
        await WaitUntil("Contact request arrives live", () => c.PendingRequests == 1);
        await Step("Contacts page with a request", () => window.GoTo("contacts"));
        await WaitUntil("Contacts page shows the request", () => Shows(window, "Test Ben"), 5);
        await c.Api!.AcceptContactAsync(b);
        await c.RefreshContactsAsync();
        Check("Contact accepted", c.Contacts.Any(x => x.User.Username == b && x.State == Core.ContactState.Accepted));

        // Ben starts a chat and says hello
        var bConv = await bKeys.CreateAsync(Core.ConversationKind.Direct, [await bApi.UserAsync(a)]);
        await bKeys.SendTextAsync(bConv, "Hello from Ben 👋");
        await WaitUntil("Message arrives live", () => c.Conversations.TryGetValue(bConv.Id, out var cv) && cv.LastSeq > 0);
        await Step("Open the chat", () => window.OpenChat(bConv.Id));
        await WaitUntil("Chat shows Ben's message (decrypted)", () => Shows(window, "Hello from Ben"), 10);

        // Ann replies; Ben can read it
        var aConv = c.Conversations[bConv.Id];
        await c.Keys!.SendTextAsync(aConv, "Hi Ben, it's Ann");
        var bMsgs = (await bApi.MessagesAsync(bConv.Id)).Messages;
        var texts = new List<string>();
        foreach (var m in bMsgs) texts.Add((await bKeys.OpenAsync(await bApi.ConversationAsync(bConv.Id), m))?.Text ?? "");
        Check("Ben reads Ann's reply", texts.Contains("Hi Ben, it's Ann"));
        await WaitUntil("Chat shows Ann's own message", () => Shows(window, "Hi Ben, it's Ann"), 10);

        // A photo
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, Enumerable.Repeat((byte)200, 8 * 8 * 4).ToArray(), 32);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var ms = new MemoryStream())
        {
            enc.Save(ms);
            await bKeys.SendFileAsync(bConv, "dot.png", "image/png", ms.ToArray(), Core.BodyType.Image);
        }
        await Task.Delay(1500);
        Check("Photo message arrives", (await c.Api.MessagesAsync(bConv.Id)).Messages.Count >= 3);

        // Voicemail from Ben
        await bKeys.SendFileAsync(bConv, "Voice message.webm", "audio/webm", new byte[2048], Core.BodyType.Voicemail, Core.MessageKind.Voicemail, 4);
        await Step("Voicemail page", () => window.GoTo("voicemail"));
        await WaitUntil("Voicemail page lists Ben's message", () => Shows(window, "Voice message"), 10);

        // A meeting
        var meetingConv = await c.GroupAsync([c.Person(b)!], "Self-test meeting", Core.ConversationKind.Meeting);
        await c.Api.CreateMeetingAsync(new Core.CreateMeetingRequest(meetingConv.Id, DateTime.UtcNow.AddHours(2), 30));
        await Step("Meetings page", () => window.GoTo("meetings"));
        await WaitUntil("Meetings page lists the meeting", () => Shows(window, "Self-test meeting"), 10);

        // Every page while signed in, both themes
        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            App.ApplyTheme(theme);
            foreach (var module in ModuleCatalog.Sidebar) await Step($"[{theme}] Signed in: {module.Title}", () => window.GoTo(module.Key));
            await Step($"[{theme}] Signed in: Settings", () => window.ShowSettings());
            await Step($"[{theme}] Signed in: Search", () => window.ShowSearchForTest("Ben"));
        }
        await WaitUntil("Search finds Ben", () => Shows(window, "Test Ben"), 10);

        // Ben calls Ann; Ann answers in the call window (WebView2 + the calling page)
        string? ringing = null;
        void OnRing(Core.CallInfo call) => ringing = call.Id;
        c.CallRinging += OnRing;
        var started = await bApi.StartCallAsync(new Core.StartCallRequest(bConv.Id, false, null));
        await WaitUntil("Incoming call rings", () => ringing == started.Call.Id, 10);
        c.CallRinging -= OnRing;
        int pagesBefore = CallManager.PagesReady;
        await CallManager.JoinAsync(started.Call.Id, false);
        await WaitUntil("Call window opens", () => CallManager.InAnyCall, 5);
        await WaitUntil("Calling page loads in WebView2", () => CallManager.PagesReady > pagesBefore, 60);
        await bApi.LeaveCallAsync(started.Call.Id);
        await WaitUntil("Call ends when the other person hangs up", () => !CallManager.InAnyCall, 15);
        var log = await c.Api.CallLogAsync();
        Check("Call is in the history", log.Calls.Any(x => x.Id == started.Call.Id && x.AnsweredAt != null));
        await Step("Calls page after a call", () => window.GoTo("calls"));
        await WaitUntil("Calls page lists the call", () => Shows(window, "Test Ben"), 10);

        // Sign out
        await c.SignOutAsync();
        await WaitUntil("Signing out shows the sign-in page", () => window.SignInVisible, 5);
        Check("Saved session removed", SavedSession.Load() == null);
    }
}
