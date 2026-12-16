using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Dialogs;

/// <summary>Asks for a name (the clone of a volume). Like <see cref="ConfirmDialog"/>: buttons from positive to negative, Enter confirms, Esc cancels.</summary>
public sealed class NameDialog : MatWindow
{
    private readonly TextBox _name;
    private bool _confirmed;

    private NameDialog(string title, string message, string label, string initial, string confirmText, string icon)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");

        _name = new TextBox { Text = initial };
        AutomationProperties.SetName(_name, label);
        var confirm = new Button { Content = new IconLabel { Icon = icon, Text = confirmText }, IsDefault = true, Theme = Ui.Theme("MatButton.Primary") };
        confirm.Click += (_, _) =>
        {
            _confirmed = true;
            Close();
        };
        var cancel = new Button { Content = new IconLabel { Icon = "x", Text = T("Abbrechen", "Cancel") }, IsCancel = true };
        cancel.Click += (_, _) => Close();

        var heading = new TextBlock { Text = title, FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) }.Themed("MatText.Muted");
        var field = new MatFormField { Label = label, Content = _name, Margin = new Thickness(0, 0, 0, 22) };
        Content = new StackPanel { Margin = new Thickness(24, 22), Children = { heading, text, field, new ActionBar { Children = { confirm, cancel } } } };
        Opened += (_, _) =>
        {
            _name.Focus();
            _name.SelectAll();
        };
    }

    /// <summary>The name entered (trimmed), or null when cancelled.</summary>
    public static async Task<string?> AskAsync(Window? owner, string title, string message, string label, string initial, string confirmText, string icon = "check")
    {
        var dialog = new NameDialog(title, message, label, initial, confirmText, icon);
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
        }
        else
        {
            var closed = new TaskCompletionSource();
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
            dialog.Closed += (_, _) => closed.TrySetResult();
            dialog.Show();
            await closed.Task;
        }

        return dialog._confirmed ? (dialog._name.Text ?? "").Trim() : null;
    }
}
