using System.Collections.ObjectModel;
using PressInsert.App.Bootstrap;
using PressInsert.App.Infrastructure;
using PressInsert.App.Localization;
using PressInsert.App.Services;
using PressInsert.App.Themes;
using PressInsert.Core.Contracts;
using AppThemeMode = PressInsert.Core.Contracts.ThemeMode;

namespace PressInsert.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly IAppServices _services;
    private readonly ThemeManager _themeManager;
    private readonly LocalizationService _loc;
    private readonly SoundFeedbackService _sound;
    private readonly AppLogger _logger;
    private readonly Action<AppSettingsSnapshot> _onSettingsApplied;
    private readonly Action _onLibraryDataChanged;

    private AppThemeMode _selectedTheme;
    private AppSkin _selectedSkin;
    private string _selectedLocale;
    private WindowBehavior _selectedWindowBehavior;
    private bool _autoStartEnabled;
    private bool _startMinimized;
    private bool _clipboardMonitoringEnabled;
    private bool _quickSettingsBarVisible;
    private bool _contentTooltipEnabled;
    private bool _autoAppendSeparator;
    private string _multiTokenSeparator;
    private string _multiTokenSentenceEnd;
    private bool _soundEnabled;

    private MissingMediaPolicy _exportPolicy = MissingMediaPolicy.BestEffort;
    private ArchiveImportMode _importMode = ArchiveImportMode.Incremental;
    private int _selectedTabIndex;
    private bool _isBusy;
    private string _statusMessage = string.Empty;

    public SettingsViewModel(
        IAppServices services,
        ThemeManager themeManager,
        LocalizationService loc,
        SoundFeedbackService sound,
        AppLogger logger,
        AppSettingsSnapshot currentSettings,
        Action<AppSettingsSnapshot> onSettingsApplied,
        Action onLibraryDataChanged,
        int initialTabIndex = 0)
    {
        _services = services;
        _themeManager = themeManager;
        _loc = loc;
        _sound = sound;
        _logger = logger;
        _onSettingsApplied = onSettingsApplied;
        _onLibraryDataChanged = onLibraryDataChanged;
        _selectedTabIndex = initialTabIndex;

        _selectedTheme = currentSettings.Theme;
        _selectedSkin = _themeManager.CurrentSkin;
        _selectedLocale = LocalizationService.NormalizeLocale(currentSettings.Locale);
        _selectedWindowBehavior = currentSettings.WindowBehavior;
        _autoStartEnabled = SafeReadAutoStart(currentSettings.AutoStartEnabled);
        _startMinimized = currentSettings.StartMinimized;
        _clipboardMonitoringEnabled = currentSettings.ClipboardMonitoringEnabled;
        _quickSettingsBarVisible = currentSettings.QuickSettingsBarVisible;
        _contentTooltipEnabled = currentSettings.ContentItemTooltipEnabled;
        _autoAppendSeparator = currentSettings.AutoAppendMultiTokenSpace;
        _multiTokenSeparator = currentSettings.MultiTokenSeparator;
        _multiTokenSentenceEnd = currentSettings.MultiTokenSentenceEnd;
        _soundEnabled = currentSettings.SoundEnabled;

        TestSoundCommand = new RelayCommand(() => _sound.PlaySuccess());
        ScanLostFilesCommand = new AsyncRelayCommand(ScanLostFilesAsync, () => !IsBusy);
        RelinkLostFilesCommand = new AsyncRelayCommand(RelinkLostFilesAsync, () => !IsBusy && FoundLostFiles.Count > 0);
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public AppThemeMode SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (SetProperty(ref _selectedTheme, value))
            {
                _themeManager.ApplyTheme(value);
                PersistAndNotify();
            }
        }
    }

    public AppSkin SelectedSkin
    {
        get => _selectedSkin;
        set
        {
            if (SetProperty(ref _selectedSkin, value))
            {
                _themeManager.ApplySkin(value);
                try
                {
                    _services.Database.SetSetting(AppSkinExtensions.SettingKey, value.ToSettingValue());
                }
                catch (Exception ex)
                {
                    _logger.Warn("Settings", $"Failed to persist ui_skin setting ({ex.GetType().Name}).");
                }
            }
        }
    }

    public string SelectedLocale
    {
        get => _selectedLocale;
        set
        {
            if (SetProperty(ref _selectedLocale, value))
            {
                _loc.ApplyLocale(value);
                PersistAndNotify();
            }
        }
    }

    public WindowBehavior SelectedWindowBehavior
    {
        get => _selectedWindowBehavior;
        set
        {
            if (SetProperty(ref _selectedWindowBehavior, value))
            {
                PersistAndNotify();
            }
        }
    }

    public bool AutoStartEnabled
    {
        get => _autoStartEnabled;
        set
        {
            if (SetProperty(ref _autoStartEnabled, value))
            {
                try
                {
                    _services.AutoStart.SetEnabled(value);
                }
                catch (Exception ex)
                {
                    _logger.Warn("Settings", $"AutoStart toggle failed ({ex.GetType().Name}).");
                }
                PersistAndNotify();
            }
        }
    }

    public bool StartMinimized
    {
        get => _startMinimized;
        set { if (SetProperty(ref _startMinimized, value)) PersistAndNotify(); }
    }

    public bool ClipboardMonitoringEnabled
    {
        get => _clipboardMonitoringEnabled;
        set
        {
            if (SetProperty(ref _clipboardMonitoringEnabled, value))
            {
                if (value) _services.ClipboardMonitor.Start();
                else _services.ClipboardMonitor.Stop();
                PersistAndNotify();
            }
        }
    }

    public bool QuickSettingsBarVisible
    {
        get => _quickSettingsBarVisible;
        set { if (SetProperty(ref _quickSettingsBarVisible, value)) PersistAndNotify(); }
    }

    public bool ContentTooltipEnabled
    {
        get => _contentTooltipEnabled;
        set { if (SetProperty(ref _contentTooltipEnabled, value)) PersistAndNotify(); }
    }

    public bool AutoAppendSeparator
    {
        get => _autoAppendSeparator;
        set { if (SetProperty(ref _autoAppendSeparator, value)) PersistAndNotify(); }
    }

    public string MultiTokenSeparator
    {
        get => _multiTokenSeparator;
        set { if (SetProperty(ref _multiTokenSeparator, value ?? string.Empty)) PersistAndNotify(); }
    }

    public string MultiTokenSentenceEnd
    {
        get => _multiTokenSentenceEnd;
        set { if (SetProperty(ref _multiTokenSentenceEnd, value ?? string.Empty)) PersistAndNotify(); }
    }

    public bool SoundEnabled
    {
        get => _soundEnabled;
        set
        {
            if (SetProperty(ref _soundEnabled, value))
            {
                _sound.IsEnabled = value;
                PersistAndNotify();
            }
        }
    }

    public MissingMediaPolicy ExportPolicy
    {
        get => _exportPolicy;
        set => SetProperty(ref _exportPolicy, value);
    }

    public ArchiveImportMode ImportMode
    {
        get => _importMode;
        set => SetProperty(ref _importMode, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsNotBusy));
                ScanLostFilesCommand.RaiseCanExecuteChanged();
                RelinkLostFilesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsNotBusy => !IsBusy;

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public ObservableCollection<LostFileMatch> FoundLostFiles { get; } = [];

    public RelayCommand TestSoundCommand { get; }
    public AsyncRelayCommand ScanLostFilesCommand { get; }
    public AsyncRelayCommand RelinkLostFilesCommand { get; }

    public string DataDirectoryPath => _services.Database.AppDataDirectory;
    public string LogsDirectoryPath => _logger.LogsDirectory;

    public async Task ExportZipAsync(string destinationPath)
    {
        IsBusy = true;
        try
        {
            var result = await _services.ArchiveService.ExportCustomLibrariesAsync(destinationPath, ExportPolicy);
            StatusMessage = _loc.Format("Str.Toast.ExportDone", result.LibraryCount, result.ContentCount, result.FileCount);
            if (result.Warnings.Count > 0)
            {
                StatusMessage += " " + string.Join(" ", result.Warnings);
            }
            _logger.Info("Archive", $"Exported {result.LibraryCount} libraries, {result.ContentCount} contents");
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            _logger.Error("Archive", "Export failed", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ImportZipAsync(string sourcePath)
    {
        IsBusy = true;
        try
        {
            var detection = await _services.ArchiveService.DetectImportFormatAsync(sourcePath);
            if (!detection.IsSupported)
            {
                StatusMessage = detection.Message;
                return;
            }

            var result = await _services.ArchiveService.ImportCustomLibrariesAsync(sourcePath, ImportMode);
            StatusMessage = _loc.Format("Str.Toast.ImportDone", result.LibrariesProcessed, result.ContentsAdded, result.ContentsUpdated);
            if (result.Warnings.Count > 0)
            {
                StatusMessage += " " + string.Join(" ", result.Warnings);
            }
            _onLibraryDataChanged();
            _logger.Info("Archive", $"Imported {result.LibrariesProcessed} libraries (+{result.ContentsAdded} added)");
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            _logger.Error("Archive", "Import failed", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ScanLostFilesAsync()
    {
        IsBusy = true;
        FoundLostFiles.Clear();
        try
        {
            var matches = await _services.FindLostFilesService.ScanAndRecoverAsync(applyUpdates: false);
            foreach (var match in matches)
            {
                FoundLostFiles.Add(match);
            }

            StatusMessage = matches.Count > 0
                ? _loc.Format("Str.Toast.LostFilesFound", matches.Count)
                : _loc.Get("Str.Toast.LostFilesNone");
            RelinkLostFilesCommand.RaiseCanExecuteChanged();
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            _logger.Error("LostFiles", "Scan failed", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RelinkLostFilesAsync()
    {
        IsBusy = true;
        try
        {
            var matches = await _services.FindLostFilesService.ScanAndRecoverAsync(applyUpdates: true);
            FoundLostFiles.Clear();
            StatusMessage = _loc.Format("Str.Toast.LostFilesRelinked", matches.Count);
            _onLibraryDataChanged();
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            _logger.Error("LostFiles", "Relink failed", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void PersistAndNotify()
    {
        var existing = _services.Database.LoadSettingsSnapshot();
        var updated = existing with
        {
            Theme = SelectedTheme,
            Locale = SelectedLocale,
            WindowBehavior = SelectedWindowBehavior,
            AutoStartEnabled = AutoStartEnabled,
            StartMinimized = StartMinimized,
            ClipboardMonitoringEnabled = ClipboardMonitoringEnabled,
            QuickSettingsBarVisible = QuickSettingsBarVisible,
            ContentItemTooltipEnabled = ContentTooltipEnabled,
            AutoAppendMultiTokenSpace = AutoAppendSeparator,
            MultiTokenSeparator = MultiTokenSeparator,
            MultiTokenSentenceEnd = MultiTokenSentenceEnd,
            SoundEnabled = SoundEnabled,
        };
        _services.Database.SaveSettingsSnapshot(updated);
        _onSettingsApplied(updated);
    }

    private bool SafeReadAutoStart(bool fallback)
    {
        try
        {
            return _services.AutoStart.IsEnabled();
        }
        catch
        {
            return fallback;
        }
    }
}
