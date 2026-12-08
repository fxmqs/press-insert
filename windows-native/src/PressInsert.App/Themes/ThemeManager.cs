using System.Windows;
using Microsoft.Win32;
using PressInsert.App.Services;
using PressInsert.Core.Contracts;
using AppThemeMode = PressInsert.Core.Contracts.ThemeMode;
using WpfThemeMode = System.Windows.ThemeMode;

namespace PressInsert.App.Themes;

/// <summary>
/// Synchronizes PressInsert theme selection (<see cref="AppThemeMode"/>: System / Light / Dark)
/// and visual skin (<see cref="AppSkin"/>: Original / Juice-1 / Gestalt) across .NET 10 WPF Fluent
/// <see cref="WpfThemeMode"/>, skin color/style resource dictionaries, and Win32 DWM window chrome.
/// </summary>
public sealed class ThemeManager : IDisposable
{
    private readonly IDwmHelper _dwmHelper;
    private readonly AppLogger _logger;
    private ResourceDictionary? _activeThemeDictionary;
    private ResourceDictionary? _activeSkinStylesDictionary;
    private bool _disposed;

    public ThemeManager(IDwmHelper dwmHelper, AppLogger logger)
    {
        _dwmHelper = dwmHelper;
        _logger = logger;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
    }

    public AppThemeMode CurrentMode { get; private set; } = AppThemeMode.System;

    public AppSkin CurrentSkin { get; private set; } = AppSkin.Original;

    public bool IsDarkEffective { get; private set; }

    public event EventHandler<bool>? EffectiveThemeChanged;

    public event EventHandler<AppSkin>? EffectiveSkinChanged;

    public void Apply(AppThemeMode mode, AppSkin skin)
    {
        var skinChanged = CurrentSkin != skin;
        CurrentMode = mode;
        CurrentSkin = skin;

        var isDark = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => DetectWindowsDarkTheme(),
        };

        IsDarkEffective = isDark;
        ApplyWpfThemeAndSkin(mode, isDark, skin);
        ApplyToAllOpenWindows();
        EffectiveThemeChanged?.Invoke(this, isDark);
        if (skinChanged)
        {
            EffectiveSkinChanged?.Invoke(this, skin);
        }
    }

    public void ApplyTheme(AppThemeMode mode) => Apply(mode, CurrentSkin);

    public void ApplySkin(AppSkin skin) => Apply(CurrentMode, skin);

    public AppThemeMode CycleTheme()
    {
        var next = CurrentMode switch
        {
            AppThemeMode.System => AppThemeMode.Light,
            AppThemeMode.Light => AppThemeMode.Dark,
            _ => AppThemeMode.System,
        };
        ApplyTheme(next);
        return next;
    }

    public AppSkin CycleSkin()
    {
        var next = CurrentSkin switch
        {
            AppSkin.Original => AppSkin.Juice1,
            AppSkin.Juice1 => AppSkin.Gestalt,
            _ => AppSkin.Original,
        };
        ApplySkin(next);
        return next;
    }

    public void ApplyToWindow(Window window, bool enableMica = true, bool roundedCorners = true)
    {
        if (window is null) return;
        var hwnd = WindowGeometryHelper.GetHandle(window);
        if (hwnd == nint.Zero)
        {
            window.SourceInitialized += OnWindowSourceInitialized;
            return;
        }

        ApplyDwmSafe(hwnd, enableMica, roundedCorners);

        void OnWindowSourceInitialized(object? sender, EventArgs e)
        {
            window.SourceInitialized -= OnWindowSourceInitialized;
            var handle = WindowGeometryHelper.GetHandle(window);
            if (handle != nint.Zero)
            {
                ApplyDwmSafe(handle, enableMica, roundedCorners);
            }
        }
    }

    private void ApplyWpfThemeAndSkin(AppThemeMode mode, bool isDark, AppSkin skin)
    {
        var app = Application.Current;
        if (app is null) return;

        try
        {
#pragma warning disable WPF0001
            // Lock Fluent ThemeMode to the resolved effective dark/light state so system popups
            // and scrollbars never diverge from PressInsert's active palette.
            _ = mode;
            app.ThemeMode = isDark ? WpfThemeMode.Dark : WpfThemeMode.Light;
#pragma warning restore WPF0001
        }
        catch (Exception ex)
        {
            _logger.Warn("Theme", $"Failed to set WPF Fluent ThemeMode ({ex.GetType().Name}).");
        }

        var folder = skin.ToFolderName();
        var paletteUri = $"Themes/Skins/{folder}/{(isDark ? "DarkTheme.xaml" : "LightTheme.xaml")}";
        var stylesUri = $"Themes/Skins/{folder}/SkinStyles.xaml";

        var merged = app.Resources.MergedDictionaries;

        var newPalette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/PressInsert;component/{paletteUri}", UriKind.Absolute),
        };
        ReplaceMergedDictionary(
            merged,
            ref _activeThemeDictionary,
            newPalette,
            d => d.Source?.OriginalString.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase) == true ||
                 d.Source?.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) == true,
            fallbackInsertIndex: 0);

        var newSkinStyles = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/PressInsert;component/{stylesUri}", UriKind.Absolute),
        };
        var styleInsertIndex = Math.Min(2, merged.Count);
        ReplaceMergedDictionary(
            merged,
            ref _activeSkinStylesDictionary,
            newSkinStyles,
            d => d.Source?.OriginalString.Contains("SkinStyles.xaml", StringComparison.OrdinalIgnoreCase) == true,
            fallbackInsertIndex: styleInsertIndex);
    }

    private static void ReplaceMergedDictionary(
        System.Collections.ObjectModel.Collection<ResourceDictionary> merged,
        ref ResourceDictionary? tracked,
        ResourceDictionary replacement,
        Func<ResourceDictionary, bool> matcher,
        int fallbackInsertIndex)
    {
        var existing = tracked ?? merged.FirstOrDefault(matcher);
        if (existing is not null)
        {
            var idx = merged.IndexOf(existing);
            if (idx >= 0)
            {
                merged[idx] = replacement;
            }
            else
            {
                merged.Insert(Math.Clamp(fallbackInsertIndex, 0, merged.Count), replacement);
            }
        }
        else
        {
            merged.Insert(Math.Clamp(fallbackInsertIndex, 0, merged.Count), replacement);
        }

        tracked = replacement;
    }

    private void ApplyToAllOpenWindows()
    {
        var app = Application.Current;
        if (app is null) return;

        foreach (Window win in app.Windows)
        {
            var hwnd = WindowGeometryHelper.GetHandle(win);
            if (hwnd != nint.Zero)
            {
                ApplyDwmSafe(hwnd, enableMica: !win.AllowsTransparency, roundedCorners: true);
            }
        }
    }

    private void ApplyDwmSafe(nint hwnd, bool enableMica, bool roundedCorners)
    {
        try
        {
            _dwmHelper.ApplyWindowChrome(hwnd, IsDarkEffective, enableMica, roundedCorners);
            _dwmHelper.ApplyImmersiveDarkMode(hwnd, IsDarkEffective);
        }
        catch (Exception ex)
        {
            _logger.Warn("Theme", $"DWM chrome update skipped ({ex.GetType().Name}).");
        }
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed || CurrentMode != AppThemeMode.System) return;
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.HasShutdownStarted)
            {
                _ = dispatcher.BeginInvoke(() => ApplyTheme(AppThemeMode.System));
            }
        }
    }

    public static bool DetectWindowsDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return value == 0;
            }
        }
        catch
        {
            // Fall back to light theme when registry cannot be queried.
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
    }
}
