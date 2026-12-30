using System.Net.Http;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Sign in, create an account, or get back in with the recovery key. Covers the window while signed out.</summary>
public sealed class SignInView : UserControl
{
    private enum Mode { SignIn, Create, Recover }

    private Mode _mode = Mode.SignIn;
    private readonly StackPanel _form = new();
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed };
    private readonly TextBox _server = Dialog.Input(App.Settings.LastServer.Length > 0 ? App.Settings.LastServer : "http://localhost:8590", 300);
    private readonly TextBox _username = Dialog.Input(App.Settings.LastUsername, 32);
    private readonly TextBox _displayName = Dialog.Input("", Protocol.MaxDisplayName);
    private readonly PasswordBox _password = Dialog.Password();
    private readonly PasswordBox _confirm = Dialog.Password();
    private readonly TextBox _invite = Dialog.Input("", 64);
    private readonly TextBox _recovery = Dialog.Input("", 200);
    private readonly Button _go = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 6, 0, 0), MinHeight = 40, IsDefault = true };
    private readonly StackPanel _links = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
    private readonly TextBlock _title = new() { FontSize = 24, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _subtitle = Ui.Muted("", 13.5, wrap: true);

    public SignInView()
    {
        SetResourceReference(BackgroundProperty, "Brush.Bg");
        _error.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger");
        _go.SetResourceReference(StyleProperty, "PrimaryButton");
        _go.Click += async (_, _) => await GoAsync();
        _title.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        _subtitle.TextAlignment = TextAlignment.Center;
        _subtitle.Margin = new Thickness(0, 6, 0, 22);

        var logo = new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/Assets/ringhawk.png")), Width = 64, Height = 64,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 14),
        };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);

        var inner = new StackPanel();
        inner.Children.Add(logo);
        inner.Children.Add(_title);
        inner.Children.Add(_subtitle);
        inner.Children.Add(_error);
        inner.Children.Add(_form);
        inner.Children.Add(_go);
        inner.Children.Add(_links);

        var card = Ui.Card(inner, 34);
        card.Width = 440;
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        card.Margin = new Thickness(20, 30, 20, 20);

        var foot = Ui.Muted("RingHawk connects to a RingHawk Server you or your family run. Messages, files and calls are end-to-end encrypted: the server can't read them.", 12, wrap: true);
        foot.TextAlignment = TextAlignment.Center;
        foot.MaxWidth = 440;
        foot.Margin = new Thickness(20, 0, 20, 30);

        var page = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        page.Children.Add(card);
        page.Children.Add(foot);
        Content = Ui.Scroll(page);
        Build();
    }

    private void Build()
    {
        _form.Children.Clear();
        _links.Children.Clear();
        _error.Visibility = Visibility.Collapsed;
        switch (_mode)
        {
            case Mode.SignIn:
                _title.Text = "Welcome to RingHawk";
                _subtitle.Text = "Sign in to chat and call your family and friends.";
                _form.Children.Add(Dialog.Field("Server address", _server, "The address of your RingHawk Server, like http://192.168.1.20:8590"));
                _form.Children.Add(Dialog.Field("Username", _username));
                _form.Children.Add(Dialog.Field("Password", _password));
                _go.Content = "Sign in";
                Link("Create an account", Mode.Create);
                Sep();
                Link("Forgot password?", Mode.Recover);
                break;
            case Mode.Create:
                _title.Text = "Create your account";
                _subtitle.Text = "Pick a username people can find you by.";
                _form.Children.Add(Dialog.Field("Server address", _server));
                _form.Children.Add(Dialog.Field("Your name", _displayName, "What people see, like Adam Glassner."));
                _form.Children.Add(Dialog.Field("Username", _username, "Letters, numbers, dots, dashes and underscores."));
                _form.Children.Add(Dialog.Field("Password", _password, "At least 8 characters. It also locks your messages, so keep it safe."));
                _form.Children.Add(Dialog.Field("Confirm password", _confirm));
                _form.Children.Add(Dialog.Field("Invite code (if your server needs one)", _invite));
                _go.Content = "Create account";
                Link("I already have an account", Mode.SignIn);
                break;
            case Mode.Recover:
                _title.Text = "Reset your password";
                _subtitle.Text = "Use the recovery key you saved when you made your account. Your messages stay readable.";
                _form.Children.Add(Dialog.Field("Server address", _server));
                _form.Children.Add(Dialog.Field("Username", _username));
                _form.Children.Add(Dialog.Field("Recovery key", _recovery));
                _form.Children.Add(Dialog.Field("New password", _password, "At least 8 characters."));
                _form.Children.Add(Dialog.Field("Confirm new password", _confirm));
                _go.Content = "Reset password and sign in";
                Link("Back to sign in", Mode.SignIn);
                break;
        }
    }

    private void Link(string text, Mode mode)
    {
        var b = new Button { Content = text };
        b.SetResourceReference(StyleProperty, "LinkButton");
        b.Click += (_, _) => { _mode = mode; Build(); };
        _links.Children.Add(b);
    }

    private void Sep()
    {
        var t = Ui.Muted("·", 13);
        t.Margin = new Thickness(10, 0, 10, 0);
        t.VerticalAlignment = VerticalAlignment.Center;
        _links.Children.Add(t);
    }

    private void Fail(string message)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
    }

    private async Task GoAsync()
    {
        string server = _server.Text.Trim(), user = _username.Text.Trim().ToLowerInvariant(), pass = _password.Password;
        if (server.Length == 0) { Fail("Type your RingHawk Server's address."); return; }
        if (!server.Contains("://")) server = "http://" + server;
        if (!Uri.TryCreate(server, UriKind.Absolute, out _)) { Fail("That server address doesn't look right."); return; }
        if (user.Length == 0) { Fail("Type your username."); return; }
        if (_mode != Mode.SignIn && pass != _confirm.Password) { Fail("The passwords don't match."); return; }
        if (_mode == Mode.Create && _displayName.Text.Trim().Length == 0) { Fail("Type your name."); return; }
        if (pass.Length == 0) { Fail("Type your password."); return; }

        _go.IsEnabled = false;
        var label = _go.Content;
        _go.Content = "One moment…";
        _error.Visibility = Visibility.Collapsed;
        try
        {
            var client = RingClient.Current;
            switch (_mode)
            {
                case Mode.SignIn:
                    await client.SignInAsync(server, user, pass);
                    break;
                case Mode.Create:
                    string key = await client.RegisterAsync(server, user, _displayName.Text.Trim(), pass, _invite.Text.Trim() is { Length: > 0 } i ? i : null);
                    ShowRecoveryKey(key, user);
                    break;
                case Mode.Recover:
                    await client.RecoverAsync(server, user, _recovery.Text.Trim(), pass);
                    break;
            }
            App.Settings.LastServer = server;
            App.Settings.LastUsername = user;
            App.Settings.Save();
            _password.Clear();
            _confirm.Clear();
            _recovery.Clear();
        }
        catch (SyncApiException e) { Fail(e.Error == "offline" ? $"Can't reach the server at {server}. Check the address and that RingHawk Server is running." : e.Message); }
        catch (ArgumentException e) { Fail(e.Message); }
        catch (FormatException) { Fail("That recovery key isn't right. Check it and try again."); }
        catch (System.Security.Cryptography.CryptographicException) { Fail("That recovery key isn't right. Check it and try again."); }
        catch (HttpRequestException) { Fail($"Can't reach the server at {server}. Check the address and that RingHawk Server is running."); }
        catch (TaskCanceledException) { Fail($"The server at {server} didn't answer in time."); }
        finally
        {
            _go.IsEnabled = true;
            _go.Content = label;
        }
    }

    /// <summary>Shown once after making an account: the key that resets the password without losing messages.</summary>
    public static void ShowRecoveryKey(string key, string username)
    {
        var box = new TextBox { Text = key, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 15, TextWrapping = TextWrapping.Wrap };
        box.SetResourceReference(StyleProperty, "Input");
        var sp = new StackPanel();
        var m = Dialog.Message("If you forget your password, this key is the only way back into your account and messages. RingHawk can't show it again. Write it down or save it somewhere safe.");
        m.Margin = new Thickness(0, 0, 0, 14);
        sp.Children.Add(m);
        sp.Children.Add(box);
        var d = new Dialog("Save your recovery key", 500) { Body = sp };
        d.AddButton("Copy", onClick: () => { try { Clipboard.SetText(key); Toaster.Show("Recovery key copied."); } catch { /* clipboard busy */ } });
        d.AddButton("Save to a file…", onClick: () =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = $"RingHawk recovery key ({username}).txt", Filter = "Text file|*.txt" };
            if (dlg.ShowDialog() == true)
                try { File.WriteAllText(dlg.FileName, $"RingHawk recovery key for {username}\r\n\r\n{key}\r\n"); Toaster.Show("Recovery key saved."); }
                catch (IOException e) { Toaster.Show(e.Message); }
        });
        d.AddButton("I've saved it", isDefault: true, result: true);
        d.ShowDialog();
    }
}
