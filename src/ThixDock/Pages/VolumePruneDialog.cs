using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MatDesktop;
using ThixDock.Controls;

namespace ThixDock.Pages;

/// <summary>
/// "Volumes aufräumen": what docker volume prune removes – only the unused anonymous volumes (what Docker does by itself), or every unused volume,
/// those with names too. Like <see cref="Dialogs.ConfirmDialog"/>: buttons from positive to negative, Esc cancels.
/// </summary>
public sealed class VolumePruneDialog : MatWindow
{
    private readonly RadioButton _anonymous;
    private readonly RadioButton _all;
    private bool? _result;

    private VolumePruneDialog(int anonymous, int unused)
    {
        Title = "Volumes aufräumen";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");

        _anonymous = new RadioButton
        {
            GroupName = "prune",
            IsChecked = true,
            Content = Choice($"Nur anonyme Volumes ({anonymous})", "Volumes, die Docker selbst für ein Image angelegt hat und die kein Container mehr nutzt."),
        };
        _all = new RadioButton
        {
            GroupName = "prune",
            Content = Choice($"Alle unbenutzten Volumes ({unused})", "Auch Volumes mit Namen, etwa die eines gestoppten Stacks, den du später wieder startest."),
        };

        var confirm = new Button { Content = new IconLabel { Icon = "broom", Text = "Entfernen" }, Theme = Ui.Theme("MatButton.Danger") };
        confirm.Click += (_, _) =>
        {
            _result = _all.IsChecked == true;
            Close();
        };
        var cancel = new Button { Content = new IconLabel { Icon = "x", Text = "Abbrechen" }, IsCancel = true, IsDefault = true };
        cancel.Click += (_, _) => Close();

        var heading = new TextBlock { Text = "Unbenutzte Volumes entfernen?", FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var text = new SelectableTextBlock
        {
            Text = "Volumes, die ein Container nutzt, bleiben. Die Daten der entfernten Volumes sind danach verloren.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14),
        }.Use(SelectableTextBlock.ForegroundProperty, "Mat.TextMuted");
        var choices = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 22), Children = { _anonymous, _all } };
        Content = new StackPanel { Margin = new Thickness(24, 22), Children = { heading, text, choices, new ActionBar { Children = { confirm, cancel } } } };
        Opened += (_, _) => cancel.Focus();
    }

    /// <summary>Asks what to remove: false = only anonymous, true = every unused volume, null = cancelled.</summary>
    public static async Task<bool?> AskAsync(Window? owner, int anonymous, int unused)
    {
        var dialog = new VolumePruneDialog(anonymous, unused);
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
            return dialog._result;
        }

        var closed = new TaskCompletionSource();
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        dialog.ShowInTaskbar = true;
        dialog.Closed += (_, _) => closed.TrySetResult();
        dialog.Show();
        dialog.Activate();
        await closed.Task;
        return dialog._result;
    }

    private static StackPanel Choice(string title, string detail) => new()
    {
        Spacing = 2,
        Children =
        {
            new TextBlock { Text = title, FontWeight = FontWeight.SemiBold },
            new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = MatTokens.Type.FsSm }.Themed("MatText.Muted"),
        },
    };
}
