using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace ThixDock.Core.Infrastructure;

/// <summary>
/// Keeps secrets (the device token of the cloud, the passwords of SMB shares) where only this user can read them: Windows DPAPI (the protected value lives in
/// settings.json), macOS Keychain (generic password "info.schmoldt.thixdock.cloud"). No secret ever goes into a log.
/// </summary>
internal static class TokenStore
{
    private const string KeychainService = "info.schmoldt.thixdock.cloud";
    private static readonly byte[] Entropy = "ThixDock.Cloud.DeviceToken"u8.ToArray();

    private static readonly Dictionary<string, string> TestTokens = [];
    private static bool _useTestStore;

    /// <summary>Stores the token; returns the value to keep in the settings (Windows) or an empty string (Keychain).</summary>
    public static string Save(string account, string token)
    {
        if (_useTestStore)
        {
            TestTokens[TestKey(account)] = token;
            return "test";
        }

        if (OperatingSystem.IsWindows())
        {
            return Convert.ToBase64String(Protect(token));
        }

        if (OperatingSystem.IsMacOS())
        {
            // never on the command line: every process of the computer can read the arguments of another one (ps)
            RunSecurityInteractive(KeychainAddCommand(account, token));
            return "";
        }

        if (OperatingSystem.IsLinux())
        {
            Business.LinuxApp.SaveSecret(KeychainService, account, token);
            return "";
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(token));
    }

    public static string? Read(string account, string protectedValue)
    {
        if (_useTestStore)
        {
            return TestTokens.GetValueOrDefault(TestKey(account));
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return protectedValue.Length == 0 ? null : Unprotect(Convert.FromBase64String(protectedValue));
            }

            if (OperatingSystem.IsMacOS())
            {
                var token = RunSecurity("find-generic-password", "-a", account, "-s", KeychainService, "-w").Trim();
                return token.Length == 0 ? null : token;
            }

            if (OperatingSystem.IsLinux())
            {
                return Business.LinuxApp.ReadSecret(KeychainService, account);
            }

            return protectedValue.Length == 0 ? null : Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException or IOException)
        {
            Log.Warning($"The device token could not be read: {exception.GetType().Name}");
            return null;
        }
    }

    /// <summary>Linux: the secret is there, but its keyring is closed (a computer that signs in without a password). Never asks.</summary>
    public static bool IsLocked(string account) => OperatingSystem.IsLinux() && !_useTestStore && Business.LinuxApp.IsSecretLocked(KeychainService, account);

    public static void Delete(string account)
    {
        if (_useTestStore)
        {
            TestTokens.Remove(TestKey(account));
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            Business.LinuxApp.DeleteSecret(KeychainService, account);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                RunSecurity("delete-generic-password", "-a", account, "-s", KeychainService);
            }
            catch (InvalidOperationException)
            {
                // not there
            }
        }
    }

    /// <summary>In the tests every data folder is a computer of its own: its tokens are its own, like the Keychain of each Mac.</summary>
    private static string TestKey(string account) => $"{AppPaths.DataDirectory}|{account}";

    internal static void UseMemoryForTests(bool enabled)
    {
        _useTestStore = enabled;
        TestTokens.Clear();
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(string token) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static string Unprotect(byte[] data) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser));

    /// <summary>
    /// The line "security -i" reads from its input to store <paramref name="secret"/> in the Keychain (replacing an older one). The secret goes
    /// hex-encoded (-X): only 0-9 and a-f, nothing in it can end the word or the line. A value with a control character (a line break would start
    /// a second security command) is refused – the account here, the secret too, as the Keychain would not give it back the same.
    /// </summary>
    internal static string KeychainAddCommand(string account, string secret)
    {
        EnsureNoControlCharacters(secret);
        return $"add-generic-password -U -a {QuoteForSecurity(account)} -s {QuoteForSecurity(KeychainService)} -X {Convert.ToHexStringLower(Encoding.UTF8.GetBytes(secret))}";
    }

    /// <summary>
    /// A word of a "security -i" line: in double quotes, a backslash and a double quote escaped with a backslash. A control character (line
    /// break, NUL, …) is refused: the line parser of security cannot carry it.
    /// </summary>
    internal static string QuoteForSecurity(string value)
    {
        EnsureNoControlCharacters(value);
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    /// <summary>True when <paramref name="value"/> holds a control character (line break, tab, NUL, …).</summary>
    internal static bool HasControlCharacters(string value) => value.Any(char.IsControl);

    private static void EnsureNoControlCharacters(string value)
    {
        if (HasControlCharacters(value))
        {
            // never the value itself in the message: it may be the secret
            throw new InvalidOperationException("The value cannot be stored in the Keychain (it contains a line break or another control character).");
        }
    }

    /// <summary>
    /// Runs one command of "security" in its interactive mode: the command (with the secret) goes through the standard input, so it never shows
    /// in the list of processes. In this mode security ends with 0 also when the command failed: its error output tells.
    /// </summary>
    private static void RunSecurityInteractive(string command)
    {
        var startInfo = new ProcessStartInfo("/usr/bin/security")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-i");

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("security could not be started");
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        process.StandardInput.WriteLine(command);
        process.StandardInput.Close(); // the end of the input ends the interactive mode
        process.WaitForExit();
        output.Wait();
        if (process.ExitCode != 0 || IsSecurityError(errors.Result))
        {
            // the command holds the secret: it is never part of the message
            throw new InvalidOperationException($"security add-generic-password failed ({process.ExitCode})");
        }
    }

    /// <summary>What security writes when a command failed ("security: SecKeychainItem…: …", "… error …").</summary>
    internal static bool IsSecurityError(string errorOutput) =>
        errorOutput.Contains("SecKeychain", StringComparison.Ordinal) || errorOutput.Contains("security:", StringComparison.Ordinal) ||
        errorOutput.Contains("error", StringComparison.OrdinalIgnoreCase);

    private static string RunSecurity(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("/usr/bin/security")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("security could not be started");
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"security {arguments[0]} failed ({process.ExitCode})");
        }

        return output;
    }
}
