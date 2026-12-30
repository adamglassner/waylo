using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Contacts: requests, favorites, everyone you've added, and finding new people on your server.</summary>
public sealed class ContactsView : RingPage
{
    private static RingClient C => RingClient.Current;
    private readonly StackPanel _body = new();
    private readonly TextBox _find = Dialog.Input("", 60, "Find people by name or username");
    private readonly StackPanel _results = new();
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(350) };

    public ContactsView()
    {
        var page = new StackPanel { Margin = new Thickness(32, 26, 32, 30), MaxWidth = 980 };
        page.Children.Add(Ui.PageHeader("Contacts", "The people you talk to, and whether they're around."));

        var findCard = new StackPanel();
        findCard.Children.Add(Ui.Text("Add someone", 15, FontWeights.SemiBold));
        var hint = Ui.Muted("Search everyone on your RingHawk Server. They'll get a contact request, and once they accept you can chat and call.", 12.5, wrap: true);
        hint.Margin = new Thickness(0, 4, 0, 12);
        findCard.Children.Add(hint);
        findCard.Children.Add(_find);
        _results.Margin = new Thickness(0, 8, 0, 0);
        findCard.Children.Add(_results);
        var card = Ui.Card(findCard);
        card.Margin = new Thickness(0, 0, 0, 22);
        page.Children.Add(card);

        page.Children.Add(_body);
        Content = Ui.Scroll(page);

        _find.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
        _searchDelay.Tick += async (_, _) => { _searchDelay.Stop(); await SearchPeopleAsync(); };
    }

    protected override void Attach()
    {
        Listen(() => C.ContactsChanged += Fill, () => C.ContactsChanged -= Fill);
        Listen(() => C.PresenceChanged += OnPresence, () => C.PresenceChanged -= OnPresence);
        Fill();
    }

    private void OnPresence(UserCard _) => Fill();

    public override bool Search(string text)
    {
        _find.Text = text;
        return true;
    }

    private void Fill()
    {
        _body.Children.Clear();
        if (!C.IsSignedIn) return;
        var incoming = C.Contacts.Where(c => c.State == ContactState.Incoming).ToList();
        var outgoing = C.Contacts.Where(c => c.State == ContactState.Outgoing).ToList();
        var accepted = C.Contacts.Where(c => c.State == ContactState.Accepted)
            .OrderBy(c => c.User.Presence == Presence.Offline).ThenBy(c => c.User.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();

        if (incoming.Count > 0)
        {
            Section($"Requests ({incoming.Count})");
            foreach (var c in incoming)
                _body.Children.Add(PersonRow(c.User, $"Wants to add you · {Ui.When(c.Since)}",
                    Ui.Button("Decline", async (_, _) => await Ui.Try(async () => { await C.Api!.DeclineContactAsync(c.User.Username); await C.RefreshContactsAsync(); })),
                    Ui.Button("Accept", async (_, _) => await Ui.Try(async () => { await C.Api!.AcceptContactAsync(c.User.Username); await C.RefreshContactsAsync(); },
                        $"{c.User.DisplayName} is now in your contacts."), "PrimaryButton")));
        }

        var favorites = accepted.Where(c => c.Favorite).ToList();
        if (favorites.Count > 0)
        {
            Section("Favorites");
            foreach (var c in favorites) _body.Children.Add(ContactRow(c));
        }

        Section(accepted.Count > 0 ? $"All contacts ({accepted.Count}) · {accepted.Count(c => c.User.Presence != Presence.Offline)} online" : "All contacts");
        if (accepted.Count == 0)
            _body.Children.Add(Ui.Card(Ui.Empty("\uE716", "No contacts yet", "Search for people above to add them. Family and friends need a RingHawk account on the same server.")));
        foreach (var c in accepted.Where(c => !c.Favorite)) _body.Children.Add(ContactRow(c));

        if (outgoing.Count > 0)
        {
            Section("Waiting for them to accept");
            foreach (var c in outgoing)
                _body.Children.Add(PersonRow(c.User, $"Request sent {Ui.When(c.Since)}",
                    Ui.Button("Cancel request", async (_, _) => await Ui.Try(async () => { await C.Api!.RemoveContactAsync(c.User.Username); await C.RefreshContactsAsync(); }))));
        }
        MainWindow.Instance?.UpdateBadges();
    }

    private void Section(string text)
    {
        var s = Ui.Section(text);
        s.Margin = new Thickness(4, _body.Children.Count == 0 ? 0 : 20, 0, 8);
        _body.Children.Add(s);
    }

    private FrameworkElement ContactRow(ContactEntry c)
    {
        var u = c.User;
        string sub = string.IsNullOrEmpty(u.StatusMessage) ? Ui.LastSeen(u) : $"{Ui.LastSeen(u)} · {u.StatusMessage}";
        var more = Ui.IconButton("\uE712", "More", (s, ev) => Ui.ShowMenu((FrameworkElement)s, Ui.Menu(
            (c.Favorite ? "Remove from favorites" : "Add to favorites", () => _ = Ui.Try(async () => { await C.Api!.SetFavoriteAsync(u.Username, !c.Favorite); await C.RefreshContactsAsync(); })),
            ("Remove from contacts…", () => _ = RemoveAsync(u)),
            ($"Block {RingClient.FirstName(u.DisplayName)}…", () => _ = BlockAsync(u)))));
        return PersonRow(u, sub,
            Ui.IconButton("\uE8BD", "Chat", async (_, _) => await Ui.Try(async () => MainWindow.Instance?.OpenChat((await C.DirectChatAsync(u)).Id))),
            Ui.IconButton("\uE717", "Voice call", async (_, _) => await Ui.Try(async () => await CallManager.StartAsync(await C.DirectChatAsync(u), false))),
            Ui.IconButton("\uE714", "Video call", async (_, _) => await Ui.Try(async () => await CallManager.StartAsync(await C.DirectChatAsync(u), true))),
            more);
    }

    private static FrameworkElement PersonRow(UserCard u, string sub, params UIElement[] actions)
    {
        var dock = new DockPanel();
        var av = Ui.Avatar(u.Username, u.DisplayName, 42, u.Presence);
        av.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(av, Dock.Left);
        dock.Children.Add(av);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var a in actions) { if (a is FrameworkElement f) f.Margin = new Thickness(6, 0, 0, 0); right.Children.Add(a); }
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(Ui.Text(u.DisplayName, 14, FontWeights.SemiBold));
        names.Children.Add(Ui.Muted($"{u.Username} · {sub}", 12.5));
        dock.Children.Add(names);
        var card = Ui.Card(dock, 14);
        card.Margin = new Thickness(0, 0, 0, 8);
        return card;
    }

    private async Task SearchPeopleAsync()
    {
        _results.Children.Clear();
        string q = _find.Text.Trim();
        if (q.Length < 2 || C.Api == null) return;
        try
        {
            var found = (await C.Api.SearchUsersAsync(q)).Users.Where(u => u.Username != C.Username).ToList();
            if (q != _find.Text.Trim()) return; // they kept typing
            _results.Children.Clear();
            if (found.Count == 0) { _results.Children.Add(Ui.Muted("No one on this server matches that. Check the spelling, or ask them for their RingHawk username.", 12.5, wrap: true)); return; }
            foreach (var u in found.Take(10))
            {
                var existing = C.Contacts.FirstOrDefault(c => c.User.Username == u.Username);
                UIElement action = existing?.State switch
                {
                    ContactState.Accepted => Ui.Pill("In your contacts"),
                    ContactState.Outgoing => Ui.Pill("Request sent"),
                    ContactState.Incoming => Ui.Button("Accept", async (_, _) => await Ui.Try(async () => { await C.Api!.AcceptContactAsync(u.Username); await C.RefreshContactsAsync(); await SearchPeopleAsync(); }), "PrimaryButton"),
                    ContactState.Blocked => Ui.Pill("Blocked", "Brush.DangerSoft", "Brush.Danger"),
                    _ => Ui.Button("Add", async (_, _) => await Ui.Try(async () =>
                    {
                        var r = await C.Api!.AddContactAsync(u.Username);
                        await C.RefreshContactsAsync();
                        await SearchPeopleAsync();
                    }, $"Sent a contact request to {u.DisplayName}."), "PrimaryButton", "\uE8FA"),
                };
                var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
                var av = Ui.Avatar(u.Username, u.DisplayName, 36, u.Presence);
                av.Margin = new Thickness(0, 0, 12, 0);
                DockPanel.SetDock(av, Dock.Left);
                row.Children.Add(av);
                DockPanel.SetDock(action, Dock.Right);
                row.Children.Add(action);
                var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                names.Children.Add(Ui.Text(u.DisplayName, 13.5, FontWeights.SemiBold));
                names.Children.Add(Ui.Muted(u.Username, 12));
                row.Children.Add(names);
                _results.Children.Add(row);
            }
        }
        catch (SyncApiException e) { _results.Children.Add(Ui.Muted(e.Message, 12.5, wrap: true)); }
    }

    private static async Task RemoveAsync(UserCard u)
    {
        if (!Dialog.Ask($"Remove {u.DisplayName}?", "They'll be removed from your contacts. Your chat history stays.", "Remove", danger: true)) return;
        await Ui.Try(async () => { await C.Api!.RemoveContactAsync(u.Username); await C.RefreshContactsAsync(); }, $"Removed {u.DisplayName}.");
    }

    public static async Task BlockAsync(UserCard u)
    {
        if (!Dialog.Ask($"Block {u.DisplayName}?", "They won't be able to message, call or find you. You can unblock them in Settings.", "Block", danger: true)) return;
        await Ui.Try(async () => { await C.Api!.BlockAsync(u.Username); await C.RefreshContactsAsync(); }, $"Blocked {u.DisplayName}.");
    }
}
