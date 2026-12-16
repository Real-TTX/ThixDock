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
        Title = T("Volumes aufräumen", "Clean up volumes");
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
            Content = Choice(F("Nur anonyme Volumes ({0})", "Only anonymous volumes ({0})", anonymous),
                T("Volumes, die Docker selbst für ein Image angelegt hat und die kein Container mehr nutzt.", "Volumes that Docker created itself for an image and that no container uses any more.")),
        };
        _all = new RadioButton
        {
            GroupName = "prune",
            Content = Choice(F("Alle unbenutzten Volumes ({0})", "All unused volumes ({0})", unused),
                T("Auch Volumes mit Namen, etwa die eines gestoppten Stacks, den du später wieder startest.", "Named volumes too, for example those of a stopped stack that you start again later.")),
        };

        var confirm = new Button { Content = new IconLabel { Icon = "broom", Text = T("Entfernen", "Remove") }, Theme = Ui.Theme("MatButton.Danger") };
        confirm.Click += (_, _) =>
        {
            _result = _all.IsChecked == true;
            Close();
        };
        var cancel = new Button { Content = new IconLabel { Icon = "x", Text = T("Abbrechen", "Cancel") }, IsCancel = true, IsDefault = true };
        cancel.Click += (_, _) => Close();

        var heading = new TextBlock { Text = T("Unbenutzte Volumes entfernen?", "Remove unused volumes?"), FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var text = new SelectableTextBlock
        {
            Text = T("Volumes, die ein Container nutzt, bleiben. Die Daten der entfernten Volumes sind danach verloren.",
                "Volumes that a container uses stay. The data of the removed volumes is lost afterwards."),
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
