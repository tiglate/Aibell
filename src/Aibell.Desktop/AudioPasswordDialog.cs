using Aibell.Desktop.Localization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;

namespace Aibell.Desktop;

/// <summary>
/// Asks for the password of a protected audio file (TTA format 2) when the player opens it. The player keeps a password that worked until it closes;
/// nothing here saves or logs it.
/// </summary>
public sealed class AudioPasswordDialog : Window
{
    private readonly TextBox password;

    public AudioPasswordDialog(string fileName, bool previousWasWrong)
    {
        Name = "AudioPasswordDialog"; Title = Loc.Get("AudioPassword.Title"); Width = 440; Height = 270; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        this[!BackgroundProperty] = new DynamicResourceExtension("DialogBrush");
        password = new() { Name = "AudioPassword", PasswordChar = '•', Height = 30, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(password, Loc.Get("AudioPassword.Label"));
        StackPanel form = new() { Spacing = 10, Margin = new Thickness(18) };
        form.Children.Add(new TextBlock { Text = Loc.Format("AudioPassword.Prompt", fileName), TextWrapping = TextWrapping.Wrap });
        form.Children.Add(new TextBlock { Text = Loc.Get("AudioPassword.Label") });
        form.Children.Add(password);
        if (previousWasWrong)
            form.Children.Add(new TextBlock { Name = "AudioPasswordWrong", Text = Loc.Get("AudioPassword.Wrong"), TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#D52268")) });
        form.Children.Add(new TextBlock { Text = Loc.Get("AudioPassword.Note"), FontSize = 11, TextWrapping = TextWrapping.Wrap });
        Button play = new() { Name = "PlayAudioPassword", Content = Loc.Get("AudioPassword.Play"), Width = 92, Height = 30, Classes = { "dialogAccept" }, IsDefault = true };
        Button cancel = new() { Content = Loc.Get("Dialog.Cancel"), Width = 92, Height = 30 };
        play.Click += (_, _) => Close(password.Text ?? "");
        cancel.Click += (_, _) => Close(null);
        StackPanel buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        buttons.Children.Add(cancel); buttons.Children.Add(play);
        Border footer = new() { Child = buttons, Padding = new Thickness(14, 10), [!BackgroundProperty] = new DynamicResourceExtension("DialogFooterBrush") };
        Grid layout = new() { RowDefinitions = new RowDefinitions("*,51") };
        layout.Children.Add(new ScrollViewer { Content = form }); Grid.SetRow(footer, 1); layout.Children.Add(footer);
        Content = DialogChrome.Wrap(this, layout);
        KeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(null); } };
        Opened += (_, _) => password.Focus();
    }

    /// <summary>
    /// The player's <see cref="Application.Playback.AudioPasswordPrompt"/>: shows the dialog over the active window (the classic player's, if that is
    /// the one in use) and closes it if the player stops waiting.
    /// </summary>
    public static Task<string?> AskAsync(Uri location, bool previousWasWrong, CancellationToken cancellationToken) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return null;
            Window? owner = desktop.Windows.FirstOrDefault(window => window.IsActive && window is not AudioPasswordDialog) ?? desktop.MainWindow;
            if (owner is null) return null;
            string name = location.IsFile ? Path.GetFileName(location.LocalPath) : location.Segments[^1];
            AudioPasswordDialog dialog = new(name, previousWasWrong);
            using CancellationTokenRegistration closing = cancellationToken.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(null)));
            string? answer = await dialog.ShowDialog<string?>(owner);
            cancellationToken.ThrowIfCancellationRequested();
            return answer;
        });
}
