namespace ThixDock.Core.Infrastructure;

/// <summary>
/// Where ThixDock keeps its files. Program files and user data are separate: updates and uninstalling never touch the
/// user data unless the user decides so. The saved connections, registries, templates and stacks live in dock.db.
///   Windows: %LocalAppData%\ThixDock (database, settings, updates, logs, the disk of the ThixDock engine, the folders of the stacks)
///   macOS:   ~/Library/Application Support/ThixDock
/// </summary>
public static class AppPaths
{
    /// <summary>Developers can point ThixDock to a separate folder (sample data, screenshots) with this variable.</summary>
    public const string DataDirectoryVariable = "THIXDOCK_DATA_DIR";

    private static string? _dataDirectoryOverride = NullIfEmpty(Environment.GetEnvironmentVariable(DataDirectoryVariable));

    public static string DataDirectory => _dataDirectoryOverride ?? Path.Combine(UserFolder(), AppInfo.ProductName);

    /// <summary>Connections, registries, templates and stacks (SQLite).</summary>
    public static string DatabaseFile => Path.Combine(DataDirectory, "dock.db");

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public static string UpdateDirectory => Path.Combine(DataDirectory, "updates");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>The ThixDock engine on Windows: the disk of its WSL distribution and the downloaded root file system.</summary>
    public static string EngineDirectory => Path.Combine(DataDirectory, "engine");

    /// <summary>The working folders of the stacks (compose.yaml and .env as the compose program reads them).</summary>
    public static string StacksDirectory => Path.Combine(DataDirectory, "stacks");

    /// <summary>True when a developer or a test pointed ThixDock to its own folder: it is then its own instance.</summary>
    public static bool HasOverride => _dataDirectoryOverride is not null;

    /// <summary>Tests use a temporary folder.</summary>
    internal static void UseDirectoryForTests(string? directory) => _dataDirectoryOverride = directory;

    private static string UserFolder() => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
