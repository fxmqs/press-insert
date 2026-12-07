using PressInsert.Win32;

namespace PressInsert.App.Services;

/// <summary>
/// Parses PressInsert CLI startup arguments and delegates silent-launch gating to
/// <see cref="AutoStartService.ShouldStartMinimized"/> so manual launches ALWAYS show MainWindow.
/// </summary>
public sealed record StartupOptions(
    bool IsAutoStartLaunch,
    bool IsExplicitMinimized)
{
    public const string AutoStartArgument = AutoStartService.AutoStartArgument;
    public const string MinimizedArgument = AutoStartService.MinimizedArgument;

    public static StartupOptions Parse(string[]? args) =>
        new(
            IsAutoStartLaunch: AutoStartService.HasAutoStartFlag(args),
            IsExplicitMinimized: AutoStartService.HasMinimizedFlag(args));

    public bool ShouldStartMinimized(bool startMinimizedSetting) =>
        IsExplicitMinimized || (IsAutoStartLaunch && startMinimizedSetting);

    public static bool ShouldStartMinimized(string[]? args, bool startMinimizedSetting) =>
        AutoStartService.ShouldStartMinimized(args, startMinimizedSetting);
}
