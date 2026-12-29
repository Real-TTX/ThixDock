using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// Start at sign-in for the current user. The entry itself is the truth; the settings page shows what it finds.
///   Windows: a value in HKCU\...\Run (the setup writes the same value, uninstalling removes it).
///   macOS:   a LaunchAgent ~/Library/LaunchAgents/info.schmoldt.thixdock.plist (RunAtLoad).
/// </summary>
public static class AutostartService
{
    public const string StartupArgument = "--autostart";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ThixDock";
    private const string LaunchAgentLabel = "info.schmoldt.thixdock";

    /// <summary>The shell line of the LaunchAgent: start the program when it is there, else remove the LaunchAgent.</summary>
    internal const string StartOrRemoveLine = "if [ -x \"$1\" ]; then exec \"$1\" \"$2\"; fi; rm -f \"$3\"";

    private static string? _launchAgentFolderForTests;

    /// <summary>Not null: the entry lives only in memory (snapshots) and the system is never asked or changed.</summary>
    private static bool? _inMemoryEntry;

    /// <summary>The LaunchAgent file (macOS).</summary>
    public static string LaunchAgentFile => Path.Combine(
        _launchAgentFolderForTests ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents"),
        LaunchAgentLabel + ".plist");

    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    public static bool IsEnabled()
    {
        if (_inMemoryEntry is { } entry)
        {
            return entry;
        }

        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) is string command && command.Length > 0;
        }

        if (OperatingSystem.IsLinux())
        {
            return File.Exists(LinuxApp.AutostartFile(ValueName));
        }

        return OperatingSystem.IsMacOS() && File.Exists(LaunchAgentFile);
    }

    public static void Enable(string executablePath)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (OperatingSystem.IsMacOS() && MacAppBundle.BundleOf(executablePath) is { } bundle && !MacAppBundle.IsInstalledLocation(bundle))
        {
            throw new BusinessException(T("Zieh ThixDock zuerst in „Programme“ – vom Disk-Image aus startet es nicht bei der Anmeldung.", "Drag ThixDock to “Applications” first – from the disk image it does not start at sign-in."));
        }

        WriteEntry(executablePath);
    }

    /// <summary>
    /// At the start (macOS): a LaunchAgent written for another place of the bundle (moved, an older ThixDock) is written again for this one, so
    /// it starts the bundle that runs now. A bundle started from the disk image or from a translocated copy leaves it as it is.
    /// </summary>
    public static void RepairEntry(string executablePath)
    {
        if (_inMemoryEntry is null && OperatingSystem.IsMacOS())
        {
            RepairLaunchAgent(executablePath);
        }
    }

    internal static void RepairLaunchAgent(string executablePath)
    {
        if (!File.Exists(LaunchAgentFile) || MacAppBundle.BundleOf(executablePath) is not { } bundle || !MacAppBundle.IsInstalledLocation(bundle))
        {
            return;
        }

        var wanted = LaunchAgent(executablePath);
        if (File.ReadAllText(LaunchAgentFile) != wanted)
        {
            File.WriteAllText(LaunchAgentFile, wanted);
        }
    }

    public static void Disable()
    {
        AccessPolicy.EnsureConfigurationEditable();
        RemoveEntry();
    }

    /// <summary>For the setup: installing and uninstalling the user's own program is not a configuration change.</summary>
    internal static void WriteEntry(string executablePath)
    {
        if (_inMemoryEntry is not null)
        {
            _inMemoryEntry = true;
        }
        else if (OperatingSystem.IsWindows())
        {
            WriteRunValue(executablePath);
        }
        else if (OperatingSystem.IsLinux())
        {
            LinuxApp.WriteAutostart(ValueName, executablePath, StartupArgument);
        }
        else if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LaunchAgentFile)!);
            File.WriteAllText(LaunchAgentFile, LaunchAgent(executablePath));
        }
    }

    internal static void RemoveEntry()
    {
        if (_inMemoryEntry is not null)
        {
            _inMemoryEntry = false;
        }
        else if (OperatingSystem.IsWindows())
        {
            RemoveRunValue();
        }
        else if (OperatingSystem.IsLinux())
        {
            LinuxApp.RemoveAutostart(ValueName);
        }
        else if (File.Exists(LaunchAgentFile))
        {
            File.Delete(LaunchAgentFile);
        }
    }

    /// <summary>
    /// launchd starts the program at sign-in; it does not restart it when the user ends it (no KeepAlive). A short shell line starts it: when the
    /// bundle is gone (moved to the bin, the only way to remove an app on a Mac) it starts nothing and removes the LaunchAgent itself, so launchd
    /// never again tries to start a program that is not there. The paths are arguments of the line ($1 program, $2 argument, $3 this file), never
    /// part of it: no quoting of a path can go wrong.
    /// </summary>
    internal static string LaunchAgent(string executablePath) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key>
          <string>{LaunchAgentLabel}</string>
          <key>AssociatedBundleIdentifiers</key>
          <string>{LaunchAgentLabel}</string>
          <key>ProgramArguments</key>
          <array>
            <string>/bin/sh</string>
            <string>-c</string>
            <string>{StartOrRemoveLine}</string>
            <string>{AppInfo.ProductName}</string>
            <string>{SecurityElement.Escape(executablePath)}</string>
            <string>{StartupArgument}</string>
            <string>{SecurityElement.Escape(LaunchAgentFile)}</string>
          </array>
          <key>RunAtLoad</key>
          <true/>
          <key>ProcessType</key>
          <string>Interactive</string>
        </dict>
        </plist>

        """;

    internal static void UseLaunchAgentFolderForTests(string? folder) => _launchAgentFolderForTests = folder;

    /// <summary>Keeps the entry in memory, starting as <paramref name="enabled"/>; null = the real entry again.</summary>
    internal static void UseInMemoryEntry(bool? enabled) => _inMemoryEntry = enabled;

    [SupportedOSPlatform("windows")]
    private static void WriteRunValue(string executablePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        key.SetValue(ValueName, $"\"{executablePath}\" {StartupArgument}");
    }

    [SupportedOSPlatform("windows")]
    private static void RemoveRunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
