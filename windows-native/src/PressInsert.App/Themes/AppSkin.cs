namespace PressInsert.App.Themes;

/// <summary>
/// Selectable visual skin systems for PressInsert Windows Native.
/// Each skin provides dedicated Light and Dark palettes plus structural geometry/style overrides
/// hot-swappable at runtime with zero restart.
/// </summary>
public enum AppSkin
{
    Original = 0,
    Juice1 = 1,
    Gestalt = 2,
}

public static class AppSkinExtensions
{
    public const string SettingKey = "ui_skin";

    public static string ToSettingValue(this AppSkin skin) => skin switch
    {
        AppSkin.Juice1 => "juice1",
        AppSkin.Gestalt => "gestalt",
        _ => "original",
    };

    public static AppSkin ParseSetting(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "juice1" or "juice-1" or "juice" => AppSkin.Juice1,
        "gestalt" => AppSkin.Gestalt,
        _ => AppSkin.Original,
    };

    public static string ToFolderName(this AppSkin skin) => skin switch
    {
        AppSkin.Juice1 => "Juice1",
        AppSkin.Gestalt => "Gestalt",
        _ => "Original",
    };
}
