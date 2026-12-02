using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace ThixDock.Controls;

/// <summary>The system's dialogs to save a file and to choose files, as paths of this computer (null or empty: cancelled).</summary>
public static class FileDialogs
{
    /// <summary>Tests answer the dialogs: ("save" or "open", the suggested name) → the paths chosen (empty: cancelled).</summary>
    internal static Func<string, string, IReadOnlyList<string>>? AnswerForTests { get; set; }

    /// <summary>"Speichern unter": the path chosen, or null.</summary>
    public static async Task<string?> SaveAsync(Control owner, string title, string suggestedName, string typeName, params string[] patterns)
    {
        if (AnswerForTests is { } answer)
        {
            return answer("save", suggestedName).FirstOrDefault();
        }

        if (TopLevel.GetTopLevel(owner)?.StorageProvider is not { CanSave: true } storage)
        {
            return null;
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(typeName) { Patterns = patterns.Length > 0 ? patterns : ["*"] }],
        });
        return file?.TryGetLocalPath();
    }

    /// <summary>"Öffnen": the files chosen (several when <paramref name="allowMultiple"/>), or none.</summary>
    public static async Task<IReadOnlyList<string>> OpenAsync(Control owner, string title, bool allowMultiple, string? typeName = null, params string[] patterns)
    {
        if (AnswerForTests is { } answer)
        {
            return answer("open", "");
        }

        if (TopLevel.GetTopLevel(owner)?.StorageProvider is not { CanOpen: true } storage)
        {
            return [];
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = allowMultiple,
            FileTypeFilter = typeName is null ? null : [new FilePickerFileType(typeName) { Patterns = patterns }],
        });
        return files.Select(file => file.TryGetLocalPath()).OfType<string>().ToList();
    }
}
