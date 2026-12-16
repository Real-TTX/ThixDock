using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace ThixDock.Controls;

/// <summary>
/// A log with its bar (one code base for every live log: a container's, a stack's): Suchen (Strg+F), Zeiten zeigen, Mitlaufen, Kopieren (the plain
/// text), Leeren – above the <see cref="LogView"/>. Showing the times reads the log again: <see cref="TimesChanged"/> tells the page.
/// </summary>
public sealed class LogPanel : DockPanel
{
    private readonly LogView _view;
    private readonly CheckBox _times = new() { Content = T("Zeiten zeigen", "Show timestamps") };
    private readonly CheckBox _follow = new() { Content = T("Mitlaufen", "Follow"), IsChecked = true };
    private readonly Button _copy = PageLayout.Button("copy", T("Kopieren", "Copy"));
    private readonly Button _clear = PageLayout.Button("x", T("Leeren", "Clear"));
    private readonly Button _search = PageLayout.Button("search", T("Suchen", "Search"));

    public LogPanel(string name)
    {
        _view = new LogView(name);
        _times.IsCheckedChanged += (_, _) =>
        {
            _view.ShowTimes = ShowTimes;
            TimesChanged?.Invoke(this, EventArgs.Empty);
        };
        _follow.IsCheckedChanged += (_, _) => _view.Follow = _follow.IsChecked == true;
        _copy.Click += async (_, _) => await Ui.CopyTextAsync(this, _view.Text);
        _clear.Click += (_, _) => _view.Clear();
        ToolTip.SetTip(_search, $"{Ui.CommandKey.Name}+F");
        _search.Click += (_, _) => OpenSearch();

        var bar = new WrapPanel { Margin = new Thickness(0, 12, 0, 10), Orientation = Orientation.Horizontal };
        foreach (var control in new Control[] { _search, _times, _follow, _copy, _clear })
        {
            control.Margin = new Thickness(0, 0, 12, 0);
            control.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(control);
        }

        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(_view);
    }

    /// <summary>"Zeiten zeigen" was switched: the page reads the log again (with or without the times).</summary>
    public event EventHandler? TimesChanged;

    public LogView View => _view;

    public CheckBox TimesBox => _times;

    public CheckBox FollowBox => _follow;

    public Button CopyButton => _copy;

    public Button ClearButton => _clear;

    /// <summary>Whether the times stand in front of the lines.</summary>
    public bool ShowTimes => _times.IsChecked == true;

    public Button SearchButton => _search;

    /// <summary>
    /// Opens the search of the editor – the one panel the editor installs itself (Strg+F opens it too); installing another per click would stack
    /// panels and search handlers that never go.
    /// </summary>
    private void OpenSearch()
    {
        _view.Editor.Focus();
        if (_view.Editor.SearchPanel is not { } panel)
        {
            return; // not shown yet
        }

        panel.Open();
        panel.Reactivate();
    }

    /// <summary>Empties the log for a new reading, with the times as the box says.</summary>
    public void Restart()
    {
        _view.Clear();
        _view.ShowTimes = ShowTimes;
    }
}
