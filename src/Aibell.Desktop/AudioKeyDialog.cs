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
/// Asks for the key of an encrypted audio file (MP4 Common Encryption or WebM encryption) when the player opens it. The player keeps a key until
/// it closes; nothing here saves or logs it.
/// </summary>
public sealed class AudioKeyDialog : Window
{
    private readonly TextBox key;
    private readonly TextBlock invalid;

    public AudioKeyDialog(string fileName, string keyId)
    {
        Name = "AudioKeyDialog"; Title = Loc.Get("AudioKey.Title"); Width = 480; Height = 300; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        this[!BackgroundProperty] = new DynamicResourceExtension("DialogBrush");
        key = new() { Name = "AudioKey", PasswordChar = '•', Height = 30, VerticalContentAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("monospace") };
        AutomationProperties.SetName(key, Loc.Get("AudioKey.Label"));
        invalid = new() { Name = "AudioKeyInvalid", Text = Loc.Get("AudioKey.Invalid"), TextWrapping = TextWrapping.Wrap, IsVisible = false, Foreground = new SolidColorBrush(Color.Parse("#D52268")) };
        StackPanel form = new() { Spacing = 10, Margin = new Thickness(18) };
        form.Children.Add(new TextBlock
        {
            Text = keyId.Length == 0 ? Loc.Format("AudioKey.Prompt", fileName) : Loc.Format("AudioKey.PromptKeyId", fileName, keyId),
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(new TextBlock { Text = Loc.Get("AudioKey.Label") });
        form.Children.Add(key);
        form.Children.Add(invalid);
        form.Children.Add(new TextBlock { Text = Loc.Get("AudioKey.Note"), FontSize = 11, TextWrapping = TextWrapping.Wrap });
        Button play = new() { Name = "PlayAudioKey", Content = Loc.Get("AudioPassword.Play"), Width = 92, Height = 30, Classes = { "dialogAccept" }, IsDefault = true };
        Button cancel = new() { Content = Loc.Get("Dialog.Cancel"), Width = 92, Height = 30 };
        play.Click += (_, _) =>
        {
            string text = Normalize(key.Text);
            if (IsKey(text)) Close(text);
            else invalid.IsVisible = true;
        };
        cancel.Click += (_, _) => Close(null);
        StackPanel buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        buttons.Children.Add(cancel); buttons.Children.Add(play);
        Border footer = new() { Child = buttons, Padding = new Thickness(14, 10), [!BackgroundProperty] = new DynamicResourceExtension("DialogFooterBrush") };
        Grid layout = new() { RowDefinitions = new RowDefinitions("*,51") };
        layout.Children.Add(new ScrollViewer { Content = form }); Grid.SetRow(footer, 1); layout.Children.Add(footer);
        Content = DialogChrome.Wrap(this, layout);
        KeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(null); } };
        Opened += (_, _) => key.Focus();
    }

    /// <summary>The key without the spaces and dashes people paste with it.</summary>
    internal static string Normalize(string? text) => string.Concat((text ?? "").Where(character => !char.IsWhiteSpace(character) && character != '-'));

    /// <summary>True for a 128-bit key written as 32 hexadecimal digits.</summary>
    internal static bool IsKey(string text) => text.Length == 32 && text.All(char.IsAsciiHexDigit);

    /// <summary>
    /// The player's <see cref="Application.Playback.AudioKeyPrompt"/>: shows the dialog over the active window (the classic player's, if that is the
    /// one in use) and closes it if the player stops waiting.
    /// </summary>
    public static Task<string?> AskAsync(Uri location, string keyId, CancellationToken cancellationToken) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return null;
            Window? owner = desktop.Windows.FirstOrDefault(window => window.IsActive && window is not AudioKeyDialog) ?? desktop.MainWindow;
            if (owner is null) return null;
            string name = location.IsFile ? Path.GetFileName(location.LocalPath) : location.Segments[^1];
            AudioKeyDialog dialog = new(name, keyId);
            using CancellationTokenRegistration closing = cancellationToken.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(null)));
            string? answer = await dialog.ShowDialog<string?>(owner);
            cancellationToken.ThrowIfCancellationRequested();
            return answer;
        });
}
