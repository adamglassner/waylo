using System.Windows;
using System.Windows.Controls;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Pick one or more of your contacts (for a new chat, a group, a call or a meeting).</summary>
public static class PeoplePicker
{
    public static List<UserCard>? Pick(string title, string message, string ok = "OK", IEnumerable<string>? exclude = null, bool single = false)
    {
        var skip = (exclude ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var people = RingClient.Current.Contacts
            .Where(c => c.State == ContactState.Accepted && !skip.Contains(c.User.Username))
            .OrderByDescending(c => c.Favorite).ThenBy(c => c.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => c.User).ToList();

        if (people.Count == 0)
        {
            Dialog.Show(title, skip.Count > 0 && RingClient.Current.Contacts.Any(c => c.State == ContactState.Accepted)
                ? "Everyone in your contacts is already here."
                : "You don't have any contacts yet. Add people on the Contacts page: they'll get a request, and once they accept you can chat and call.");
            return null;
        }

        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new StackPanel();
        var search = Dialog.Input("", 60, "Search your contacts");
        var count = Ui.Muted("", 12);
        Dialog? dialog = null;

        void Fill()
        {
            list.Children.Clear();
            string q = search.Text.Trim();
            foreach (var u in people.Where(u => q.Length == 0 || u.DisplayName.Contains(q, StringComparison.CurrentCultureIgnoreCase) || u.Username.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                var row = new DockPanel();
                var check = new CheckBox { IsChecked = chosen.Contains(u.Username), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), IsHitTestVisible = false, Focusable = false, Visibility = single ? Visibility.Collapsed : Visibility.Visible };
                DockPanel.SetDock(check, Dock.Left);
                row.Children.Add(check);
                var av = Ui.Avatar(u.Username, u.DisplayName, 34, u.Presence);
                av.Margin = new Thickness(0, 0, 12, 0);
                DockPanel.SetDock(av, Dock.Left);
                row.Children.Add(av);
                var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                names.Children.Add(Ui.Text(u.DisplayName, 13.5, FontWeights.SemiBold));
                names.Children.Add(Ui.Muted($"{u.Username} · {Ui.LastSeen(u)}", 12));
                row.Children.Add(names);
                list.Children.Add(Ui.Row(row, () =>
                {
                    if (single) { chosen.Clear(); chosen.Add(u.Username); dialog!.DialogResult = true; return; }
                    if (!chosen.Remove(u.Username))
                    {
                        if (chosen.Count + 1 >= Protocol.MaxGroupMembers) { Toaster.Show($"Groups can have up to {Protocol.MaxGroupMembers} people."); return; }
                        chosen.Add(u.Username);
                    }
                    check.IsChecked = chosen.Contains(u.Username);
                    count.Text = chosen.Count == 0 ? "" : $"{chosen.Count} picked";
                    if (dialog?.OkButton != null) dialog.OkButton.IsEnabled = chosen.Count > 0;
                }));
            }
            if (list.Children.Count == 0) list.Children.Add(Ui.Muted("No one matches that.", 13));
        }

        search.TextChanged += (_, _) => Fill();
        Fill();
        var body = new StackPanel();
        var m = Dialog.Message(message);
        m.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(m);
        body.Children.Add(search);
        body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360, Margin = new Thickness(0, 10, 0, 6), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(count);
        dialog = new Dialog(title, 480) { Body = body };
        dialog.AddButton("Cancel", result: false);
        if (!single)
        {
            dialog.AddButton(ok, isDefault: true, result: true);
            dialog.OkButton!.IsEnabled = false;
        }
        dialog.Loaded += (_, _) => search.Focus();
        if (dialog.ShowDialog() != true) return null;
        return people.Where(u => chosen.Contains(u.Username)).ToList();
    }
}
