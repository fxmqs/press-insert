namespace PressInsert.App.Themes;

/// <summary>
/// User-selectable workspace layout mode persisted in SQLite settings (<c>ui_layout_mode</c>).
/// Default is <see cref="SingleColumn"/> ("原稿单栏"), toggleable live from the top-right hardware rocker switch.
/// </summary>
public enum AppLayoutMode
{
    SingleColumn = 0,
    TwoPaneSplit = 1,
}

public static class AppLayoutModeExtensions
{
    public const string SettingKey = "ui_layout_mode";

    public static string ToSettingValue(this AppLayoutMode mode) => mode switch
    {
        AppLayoutMode.TwoPaneSplit => "split",
        _ => "single",
    };

    public static AppLayoutMode ParseSetting(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "split" or "twopane" or "two-pane" or "two_pane" => AppLayoutMode.TwoPaneSplit,
        _ => AppLayoutMode.SingleColumn,
    };
}
