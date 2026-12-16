using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixDock.Core.Models;

namespace ThixDock.Controls;

/// <summary>One row of a <see cref="RowsEditor{T}"/>: its controls and how to read its value.</summary>
public sealed record EditorRow<T>(Control Content, Func<T> Read);

/// <summary>
/// A list of rows to fill in (ports, variables, volumes, labels): each row with a remove button at its end, "… hinzufügen" below. The rows are
/// built by the page (<c>createRow</c>), the editor keeps them in order. Several on one form work.
/// </summary>
public sealed class RowsEditor<T> : StackPanel
{
    private readonly Func<T?, EditorRow<T>> _createRow;
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly List<EditorRow<T>> _entries = [];

    public RowsEditor(string addText, Func<T?, EditorRow<T>> createRow, Control? header = null)
    {
        _createRow = createRow;
        Spacing = 8;
        if (header is not null)
        {
            Children.Add(header);
        }

        Children.Add(_rows);
        var add = new Button { Content = new IconLabel { Icon = "plus", Text = addText }, HorizontalAlignment = HorizontalAlignment.Left }.Themed("MatButton.Ghost");
        AutomationProperties.SetName(add, addText);
        add.Click += (_, _) =>
        {
            var row = AddRow(default);
            Avalonia.Threading.Dispatcher.UIThread.Post(() => FirstInput(row.Content)?.Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
        };
        Children.Add(add);
    }

    /// <summary>The values of every row, in order (empty rows too: the business layer leaves them out).</summary>
    public IReadOnlyList<T> Values
    {
        get => _entries.Select(entry => entry.Read()).ToList();
        set
        {
            _entries.Clear();
            _rows.Children.Clear();
            foreach (var item in value)
            {
                AddRow(item);
            }
        }
    }

    public int Count => _entries.Count;

    public EditorRow<T> AddRow(T? value)
    {
        var entry = _createRow(value);
        var remove = new Button { Content = new MatIcon { Icon = "x", Size = 14 }, VerticalAlignment = VerticalAlignment.Center }.Themed("MatButton.Icon");
        AutomationProperties.SetName(remove, T("Zeile entfernen", "Remove row"));
        ToolTip.SetTip(remove, T("Entfernen", "Remove"));
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        line.Children.Add(entry.Content);
        Grid.SetColumn(remove, 1);
        line.Children.Add(remove);
        remove.Click += (_, _) =>
        {
            _entries.Remove(entry);
            _rows.Children.Remove(line);
        };
        _entries.Add(entry);
        _rows.Children.Add(line);
        return entry;
    }

    private static Control? FirstInput(Control control) => control switch
    {
        TextBox or ComboBox or NumericUpDown => control,
        Panel panel => panel.Children.Select(FirstInput).FirstOrDefault(found => found is not null),
        _ => null,
    };
}

/// <summary>The editors of the forms: key = value rows, ports, volumes.</summary>
public static class Editors
{
    /// <summary>NAME = value rows (variables, labels, options); the value's watermark is "Wert" ("Value") unless given.</summary>
    public static RowsEditor<EnvironmentVariable> KeyValues(string addText, string keyWatermark = "NAME", string? valueWatermark = null) =>
        new(addText, value =>
        {
            valueWatermark ??= T("Wert", "Value");
            var key = new TextBox { Text = value?.Name ?? "", Watermark = keyWatermark, FontFamily = MatTheme.MonoFont() };
            var text = new TextBox { Text = value?.Value ?? "", Watermark = valueWatermark };
            AutomationProperties.SetName(key, keyWatermark);
            AutomationProperties.SetName(text, valueWatermark);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,Auto,3*"), ColumnSpacing = 8 };
            grid.Children.Add(key);
            var equals = new TextBlock { Text = "=", VerticalAlignment = VerticalAlignment.Center }.Themed("MatText.Muted");
            Grid.SetColumn(equals, 1);
            grid.Children.Add(equals);
            Grid.SetColumn(text, 2);
            grid.Children.Add(text);
            return new EditorRow<EnvironmentVariable>(grid, () => new EnvironmentVariable(key.Text ?? "", text.Text ?? ""));
        });

    /// <summary>Host port → container port / protocol (an empty host port: Docker picks one).</summary>
    public static RowsEditor<PortMapping> Ports() =>
        new(T("Port hinzufügen", "Add port"), value =>
        {
            var hostIp = new TextBox { Text = value?.HostIp ?? "", Watermark = T("Alle Adressen", "All addresses"), Width = 140 };
            var hostPort = new TextBox { Text = value is { HostPort: > 0 } ? value.HostPort.ToString() : "", Watermark = T("Host-Port", "Host port"), Width = 110 };
            var containerPort = new TextBox { Text = value is { ContainerPort: > 0 } ? value.ContainerPort.ToString() : "", Watermark = T("Container-Port", "Container port"), Width = 130 };
            var protocol = new ComboBox { ItemsSource = new[] { "tcp", "udp" }, SelectedIndex = value?.Protocol == "udp" ? 1 : 0, Width = 90 };
            AutomationProperties.SetName(hostIp, T("Adresse des Hosts", "Host address"));
            AutomationProperties.SetName(hostPort, T("Host-Port", "Host port"));
            AutomationProperties.SetName(containerPort, T("Container-Port", "Container port"));
            AutomationProperties.SetName(protocol, T("Protokoll", "Protocol"));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(hostIp);
            row.Children.Add(hostPort);
            row.Children.Add(new TextBlock { Text = "→", VerticalAlignment = VerticalAlignment.Center }.Themed("MatText.Muted"));
            row.Children.Add(containerPort);
            row.Children.Add(protocol);
            return new EditorRow<PortMapping>(row, () => new PortMapping
            {
                HostIp = hostIp.Text ?? "",
                HostPort = int.TryParse(hostPort.Text, out var parsedHost) ? parsedHost : (hostPort.Text ?? "").Trim().Length > 0 ? -1 : 0,
                ContainerPort = int.TryParse(containerPort.Text, out var parsedContainer) ? parsedContainer : (containerPort.Text ?? "").Trim().Length > 0 ? -1 : 0,
                Protocol = protocol.SelectedItem as string ?? "tcp",
            });
        });

    /// <summary>Volume or host folder → path in the container, read-only.</summary>
    public static RowsEditor<MountSpec> Mounts(IReadOnlyList<string> volumes) =>
        new(T("Volume hinzufügen", "Add volume"), value =>
        {
            var kind = new ComboBox { ItemsSource = new[] { "Volume", T("Ordner", "Folder") }, SelectedIndex = value?.Kind == MountKind.Bind ? 1 : 0, Width = 110 };
            var source = new AutoCompleteBox { Text = value?.Source ?? "", Watermark = T("Volume oder Ordner des Hosts", "Volume or host folder"), ItemsSource = volumes, MinimumPrefixLength = 0, FilterMode = AutoCompleteFilterMode.ContainsOrdinal };
            var target = new TextBox { Text = value?.Target ?? "", Watermark = T("/pfad/im/container", "/path/in/container"), FontFamily = MatTheme.MonoFont() };
            var readOnly = new CheckBox { Content = T("Nur lesen", "Read only"), IsChecked = value?.ReadOnly == true, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(kind, T("Art", "Kind"));
            AutomationProperties.SetName(source, T("Quelle", "Source"));
            AutomationProperties.SetName(target, T("Ziel im Container", "Target in the container"));
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,3*,Auto,3*,Auto"), ColumnSpacing = 8 };
            grid.Children.Add(kind);
            Grid.SetColumn(source, 1);
            grid.Children.Add(source);
            var arrow = new TextBlock { Text = "→", VerticalAlignment = VerticalAlignment.Center }.Themed("MatText.Muted");
            Grid.SetColumn(arrow, 2);
            grid.Children.Add(arrow);
            Grid.SetColumn(target, 3);
            grid.Children.Add(target);
            Grid.SetColumn(readOnly, 4);
            grid.Children.Add(readOnly);
            return new EditorRow<MountSpec>(grid, () => new MountSpec
            {
                Kind = kind.SelectedIndex == 1 ? MountKind.Bind : MountKind.Volume,
                Source = source.Text ?? "",
                Target = target.Text ?? "",
                ReadOnly = readOnly.IsChecked == true,
            });
        });
}
