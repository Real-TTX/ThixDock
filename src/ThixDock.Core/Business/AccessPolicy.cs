using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The permission checks of the business layer. Every service calls them itself before it changes something, whatever
/// the UI shows or hides.
///
/// An administrator can restrict ThixDock with machine policies (value 1 / true):
///   Windows: HKLM\SOFTWARE\Policies\ThixDock (DWORD)
///   macOS:   a configuration profile for the domain info.schmoldt.thixdock (/Library/Managed Preferences)
/// Policies:
///   LockConfiguration   the settings are read-only (the engines stay usable)
///   DisableCloud        no connection to MatCloud (nothing leaves the computer)
///   DisableUpdates      no update check, no update installation
///   ReadOnlyEngines     ThixDock only looks: no container, image, volume, network or stack is started, stopped, created or removed
///   DisableRemoteEngines  only the engines of this computer: no saved connections to other computers
///   DisableEngineSetup  the ThixDock engine is not set up, removed or changed by ThixDock (an administrator provides the engine)
/// </summary>
public static class AccessPolicy
{
    public const string MacPolicyDomain = "info.schmoldt.thixdock";

    private const string PolicyKeyPath = @"SOFTWARE\Policies\ThixDock";

    private static readonly string MacPolicyFile = $"/Library/Managed Preferences/{MacPolicyDomain}.plist";

    private static Func<string, bool> _readPolicy = ReadMachinePolicy;

    private static (DateTime Written, Dictionary<string, bool> Values) _macPolicies = (DateTime.MinValue, []);

    public static bool IsConfigurationLocked => _readPolicy("LockConfiguration");

    public static bool IsCloudDisabled => _readPolicy("DisableCloud");

    public static bool AreUpdatesDisabled => _readPolicy("DisableUpdates");

    public static bool AreEnginesReadOnly => _readPolicy("ReadOnlyEngines");

    public static bool AreRemoteEnginesDisabled => _readPolicy("DisableRemoteEngines");

    public static bool IsEngineSetupDisabled => _readPolicy("DisableEngineSetup");

    public static void EnsureConfigurationEditable()
    {
        if (IsConfigurationLocked)
        {
            throw new BusinessException(T("Die Einstellungen wurden von einem Administrator gesperrt (Richtlinie LockConfiguration).", "The settings have been locked by an administrator (policy LockConfiguration)."));
        }
    }

    public static void EnsureCloudAllowed()
    {
        if (IsCloudDisabled)
        {
            throw new BusinessException(T("Die Cloud-Synchronisierung wurde von einem Administrator deaktiviert (Richtlinie DisableCloud).", "Cloud sync has been turned off by an administrator (policy DisableCloud)."));
        }
    }

    public static void EnsureUpdatesAllowed()
    {
        if (AreUpdatesDisabled)
        {
            throw new BusinessException(T("Updates wurden von einem Administrator deaktiviert (Richtlinie DisableUpdates).", "Updates have been turned off by an administrator (policy DisableUpdates)."));
        }
    }

    public static void EnsureRemoteEnginesAllowed()
    {
        if (AreRemoteEnginesDisabled)
        {
            throw new BusinessException(T("Verbindungen zu anderen Computern wurden von einem Administrator deaktiviert (Richtlinie DisableRemoteEngines).", "Connections to other computers have been turned off by an administrator (policy DisableRemoteEngines)."));
        }
    }

    public static void EnsureEngineSetupAllowed()
    {
        if (IsEngineSetupDisabled)
        {
            throw new BusinessException(T("Die ThixDock-Engine wird von einem Administrator verwaltet (Richtlinie DisableEngineSetup).", "The ThixDock engine is managed by an administrator (policy DisableEngineSetup)."));
        }
    }

    /// <summary>
    /// Whether a person may start, stop or restart the ThixDock engine (and change its configuration, which restarts it): not when an
    /// administrator provides the engine (DisableEngineSetup), and not when ThixDock only looks (ReadOnlyEngines) – stopping dockerd stops
    /// every container in it.
    /// </summary>
    public static bool CanStartStopEngine => !IsEngineSetupDisabled && !AreEnginesReadOnly;

    public static void EnsureEngineStartStopAllowed()
    {
        EnsureEngineSetupAllowed();
        if (AreEnginesReadOnly)
        {
            throw new BusinessException(T("Änderungen an Engines wurden von einem Administrator gesperrt (Richtlinie ReadOnlyEngines): die ThixDock-Engine wird nicht gestartet oder gestoppt.", "Changes to engines have been locked by an administrator (policy ReadOnlyEngines): the ThixDock engine is not started or stopped."));
        }
    }

    /// <summary>Tests replace the registry with their own answers.</summary>
    internal static void UsePolicyReaderForTests(Func<string, bool>? reader) => _readPolicy = reader ?? ReadMachinePolicy;

    private static bool ReadMachinePolicy(string name)
    {
        if (OperatingSystem.IsWindows())
        {
            return ReadWindowsPolicy(name);
        }

        return OperatingSystem.IsMacOS() && ReadMacPolicies().GetValueOrDefault(name);
    }

    [SupportedOSPlatform("windows")]
    private static bool ReadWindowsPolicy(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(PolicyKeyPath);
        return key?.GetValue(name) is int value && value == 1;
    }

    /// <summary>The managed preferences are a (binary) plist; plutil turns it into JSON. Read again only after a change.</summary>
    private static Dictionary<string, bool> ReadMacPolicies()
    {
        var written = File.Exists(MacPolicyFile) ? File.GetLastWriteTimeUtc(MacPolicyFile) : DateTime.MinValue;
        if (written == _macPolicies.Written)
        {
            return _macPolicies.Values;
        }

        var values = new Dictionary<string, bool>();
        if (written != DateTime.MinValue)
        {
            try
            {
                var startInfo = new ProcessStartInfo("/usr/bin/plutil") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var argument in new[] { "-convert", "json", "-o", "-", MacPolicyFile })
                {
                    startInfo.ArgumentList.Add(argument);
                }

                using var process = Process.Start(startInfo)!;
                var json = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                using var document = JsonDocument.Parse(json);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    values[property.Name] = property.Value.ValueKind == JsonValueKind.True ||
                                            (property.Value.ValueKind == JsonValueKind.Number && property.Value.GetInt32() == 1);
                }
            }
            catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Log.Warning($"Could not read the policies in {MacPolicyFile}: {exception.Message}");
            }
        }

        _macPolicies = (written, values);
        return values;
    }
}
