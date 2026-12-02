using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ThixDock.Core.Infrastructure;

/// <summary>
/// Windows: the PATH of the user (HKCU\Environment\Path) – a folder added or removed, the kind of the value kept (REG_EXPAND_SZ stays one, %VARIABLES%
/// stay unexpanded), then every program is told (WM_SETTINGCHANGE "Environment"): a terminal opened afterwards finds the programs of the folder.
/// Tests replace the registry with <see cref="ForTests"/>.
/// </summary>
internal static class UserPath
{
    private const string EnvironmentKey = "Environment";
    private const string ValueName = "Path";

    /// <summary>Tests: the user PATH in memory (and how often the change was announced) instead of the registry.</summary>
    internal static FakeUserPath? ForTests { get; set; }

    /// <summary>Adds the folder at the end of the user PATH (nothing when it is there already).</summary>
    public static void AddFolder(string folder)
    {
        if (WithFolder(Read(), folder) is { } changed)
        {
            Write(changed);
        }
    }

    /// <summary>Removes the folder from the user PATH (nothing when it is not there).</summary>
    public static void RemoveFolder(string folder)
    {
        if (WithoutFolder(Read(), folder) is { } changed)
        {
            Write(changed);
        }
    }

    /// <summary>Whether the user PATH names the folder.</summary>
    public static bool Contains(string folder) => Entries(Read()).Any(entry => SameFolder(entry, folder));

    /// <summary>The PATH with the folder at its end, or null when it is in it already.</summary>
    internal static string? WithFolder(string? path, string folder)
    {
        var entries = Entries(path);
        if (entries.Any(entry => SameFolder(entry, folder)))
        {
            return null;
        }

        return string.Join(';', [.. entries, folder]);
    }

    /// <summary>The PATH without the folder (every spelling of it), or null when it is not in it.</summary>
    internal static string? WithoutFolder(string? path, string folder)
    {
        var entries = Entries(path);
        var kept = entries.Where(entry => !SameFolder(entry, folder)).ToList();
        return kept.Count == entries.Count ? null : string.Join(';', kept);
    }

    private static List<string> Entries(string? path) =>
        [.. (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry.Trim()).Where(entry => entry.Length > 0)];

    private static bool SameFolder(string entry, string folder) =>
        string.Equals(Normalize(entry), Normalize(folder), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string folder) => Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"')).TrimEnd('\\', '/');

    private static string? Read()
    {
        if (ForTests is { } fake)
        {
            return fake.Value;
        }

        return OperatingSystem.IsWindows() ? ReadRegistry() : null;
    }

    private static void Write(string value)
    {
        if (ForTests is { } fake)
        {
            fake.Value = value;
            fake.Announcements++;
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WriteRegistry(value);
        Announce();
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadRegistry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(EnvironmentKey);
        return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    [SupportedOSPlatform("windows")]
    private static void WriteRegistry(string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(EnvironmentKey);
        var kind = key.GetValue(ValueName) is null ? RegistryValueKind.ExpandString : key.GetValueKind(ValueName);
        key.SetValue(ValueName, value, kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
    }

    /// <summary>Explorer and the programs it starts read the environment again (at most five seconds for a program that hangs).</summary>
    private static void Announce()
    {
        const int broadcast = 0xFFFF;
        const int settingChange = 0x001A;
        const int abortIfHung = 0x0002;
        _ = SendMessageTimeout(broadcast, settingChange, IntPtr.Zero, EnvironmentKey, abortIfHung, 5000, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(nint window, int message, IntPtr wParam, string lParam, int flags, int timeout, out IntPtr result);
}

/// <summary>Tests: the user PATH in memory.</summary>
internal sealed class FakeUserPath(string? value)
{
    public string? Value { get; set; } = value;

    public int Announcements { get; set; }
}
