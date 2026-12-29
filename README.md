# RingHawk

<img src="assets/ringhawk-256.png" alt="RingHawk icon" width="96" align="right">

**Video calls, voice calls and chat with your family and friends, in the spirit of Skype.**

By Bytehawk Studio. Windows first.

RingHawk connects to a **[RingHawk Server](server/README.md)** that you or your family run (on a PC, a Raspberry Pi,
a NAS or in Docker). Messages, photos, files, voicemail and group names are **end-to-end encrypted**: the server
can't read them. Calls go straight between devices, encrypted by WebRTC.

| Section | What it does |
|---|---|
| **Chats** | One-on-one and group chats with photos (paste or drag them in), files, emoji, replies, reactions, editing, deleting for everyone, typing indicators, read receipts and safety numbers to verify encryption |
| **Calls** | Voice and video calls, group calls up to 8 people, screen sharing, switching to video mid-call, mute, hold, raise hand, reactions, in-call chat, and your call history with call back |
| **Contacts** | Contact requests, available / away / busy / offline status with status messages, favorites, search, block |
| **Meetings** | Meet now or schedule a group video call, codes to join, reminders 5 minutes before |
| **Voicemail** | When a one-on-one call isn't answered, the caller can leave a voice or video message; play, call back, save, delete. Written versions (transcripts) and your own greeting are coming soon |
| **Settings** | Your name, picture, password and devices; privacy (who can call you, read receipts, being findable, blocked people); notifications and sounds, Do Not Disturb; camera and microphone test; light, dark or match Windows |

RingHawk keeps running by the clock when you close the window, so calls and messages still come in (right-click
its icon to quit). Calls use the Microsoft Edge WebView2 Runtime, which comes with Windows 11 and most Windows 10 PCs.

## Download

Windows 10/11 (x64). Install it from the **[Bytehawk Studio Launcher](https://github.com/adamglassner/bytehawklauncher)**,
which downloads the newest release, installs it and keeps it up to date. Or get it from the
[latest release](../../releases/latest):

- **`RingHawk-<version>-Setup.exe`**: installer with Start Menu shortcut, optional desktop shortcut and an
  uninstaller. Installs just for you by default (no administrator prompt).
- **`RingHawk-<version>-win-x64.zip`**: portable. Unzip anywhere and run `RingHawk.exe`.

Neither needs .NET installed. Settings and the saved sign-in are kept in `%AppData%\RingHawk\` (the key that
unlocks your messages is protected by Windows for your Windows account only).

## Releasing a new version

Change `<Version>` in `src/RingHawk.Desktop/RingHawk.Desktop.csproj` (for example to `0.1.1`), add a
[CHANGELOG](CHANGELOG.md) entry and push to `main`. GitHub Actions ([build-release.yml](.github/workflows/build-release.yml))
then, on a Windows machine:

1. builds the single-file exe, the portable zip and the installer,
2. runs the self-test (`RingHawk.exe --self-test result.txt`): every page in light and dark and navigation, then,
   against a RingHawk Server started for the run, signs up, accepts a contact request, sends and reads encrypted
   messages, a photo and a voicemail, schedules a meeting, answers a call in the call window, and signs out,
3. silently installs the Setup .exe to a custom folder (the way the launcher does), starts it, and uninstalls it,
4. takes light/dark screenshots (attached to the run as artifacts),
5. publishes GitHub Release `v<version>` with the Setup .exe and the zip.

Installed copies pick up the new version through the Bytehawk Studio Launcher. Pushes that don't change the
version, and pull requests, run steps 1 to 4 only.

## Building it yourself

Requirements: Windows 10/11, the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), and
[Inno Setup 6](https://jrsoftware.org/isinfo.php) for the installer (`winget install JRSoftware.InnoSetup`).

- Run from source: double-click `run.bat`, run `dotnet run --project src\RingHawk.Desktop`, or open `RingHawk.sln`
  in Visual Studio 2022 and press F5.
- Build everything: `.\build.ps1` makes `dist\RingHawk.exe`, `dist\RingHawk-<version>-win-x64.zip` and
  `dist\RingHawk-<version>-Setup.exe`. Use `-SkipInstaller` to skip Inno Setup.

Command-line options: `--page <section>` opens a page at startup (for example `--page calls` or `--page settings`),
and `--self-test <file>` runs the checks above and exits with the number of failures.

## Project layout

```
src/RingHawk.Desktop/
  App.xaml(.cs)          startup, light/dark theme, Do Not Disturb, quit
  MainWindow.xaml(.cs)   Hawkline sidebar with counts, top bar (search, status, new call, notifications), pages
  Views/                 SignInView, ChatsView (+ ConversationPane), CallsView, ContactsView, MeetingsView,
                         VoicemailView, SettingsView, SearchView, CallWindow (WebView2), IncomingCallWindow,
                         MediaPlayerWindow, Dialog, PeoplePicker
  Services/              RingClient (the signed-in account and live events), CallManager, Notifier (tray icon,
                         notifications), Sounds, Files, Ui helpers, settings, self-test
  Web/                   the calling engine (call.html/js/css, WebRTC) and the message player
  Assets/                app icon and RingHawk's sounds (tools/sounds makes them)
  Themes/                Light.xaml, Dark.xaml (colors), Controls.xaml (styles)
server/                  RingHawk Server, RingHawk.Core (protocol and encryption, shared with the app), tests
installer/RingHawk.iss   Inno Setup script (+ wizard images)
build.ps1                exe + portable zip + installer
tools/call-test/         runs the calling engine in Chrome with fake cameras to test calls (Playwright)
```

## Design

RingHawk uses Bytehawk Studio's **Hawkline** style (the navy left sidebar from Guardrail EHS and WillowWallet) with
RingHawk blue (`#1A6FD1`). Chats and the call window follow the RingHawk mockup's chat, video call and voice call
screens.

The logo is a white phone handset with two ring waves on a blue tile. (RingHawk was called Waylo in 0.1.0.)

## License

MIT. © 2026 Bytehawk Studio.
