using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Dialogs;

/// <summary>A yes/no question (clear the history, sign out), with a check box when asked. Buttons from positive to negative; Esc cancels.</summary>
public sealed class ConfirmDialog : MatWindow
{
    private readonly CheckBox? _option;
    private bool _confirmed;

    private ConfirmDialog(string title, string message, string confirmText, bool isDestructive, bool hasCancel, string? optionText = null, string? icon = null)
    {
        Title = title;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");

        var confirm = new Button
        {
            Content = new IconLabel { Icon = icon ?? (isDestructive ? "trash" : "check"), Text = confirmText },
            IsDefault = !isDestructive,
            Theme = Ui.Theme(isDestructive ? "MatButton.Danger" : "MatButton.Primary"),
        };
        confirm.Click += (_, _) =>
        {
            _confirmed = true;
            Close();
        };

        var actions = new ActionBar { Children = { confirm } };
        if (hasCancel)
        {
            var cancel = new Button { Content = new IconLabel { Icon = "x", Text = T("Abbrechen", "Cancel") }, IsCancel = true, IsDefault = isDestructive };
            cancel.Click += (_, _) => Close();
            actions.Children.Add(cancel);
        }

        var heading = new TextBlock { Text = title, FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var text = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 22) }.Use(SelectableTextBlock.ForegroundProperty, "Mat.TextMuted");
        var content = new StackPanel { Margin = new Thickness(24, 22), Children = { heading, text } };
        if (optionText is not null)
        {
            text.Margin = new Thickness(0, 0, 0, 14);
            _option = new CheckBox { Content = new TextBlock { Text = optionText, TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 0, 0, 22) };
            content.Children.Add(_option);
        }

        content.Children.Add(actions);
        Content = content;
        Opened += (_, _) => (hasCancel && isDestructive ? actions.Children[1] : confirm).Focus();
    }

    /// <summary>Asks the question; true when the user confirmed. <paramref name="icon"/>: the icon of the confirming button (else trash or check).</summary>
    public static Task<bool> AskAsync(Window? owner, string title, string message, string confirmText, bool isDestructive = false, string? icon = null) =>
        ShowAsync(new ConfirmDialog(title, message, confirmText, isDestructive, hasCancel: true, icon: icon), owner);

    /// <summary>Asks the question with a check box under it (unchecked at first): whether the user confirmed, and whether the box was checked.</summary>
    public static async Task<(bool Confirmed, bool Option)> AskWithOptionAsync(Window? owner, string title, string message, string confirmText, string optionText,
        bool isDestructive = false)
    {
        var dialog = new ConfirmDialog(title, message, confirmText, isDestructive, hasCancel: true, optionText);
        var confirmed = await ShowAsync(dialog, owner);
        return (confirmed, confirmed && dialog._option?.IsChecked == true);
    }

    /// <summary>A message with only an "OK" button.</summary>
    public static Task ShowMessageAsync(Window? owner, string title, string message) =>
        ShowAsync(new ConfirmDialog(title, message, "OK", isDestructive: false, hasCancel: false), owner);

    private static async Task<bool> ShowAsync(ConfirmDialog dialog, Window? owner)
    {
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
            return dialog._confirmed;
        }

        // No visible window (tray): an own window in the middle of the screen.
        var closed = new TaskCompletionSource();
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        dialog.ShowInTaskbar = true;
        dialog.Closed += (_, _) => closed.TrySetResult();
        dialog.Show();
        dialog.Activate();
        await closed.Task;
        return dialog._confirmed;
    }
}
