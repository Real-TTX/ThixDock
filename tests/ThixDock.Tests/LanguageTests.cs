using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using ThixDock.Core.Business;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// ThixDock in English (MatDesign docs/LANGUAGES.md, section 6): every window of the snapshots (the setup, every page, detail, form and dialog of the main window, the
/// notification) is read as it is drawn for its picture, each tab of every tab control in it too, and shows no German text: no ä, ö, ü or ß and none of the German
/// words of <see cref="GermanWord"/>. The texts read are what a person reads or hears: the text of a text block, the content and header of a control, a watermark,
/// a tooltip, the name for a screen reader, the title, description, label and hint of MatDesktop's rows and fields. The sample world (the demo engine's containers,
/// images, volumes and networks, the sample connections, templates, stacks and registries) is data and stays as it is: <see cref="IsData"/>.
/// </summary>
public sealed partial class LanguageTests : IDisposable
{
    /// <summary>Texts that are German on purpose: the name of a language in itself.</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { "Deutsch" };

    private readonly TestData _data;

    public LanguageTests()
    {
        // English before the test data, so what the fresh data folder makes is made in the language of the program
        App.ApplyLanguage("en");
        _data = new TestData();
    }

    public void Dispose()
    {
        Snapshot.LookForTests = null;
        App.ApplyLanguage("de");
        _data.Dispose();
    }

    [GeneratedRegex(@"[äöüÄÖÜß]|\b(?:und|oder|nicht|kein|keine|keinen|mit|ohne|für|bei|auf|von|vom|zum|zur|der|die|das|den|dem|des|ist|sind|wird|werden|alle|Netzwerk|Netzwerke|Vorlage|Vorlagen|Verbindung|Verbindungen|Einstellungen|Allgemein|Erweitert|Umgebung|Zugang|Speichern|Zurück|Abbrechen|Schließen|Ordner|Datei|Dateien|Löschen|Anlegen|Starten|Stoppen|Gestoppt|Neu|Seite|Zeilen|Sekunden|Speicher|Wert|Quelle|Ziel|Einrichten|Entfernen|Strg|Uhr|Anmelden|Abmelden|Trennen)\b")]
    private static partial Regex GermanWord();

    [AvaloniaFact]
    public void Every_window_of_the_snapshots_speaks_english()
    {
        Assert.False(MatLanguage.IsGerman);
        var found = new SortedSet<string>(StringComparer.Ordinal);
        HashSet<string>? data = null;
        Snapshot.LookForTests = (topLevel, picture) =>
        {
            // the dark pictures show the same texts as the light ones
            if (picture.Contains("-dark", StringComparison.Ordinal))
            {
                return;
            }

            data ??= DataTexts();
            Look(topLevel, picture, data, found);
        };

        var folder = Path.Combine(_data.Folder, "snapshot");
        var samples = Directory.CreateDirectory(Path.Combine(_data.Folder, "samples")).FullName;
        Snapshot.Render(folder, samples);

        Assert.NotNull(data); // the snapshots showed windows
        Assert.True(found.Count == 0, "German texts in the English program:\n" + string.Join("\n", found));
    }

    [AvaloniaFact]
    public void The_setting_row_offers_the_system_deutsch_and_english_in_english()
    {
        var page = new SettingsPage();
        var row = page.FindControl<MatLanguageRow>("LanguageRow")!;
        Assert.Equal(["Deutsch", "English"], row.Choice.Items.OfType<MatLanguageChoice>().Skip(1).Select(choice => choice.Label));
        Assert.StartsWith("Like the system", row.Choice.Items.OfType<MatLanguageChoice>().First().Label, StringComparison.Ordinal);
    }

    /// <summary>The window as it is, then each other tab of every tab control in it (and back to the tab the picture shows).</summary>
    private static void Look(TopLevel topLevel, string picture, HashSet<string> data, SortedSet<string> found)
    {
        void Collect(string where)
        {
            foreach (var text in TextsOf(topLevel))
            {
                if (!Allowed.Contains(text) && !IsData(text, data) && GermanWord().IsMatch(text))
                {
                    found.Add($"{where}: {text}");
                }
            }
        }

        Collect(picture);
        foreach (var tabs in topLevel.GetVisualDescendants().OfType<TabControl>().Where(tabs => tabs.IsEffectivelyVisible).ToList())
        {
            var shown = tabs.SelectedIndex;
            for (var index = 0; index < tabs.ItemCount; index++)
            {
                if (index == shown || tabs.ContainerFromIndex(index) is TabItem { IsVisible: false })
                {
                    continue;
                }

                tabs.SelectedIndex = index;
                Settle(topLevel);
                Collect($"{picture}, tab {(tabs.ContainerFromIndex(index) as TabItem)?.Header ?? index}");
            }

            tabs.SelectedIndex = shown;
            Settle(topLevel);
        }
    }

    private static void Settle(TopLevel topLevel)
    {
        for (var round = 0; round < 6; round++)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        topLevel.UpdateLayout();
    }

    /// <summary>The names of the sample world (the demo engine's things, the sample connections, templates, stacks and registries): data, not texts of the program.</summary>
    private static HashSet<string> DataTexts()
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? part)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                return;
            }

            words.Add(part);
            foreach (var piece in part.Split('/', ' ', '.', '-', '_', ':', '(', ')', ','))
            {
                if (piece.Length > 2)
                {
                    words.Add(piece);
                }
            }
        }

        foreach (var connection in ConnectionService.List())
        {
            Add(connection.Name);
        }

        foreach (var template in TemplateService.List())
        {
            Add(template.Name);
            Add(template.Description);
        }

        foreach (var stack in StackService.List())
        {
            Add(stack.Name);
        }

        foreach (var registry in RegistryService.List())
        {
            Add(registry.Server);
            Add(registry.UserName);
            Add(registry.Description);
        }

        Task.Run(async () =>
        {
            foreach (var container in await ContainerService.ListAsync())
            {
                Add(container.Name);
            }

            foreach (var volume in await VolumeService.ListAsync())
            {
                Add(volume.Name);
            }

            foreach (var network in await NetworkService.ListAsync())
            {
                Add(network.Name);
            }
        }).GetAwaiter().GetResult();
        return words;
    }

    private static bool IsData(string text, HashSet<string> data) =>
        data.Contains(text) || GermanWord().Matches(text).All(match => data.Any(word => word.Contains(match.Value, StringComparison.Ordinal) && text.Contains(word, StringComparison.Ordinal)));

    /// <summary>What a person reads or hears in a window, as it is drawn now.</summary>
    private static IEnumerable<string> TextsOf(TopLevel topLevel)
    {
        var controls = topLevel.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible)
            .Concat(topLevel.GetLogicalDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible))
            .Distinct();
        foreach (var control in controls)
        {
            foreach (var text in TextsOf(control))
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    yield return text.Trim();
                }
            }
        }
    }

    private static IEnumerable<string?> TextsOf(Control control)
    {
        yield return AutomationProperties.GetName(control);
        yield return ToolTip.GetTip(control) as string;
        switch (control)
        {
            case TextBlock block:
                yield return block.Text;
                break;
            case TextBox box:
                yield return box.Watermark;
                break;
            case MatSettingRow row:
                yield return row.Title;
                yield return row.Description;
                break;
            case MatFormField field:
                yield return field.Label;
                yield return field.Hint;
                break;
            case Avalonia.Controls.Primitives.HeaderedContentControl headered:
                yield return headered.Header as string;
                yield return headered.Content as string;
                break;
            case ContentControl content:
                yield return content.Content as string;
                break;
        }
    }
}
