using System.Text.Json;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The install options of ThixDock (SETUP-08 of MatDesign) – one contract for every Thix app:
/// <list type="bullet">
/// <item><see cref="Config"/>: what the setup offers, from <c>installer.json</c> (embedded; CI puts the same file into the update
/// manifest as <c>"installer"</c>, where MatLauncher and ThixInstall read it).</item>
/// <item><see cref="Parse"/>: the command line of SETUP-05 – <c>--quiet</c> (install), <c>--update</c>, <c>--configure</c>
/// (only apply), <c>--uninstall</c>, <c>--start</c>, and the options <c>--desktop-shortcut=yes|no</c>, <c>--autostart=yes|no</c>,
/// <c>--automatic-updates=yes|no</c>, <c>--minimize-to-tray=yes|no</c>, <c>--file-types=.md,.txt|none|default</c>. A wrong value fails at once
/// (exit code 2).</item>
/// <item><see cref="Current"/> and <see cref="Apply"/>: what the installed app has, and making it so (shortcut, autostart,
/// automatic updates, "Anwendung ins Tray minimieren").</item>
/// </list>
/// ThixDock opens no files: its <c>fileTypes</c> are empty, so <c>--file-types</c> takes only <c>none</c> or <c>default</c>.
/// An app that offers file types associates them here (ThixFred: Platform/Windows/FileAssociations, Mac/MacFileAssociations).
/// </summary>
public static class InstallerOptions
{
    public const string QuietArgument = "--quiet";
    public const string UpdateArgument = UpdateService.WindowsUpdateArgument;
    public const string ConfigureArgument = "--configure";
    public const string UninstallArgument = "--uninstall";
    public const string StartArgument = "--start";
    public const string DesktopShortcutOption = "--desktop-shortcut";
    public const string AutostartOption = "--autostart";
    public const string AutomaticUpdatesOption = "--automatic-updates";
    public const string MinimizeToTrayOption = "--minimize-to-tray";
    public const string FileTypesOption = "--file-types";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static InstallerConfig? _config;

    /// <summary>What the setup of ThixDock offers (installer.json).</summary>
    public static InstallerConfig Config => _config ??= Load();

    /// <summary>The choices of a first install that is told nothing: the defaults of <see cref="Config"/>.</summary>
    public static InstallChoices Defaults => new(
        Config.DesktopShortcut?.Default ?? false,
        Config.Autostart?.Default ?? false,
        Config.AutomaticUpdates?.Default ?? false,
        Config.FileTypes.Where(type => type.Default).Select(type => type.Extension).ToList(),
        Config.MinimizeToTray?.Default ?? false);

    /// <summary>Another configuration (tests); null = installer.json again.</summary>
    public static void UseConfigForTests(InstallerConfig? config) => _config = config;

    /// <summary>
    /// Reads the setup part of a command line. Throws <see cref="BusinessException"/> for a value it does not know – a quiet
    /// install must not guess (SETUP-05). A bare "--autostart" (no "=") is the start at sign-in, not an option.
    /// </summary>
    public static SetupRequest Parse(IReadOnlyList<string> args)
    {
        var action = args.Contains(UninstallArgument) ? SetupAction.Uninstall
            : args.Contains(ConfigureArgument) ? SetupAction.Configure
            : args.Contains(UpdateArgument) ? SetupAction.Update
            : args.Contains(QuietArgument) ? SetupAction.Install
            : SetupAction.None;
        var choices = new InstallChoices();
        foreach (var arg in args)
        {
            var separator = arg.IndexOf('=', StringComparison.Ordinal);
            if (!arg.StartsWith("--", StringComparison.Ordinal) || separator < 0)
            {
                continue;
            }

            var (name, value) = (arg[..separator], arg[(separator + 1)..].Trim());
            choices = name switch
            {
                DesktopShortcutOption => choices with { DesktopShortcut = Switch(name, value, Config.DesktopShortcut) },
                AutostartOption => choices with { Autostart = Switch(name, value, Config.Autostart) },
                AutomaticUpdatesOption => choices with { AutomaticUpdates = Switch(name, value, Config.AutomaticUpdates) },
                MinimizeToTrayOption => choices with { MinimizeToTray = Switch(name, value, Config.MinimizeToTray) },
                FileTypesOption => choices with { FileTypes = FileTypes(value) },
                _ => throw new BusinessException(F("Unbekannte Option „{0}“. Möglich: {1}, {2}, {3}, {4}, {5}.", "Unknown option “{0}”. Possible: {1}, {2}, {3}, {4}, {5}.", name, DesktopShortcutOption, AutostartOption, AutomaticUpdatesOption, MinimizeToTrayOption, FileTypesOption)),
            };
        }

        if (action is SetupAction.None or SetupAction.Uninstall && choices != new InstallChoices())
        {
            throw new BusinessException(F("Optionen gelten nur mit {0}, {1} oder {2}.", "Options apply only with {0}, {1} or {2}.", QuietArgument, UpdateArgument, ConfigureArgument));
        }

        return new SetupRequest(action, choices, args.Contains(QuietArgument), args.Contains(StartArgument));
    }

    /// <summary>The arguments of SETUP-05 for these choices (what MatLauncher passes; tests and documentation).</summary>
    public static IReadOnlyList<string> ToArguments(InstallChoices choices)
    {
        var arguments = new List<string>();
        static string YesNo(bool value) => value ? "yes" : "no";
        if (choices.DesktopShortcut is { } shortcut)
        {
            arguments.Add($"{DesktopShortcutOption}={YesNo(shortcut)}");
        }

        if (choices.Autostart is { } autostart)
        {
            arguments.Add($"{AutostartOption}={YesNo(autostart)}");
        }

        if (choices.AutomaticUpdates is { } updates)
        {
            arguments.Add($"{AutomaticUpdatesOption}={YesNo(updates)}");
        }

        if (choices.MinimizeToTray is { } tray)
        {
            arguments.Add($"{MinimizeToTrayOption}={YesNo(tray)}");
        }

        if (choices.FileTypes is { } types)
        {
            arguments.Add($"{FileTypesOption}={(types.Count == 0 ? "none" : string.Join(',', types))}");
        }

        return arguments;
    }

    /// <summary>What the installed ThixDock has now (an update keeps it).</summary>
    public static InstallChoices Current() => new(
        OperatingSystem.IsWindows() && InstallService.HasDesktopShortcut,
        AutostartService.IsEnabled(),
        SettingsService.Get().InstallUpdatesAutomatically,
        [],
        SettingsService.Get().MinimizeToTray);

    /// <summary>
    /// Makes the choices so for the program <paramref name="executable"/> (the installed one). Only offered options are
    /// touched; a value of null stays as it is. Each step is reported to <paramref name="log"/>.
    /// <paramref name="isInstall"/>: the setup itself (install, update, the first start of a Mac bundle) – installing the user's own program
    /// writes its autostart whatever the policy says. Otherwise ("--configure" on an installed ThixDock) it is a change of the configuration:
    /// a configuration locked by policy (LockConfiguration) keeps its autostart and its automatic updates, and the log says why.
    /// </summary>
    public static void Apply(InstallChoices choices, string executable, Action<string> log, bool isInstall = false)
    {
        if (Config.DesktopShortcut is not null && choices.DesktopShortcut is { } shortcut && OperatingSystem.IsWindows())
        {
            InstallService.SetDesktopShortcut(shortcut);
            log(shortcut ? T("Desktop-Verknüpfung angelegt", "Desktop shortcut created") : T("Keine Desktop-Verknüpfung", "No desktop shortcut"));
        }

        if (Config.Autostart is not null && choices.Autostart is { } autostart)
        {
            ApplyAutostart(autostart, executable, log, isInstall);
        }

        if (Config.AutomaticUpdates is not null && choices.AutomaticUpdates is { } updates)
        {
            try
            {
                SettingsService.Update(settings => settings with { InstallUpdatesAutomatically = updates });
                log(updates ? T("Updates werden automatisch installiert", "Updates are installed automatically") : T("Updates werden nur angeboten", "Updates are only offered"));
            }
            catch (BusinessException exception)
            {
                // a configuration locked by policy keeps its value
                log(exception.Message);
            }
        }

        if (Config.MinimizeToTray is not null && choices.MinimizeToTray is { } tray)
        {
            try
            {
                SettingsService.Update(settings => settings with { MinimizeToTray = tray });
                log(tray ? T("Läuft nach dem Schließen im Tray weiter", "Keeps running in the tray after closing") : T("Kein Symbol im Tray, Schließen beendet", "No icon in the tray, closing quits"));
            }
            catch (BusinessException exception)
            {
                log(exception.Message);
            }
        }

        // the options of this installation are set: the first start of a Mac bundle leaves them as they are
        SettingsService.RememberInstallOptionsApplied();
    }

    /// <summary>
    /// macOS has no setup (the bundle is dragged into "Programme"): the first start of an installed bundle applies the defaults of
    /// installer.json once, as the Windows setup does. Started from the disk image or from a translocated copy it waits for the start
    /// from "Programme" – and the settings that run begins never count as an earlier installation.
    /// </summary>
    public static void ApplyOnFirstStart(string executable, Action<string> log)
    {
        if (OperatingSystem.IsMacOS())
        {
            ApplyOnFirstStartOfBundle(executable, log);
        }
    }

    /// <summary>The first start of the bundle <paramref name="executable"/> runs from (macOS; tests call it on every system).</summary>
    internal static void ApplyOnFirstStartOfBundle(string executable, Action<string> log)
    {
        if (MacAppBundle.BundleOf(executable) is not { } bundle)
        {
            return;
        }

        if (!MacAppBundle.IsInstalledLocation(bundle))
        {
            // a try from the disk image: what it saves (window size, menu, engine) is no reason to skip the defaults later
            SettingsService.RememberTrialRun();
            return;
        }

        ApplyDefaultsOnce(executable, log);
    }

    /// <summary>
    /// The defaults of installer.json, once per computer: a ThixDock that has run here before (its settings exist, and not only from a try
    /// out of the disk image) keeps what the user chose since, and only remembers that the options are set.
    /// </summary>
    internal static void ApplyDefaultsOnce(string executable, Action<string> log)
    {
        if (SettingsService.Get().InstallOptionsApplied)
        {
            return;
        }

        if (SettingsService.HasSavedSettings && !SettingsService.Get().CreatedByTrialRun)
        {
            SettingsService.RememberInstallOptionsApplied();
            return;
        }

        log(T("Erster Start: die Installationsoptionen werden übernommen", "First start: the install options are applied"));
        // a Mac has no desktop shortcut and ThixDock opens no files: autostart, automatic updates and "Anwendung ins Tray minimieren"
        Apply(Defaults with { DesktopShortcut = null, FileTypes = null }, executable, log, isInstall: true);
    }

    private static void ApplyAutostart(bool autostart, string executable, Action<string> log, bool isInstall)
    {
        try
        {
            if (autostart)
            {
                WriteOrEnable(executable, isInstall);
                log(!OperatingSystem.IsWindows() ? T("Startet bei der Anmeldung", "Starts at sign-in") : T("Autostart bei der Windows-Anmeldung eingerichtet", "Autostart at Windows sign-in set up"));
                return;
            }

            RemoveOrDisable(isInstall);
            log(T("Kein Autostart", "No autostart"));
        }
        catch (BusinessException exception)
        {
            // a configuration locked by policy keeps its autostart
            log(exception.Message);
        }
    }

    private static void WriteOrEnable(string executable, bool isInstall)
    {
        if (isInstall)
        {
            AutostartService.WriteEntry(executable);
            return;
        }

        AutostartService.Enable(executable);
    }

    private static void RemoveOrDisable(bool isInstall)
    {
        if (isInstall)
        {
            AutostartService.RemoveEntry();
            return;
        }

        AutostartService.Disable();
    }

    private static bool Switch(string name, string value, InstallerSwitch? offered)
    {
        if (offered is null)
        {
            throw new BusinessException(F("{0} bietet „{1}“ nicht an.", "{0} does not offer “{1}”.", AppInfo.ProductName, name));
        }

        return value.ToLowerInvariant() switch
        {
            "yes" or "true" or "1" or "ja" => true,
            "no" or "false" or "0" or "nein" => false,
            _ => throw new BusinessException(F("{0} erwartet yes oder no, nicht „{1}“.", "{0} expects yes or no, not “{1}”.", name, value)),
        };
    }

    private static IReadOnlyList<string> FileTypes(string value)
    {
        if (value.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return Defaults.FileTypes!;
        }

        if (value.Length == 0 || value.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var types = new List<string>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var extension = part.StartsWith('.') ? part : "." + part;
            var offered = Config.FileTypes.FirstOrDefault(type => type.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase))
                          ?? throw new BusinessException(Config.FileTypes.Count == 0
                              ? F("{0} verknüpft keine Dateitypen.", "{0} does not associate any file types.", AppInfo.ProductName)
                              : F("{0} verknüpft „{1}“ nicht. Möglich: {2}.", "{0} does not associate “{1}”. Possible: {2}.", AppInfo.ProductName, extension, string.Join(", ", Config.FileTypes.Select(type => type.Extension))));
            if (!types.Contains(offered.Extension))
            {
                types.Add(offered.Extension);
            }
        }

        return types;
    }

    private static InstallerConfig Load()
    {
        using var stream = typeof(InstallerOptions).Assembly.GetManifestResourceStream("installer.json")
                           ?? throw new InvalidOperationException("installer.json is not embedded");
        return JsonSerializer.Deserialize<InstallerConfig>(stream, JsonOptions) ?? new InstallerConfig();
    }
}
