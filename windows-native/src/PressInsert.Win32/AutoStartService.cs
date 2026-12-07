using Microsoft.Win32;
using PressInsert.Core.Contracts;

namespace PressInsert.Win32;

/// <summary>
/// Manages per-user Windows login auto-start via <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>.
/// Writes <c>"&lt;exe&gt;" --autostart</c> so login launches can honor <c>StartMinimized</c> while
/// manual user launches (Desktop / Start Menu shortcuts) always present the main window immediately.
/// </summary>
public sealed class AutoStartService : IAutoStartService
{
    public const string DefaultRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "PressInsertNative";
    public const string AutoStartArgument = "--autostart";
    public const string MinimizedArgument = "--minimized";

    private readonly string _runSubKey;
    private readonly string _valueName;

    public AutoStartService(string? valueName = null, string? registrySubKey = null)
    {
        _valueName = string.IsNullOrWhiteSpace(valueName) ? DefaultValueName : valueName.Trim();
        _runSubKey = string.IsNullOrWhiteSpace(registrySubKey) ? DefaultRunSubKey : registrySubKey.Trim();
    }

    public bool IsEnabled()
    {
        string? raw = GetRegisteredCommand();
        return !string.IsNullOrWhiteSpace(TryExtractExecutablePath(raw));
    }

    /// <summary>
    /// Returns the raw command string stored in the Windows Run key, or <c>null</c> if absent.
    /// Compatible with both legacy (<c>"&lt;exe&gt;"</c>) and current (<c>"&lt;exe&gt;" --autostart</c>) entries.
    /// </summary>
    public string? GetRegisteredCommand()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(_runSubKey, writable: false);
        return key?.GetValue(_valueName) as string;
    }

    public void SetEnabled(bool enabled, string? executablePath = null)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(_runSubKey, writable: true)
            ?? throw new InvalidOperationException($"Unable to open HKCU\\{_runSubKey} for writing.");

        if (!enabled)
        {
            key.DeleteValue(_valueName, throwOnMissingValue: false);
            return;
        }

        string resolvedPath = string.IsNullOrWhiteSpace(executablePath)
            ? (Environment.ProcessPath ?? throw new InvalidOperationException("Unable to determine current executable path."))
            : executablePath.Trim();

        string command = BuildRunCommand(resolvedPath);
        key.SetValue(_valueName, command, RegistryValueKind.String);
    }

    /// <summary>
    /// Formats a clean idempotent Windows Run registry command: <c>"&lt;exe&gt;" --autostart</c>.
    /// </summary>
    public static string BuildRunCommand(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));
        }

        string cleanExe = TryExtractExecutablePath(executablePath) ?? executablePath.Trim().Trim('"');
        return $"\"{cleanExe}\" {AutoStartArgument}";
    }

    /// <summary>
    /// Extracts the executable path from either a quoted (<c>"C:\...\PressInsert.exe" --autostart</c>)
    /// or unquoted (<c>C:\...\PressInsert.exe --autostart</c>) Run registry command string.
    /// </summary>
    public static string? TryExtractExecutablePath(string? registryCommand)
    {
        if (string.IsNullOrWhiteSpace(registryCommand))
        {
            return null;
        }

        string trimmed = registryCommand.Trim();
        if (trimmed.StartsWith('"'))
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote > 1)
            {
                string inside = trimmed[1..closingQuote].Trim();
                return string.IsNullOrWhiteSpace(inside) ? null : inside;
            }
            string fallback = trimmed.Trim('"').Trim();
            return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
        }

        int argIndex = trimmed.IndexOf(" --", StringComparison.Ordinal);
        if (argIndex > 0)
        {
            trimmed = trimmed[..argIndex].Trim();
        }

        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// Returns <c>true</c> if the command-line arguments include <c>--autostart</c>.
    /// </summary>
    public static bool HasAutoStartFlag(IEnumerable<string>? args) =>
        args is not null && args.Any(static a =>
            string.Equals(a?.Trim(), AutoStartArgument, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns <c>true</c> if the raw Run command string includes <c>--autostart</c>.
    /// </summary>
    public static bool HasAutoStartFlag(string? registryCommand)
    {
        if (string.IsNullOrWhiteSpace(registryCommand))
        {
            return false;
        }

        string trimmed = registryCommand.Trim();
        string tail = trimmed;
        if (trimmed.StartsWith('"'))
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            tail = closingQuote > 0 ? trimmed[(closingQuote + 1)..] : string.Empty;
        }

        string[] tokens = tail.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return HasAutoStartFlag(tokens);
    }

    /// <summary>
    /// Returns <c>true</c> if the command-line arguments include <c>--minimized</c>.
    /// </summary>
    public static bool HasMinimizedFlag(IEnumerable<string>? args) =>
        args is not null && args.Any(static a =>
            string.Equals(a?.Trim(), MinimizedArgument, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Determines whether the application should start hidden in the tray.
    /// Manual double-clicks (no flags) always return <c>false</c>; only <c>--minimized</c>
    /// or <c>--autostart</c> combined with <paramref name="startMinimizedSetting"/> returns <c>true</c>.
    /// </summary>
    public static bool ShouldStartMinimized(IEnumerable<string>? args, bool startMinimizedSetting) =>
        HasMinimizedFlag(args) || (HasAutoStartFlag(args) && startMinimizedSetting);
}
