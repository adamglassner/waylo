using System.Windows;
using System.Windows.Controls;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Results for the search box at the top: your chats, your contacts, and other people on the server.</summary>
public sealed class SearchView : RingPage
{
    private static RingClient C => RingClient.Current;
    private readonly string _query;
    private readonly StackPanel _body = new();

    public SearchView(string query)
    {
        _query = query;
        var page = new StackPanel { Margin = new Thickness(32, 26, 32, 30), MaxWidth = 900 };
        page.Children.Add(Ui.PageHeader($"Results for \u201c{query}\u201d", "Chats and people. Messages are end-to-end encrypted, so the server can't search inside them."));
        page.Children.Add(_body);
        Content = Ui.Scroll(page);
    }

    protected override async void Attach()
    {
        _body.Children.Clear();
        var chats = C.Conversations.Values.Where(c => C.TitleOf(c).Contains(_query, StringComparison.CurrentCultureIgnoreCase)
            || c.Members.Any(m => m.Username != C.Username && (m.DisplayName.Contains(_query, StringComparison.CurrentCultureIgnoreCase) || m.Username.Contains(_query, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(c => c.LastAt ?? c.CreatedAt).Take(12).ToList();
        Section("Chats");
        if (chats.Count == 0) _body.Children.Add(Ui.Muted("No chats match.", 13));
        foreach (var conv in chats)
        {
            var other = C.OtherPerson(conv);
            var row = new DockPanel();
            FrameworkElement av = other != null ? Ui.Avatar(other.Username, other.DisplayName, 38, other.Presence) : ChatsView.GroupAvatar(conv, 38);
            av.Margin = new Thickness(0, 0, 12, 0);
            DockPanel.SetDock(av, Dock.Left);
            row.Children.Add(av);
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(Ui.Text(C.TitleOf(conv), 14, FontWeights.SemiBold));
            names.Children.Add(Ui.Muted(conv.Kind == ConversationKind.Direct ? "Chat" : $"Group · {conv.Members.Count} people", 12));
            row.Children.Add(names);
            string id = conv.Id;
            _body.Children.Add(Ui.Row(row, () => MainWindow.Instance?.OpenChat(id)));
        }

        Section("People");
        if (C.Api == null) return;
        try
        {
            var people = (await C.Api.SearchUsersAsync(_query)).Users.Where(u => u.Username != C.Username).Take(15).ToList();
            if (people.Count == 0) _body.Children.Add(Ui.Muted("No one on your server matches.", 13));
            foreach (var u in people)
            {
                var contact = C.Contacts.FirstOrDefault(c => c.User.Username == u.Username);
                var row = new DockPanel();
                var av = Ui.Avatar(u.Username, u.DisplayName, 38, u.Presence);
                av.Margin = new Thickness(0, 0, 12, 0);
                DockPanel.SetDock(av, Dock.Left);
                row.Children.Add(av);
                var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                names.Children.Add(Ui.Text(u.DisplayName, 14, FontWeights.SemiBold));
                names.Children.Add(Ui.Muted(contact?.State == ContactState.Accepted ? $"{u.Username} · {Ui.LastSeen(u)}" : $"{u.Username} · Not in your contacts", 12));
                row.Children.Add(names);
                _body.Children.Add(Ui.Row(row, () =>
                {
                    if (contact?.State == ContactState.Accepted)
                        _ = Ui.Try(async () => MainWindow.Instance?.OpenChat((await C.DirectChatAsync(u)).Id));
                    else
                    {
                        MainWindow.Instance?.GoTo("contacts");
                        (MainWindow.Instance?.CurrentPage as RingPage)?.Search(u.Username);
                    }
                }));
            }
        }
        catch (SyncApiException e) { _body.Children.Add(Ui.Muted(e.Message, 13)); }
    }

    private void Section(string text)
    {
        var s = Ui.Section(text);
        s.Margin = new Thickness(4, _body.Children.Count == 0 ? 0 : 20, 0, 8);
        _body.Children.Add(s);
    }
}
