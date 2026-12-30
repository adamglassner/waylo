using System.Windows;
using System.Windows.Controls;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Voicemail: voice and video messages people left when you didn't pick up.</summary>
public sealed class VoicemailView : RingPage
{
    private static RingClient C => RingClient.Current;
    private readonly StackPanel _body = new();

    public VoicemailView()
    {
        var page = new StackPanel { Margin = new Thickness(32, 26, 32, 30), MaxWidth = 980 };
        page.Children.Add(Ui.PageHeader("Voicemail", "Messages people leave when you miss a call. They're end-to-end encrypted like everything else."));
        page.Children.Add(_body);

        var soon = new DockPanel();
        var icon = Ui.Icon("\uE946", 16, "Brush.TextMuted");
        icon.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(icon, Dock.Left);
        soon.Children.Add(icon);
        var pill = Ui.Pill("Coming soon", "Brush.SurfaceAlt", "Brush.TextMuted");
        DockPanel.SetDock(pill, Dock.Right);
        soon.Children.Add(pill);
        soon.Children.Add(Ui.Muted("Written versions of messages (transcripts) and your own recorded greeting.", 12.5, wrap: true));
        var soonCard = Ui.Card(soon, 14);
        soonCard.Margin = new Thickness(0, 22, 0, 0);
        page.Children.Add(soonCard);
        Content = Ui.Scroll(page);
    }

    protected override void Attach()
    {
        Listen(() => C.VoicemailChanged += Reload, () => C.VoicemailChanged -= Reload);
        Reload();
    }

    private void Reload() => _ = LoadAsync();

    private async Task LoadAsync()
    {
        if (C.Api == null) return;
        List<VoicemailEntry> list;
        try { list = (await C.Api.VoicemailAsync()).Voicemail; }
        catch (SyncApiException e) { Toaster.Show(e.Message); return; }
        _body.Children.Clear();
        C.UnheardVoicemail = list.Count(v => !v.Heard);
        MainWindow.Instance?.UpdateBadges();
        if (list.Count == 0)
        {
            _body.Children.Add(Ui.Card(Ui.Empty("\uE720", "No voicemail",
                "When you can't pick up, people can leave you a voice or video message. You'll find them here, and you can call back with a click.")));
            return;
        }
        var newOnes = list.Where(v => !v.Heard).ToList();
        var heard = list.Where(v => v.Heard).ToList();
        if (newOnes.Count > 0) { Section($"New ({newOnes.Count})"); foreach (var v in newOnes) _body.Children.Add(await RowAsync(v)); }
        if (heard.Count > 0) { Section("Played"); foreach (var v in heard) _body.Children.Add(await RowAsync(v)); }
    }

    private void Section(string text)
    {
        var s = Ui.Section(text);
        s.Margin = new Thickness(4, _body.Children.Count == 0 ? 0 : 20, 0, 8);
        _body.Children.Add(s);
    }

    private async Task<FrameworkElement> RowAsync(VoicemailEntry v)
    {
        var env = v.Message;
        var conv = C.Conversations.TryGetValue(env.ConversationId, out var c) ? c : await C.RefreshConversationAsync(env.ConversationId);
        FileRef? file = null;
        if (conv != null && C.Keys != null)
            try { file = (await C.Keys.OpenAsync(conv, env))?.File; }
            catch (Exception e) when (e is SyncApiException or System.Security.Cryptography.CryptographicException) { file = null; }

        string who = C.DisplayName(env.Sender);
        var dock = new DockPanel();
        var av = Ui.Avatar(env.Sender, who, 42, C.Person(env.Sender)?.Presence);
        av.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(av, Dock.Left);
        dock.Children.Add(av);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (file != null)
            actions.Children.Add(Ui.Button("Play", async (_, _) =>
            {
                await MediaPlayerWindow.PlayAsync(file, $"{(file.Video ? "Video" : "Voice")} message from {who}");
                if (!v.Heard) { await Ui.Try(() => C.Api!.MarkVoicemailHeardAsync(env.Id)); Reload(); }
            }, "PrimaryButton", "\uE768"));
        if (conv != null)
        {
            var back = Ui.IconButton("\uE717", "Call back", (_, _) => _ = Ui.Try(() => CallManager.StartAsync(conv, false)));
            back.Margin = new Thickness(6, 0, 0, 0);
            actions.Children.Add(back);
        }
        var more = Ui.IconButton("\uE712", "More", (s, ev) =>
        {
            var items = new List<(string, Action?)>();
            if (conv != null) items.Add(("Video call back", () => _ = Ui.Try(() => CallManager.StartAsync(conv, true))));
            if (conv != null) items.Add(("Open chat", () => MainWindow.Instance?.OpenChat(conv.Id)));
            if (file != null) items.Add(("Save as…", () => _ = Files.SaveAsAsync(file)));
            items.Add((v.Heard ? "Mark as new" : "Mark as played", () => _ = Ui.Try(async () => { await C.Api!.MarkVoicemailHeardAsync(env.Id, !v.Heard); Reload(); })));
            items.Add(("-", null));
            items.Add(("Delete…", () => _ = DeleteAsync(env)));
            Ui.ShowMenu((FrameworkElement)s, Ui.Menu([.. items]));
        });
        more.Margin = new Thickness(6, 0, 0, 0);
        actions.Children.Add(more);
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(Ui.Text(who, 14, v.Heard ? FontWeights.SemiBold : FontWeights.Bold));
        if (!v.Heard) { var p = Ui.Pill("New"); p.Margin = new Thickness(8, 0, 0, 0); title.Children.Add(p); }
        names.Children.Add(title);
        string len = file?.DurationSeconds is int s ? $"{s / 60}:{s % 60:00}" : "";
        string kind = file?.Video == true ? "Video message" : "Voice message";
        names.Children.Add(Ui.Muted($"{kind}{(len.Length > 0 ? " · " + len : "")} · {Ui.When(env.SentAt)} at {Ui.Time(env.SentAt)}", 12.5));
        dock.Children.Add(names);

        var card = Ui.Card(dock, 14);
        card.Margin = new Thickness(0, 0, 0, 8);
        return card;
    }

    private async Task DeleteAsync(MessageEnvelope env)
    {
        if (!Dialog.Ask("Delete this message?", "It's deleted for good.", "Delete", danger: true)) return;
        if (await Ui.Try(() => C.Api!.DeleteVoicemailAsync(env.Id), "Deleted.")) Reload();
    }
}
