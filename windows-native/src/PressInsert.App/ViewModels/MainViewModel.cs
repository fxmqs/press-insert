using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using PressInsert.App.Bootstrap;
using PressInsert.App.Infrastructure;
using PressInsert.App.Localization;
using PressInsert.App.Services;
using PressInsert.App.Themes;
using PressInsert.Core.Contracts;
using PressInsert.Core.Data;
using PressInsert.Core.Search;
using PressInsert.Win32;
using AppThemeMode = PressInsert.Core.Contracts.ThemeMode;

namespace PressInsert.App.ViewModels;

public sealed record SelectionPinChip(string Label, bool ShowArrow);

public sealed record TagFilterOption(string? TagValue, string DisplayName)
{
    public bool IsAll => TagValue is null;
    public override string ToString() => DisplayName;
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    public const string CardDragDataFormat = "PressInsert.ContentCardIds";

    private readonly IAppServices _services;
    private readonly ThemeManager _themeManager;
    private readonly LocalizationService _loc;
    private readonly SoundFeedbackService _sound;
    private readonly ThumbnailLoader _thumbnailLoader;
    private readonly TemplateSessionMemory _templateMemory;
    private readonly AppLogger _logger;

    private readonly List<long> _orderedSelectionIds = [];
    private readonly object _hotkeyTargetSync = new();
    internal object ClipboardWriteGate { get; } = new();
    private long? _selectionAnchorId;
    private AppSettingsSnapshot _settings;
    private TargetWindowSnapshot? _hotkeyCapturedTarget;
    private long _hotkeyCapturedAtTicks;
    private long _hotkeyTargetGeneration;

    private LibraryTabViewModel? _selectedLibrary;
    private ContentCardViewModel? _focusedCard;
    private bool _isSwapMode;
    private string _swapBannerText = string.Empty;
    private bool _isFileDragOver;
    private bool _isCardDragGhostVisible;
    private int _draggedCardCount;
    private string _dragGhostPrimaryBadge = string.Empty;
    private string _dragGhostPreviewText = string.Empty;
    private string _dragGhostActionHint = string.Empty;
    private bool _dragGhostHasValidTarget;
    private Dictionary<long, (long LibraryId, bool IsStarred)>? _activeDragCardMeta;
    private DispatcherTimer? _libraryDropPulseTimer;
    private DispatcherTimer? _cardLandingHighlightTimer;
    private AppLayoutMode _layoutMode = AppLayoutMode.SingleColumn;
    private double _windowWidth = 800.0;
    private double _selectionDockHeight;
    private bool _isUtilityDrawerExpanded;

    // Search & filter state
    private string _searchQuery = string.Empty;
    private SearchScope _searchScope = SearchScope.Current;
    private bool _filterText;
    private bool _filterUrl;
    private bool _filterFile;
    private bool _matchRapidId = true;
    private bool _matchRapidAlias = true;
    private bool _matchNote = true;
    private string? _activeTagFilter;
    private SortMode _sortMode = SortMode.Manual;
    private SortDirection _sortDirection = SortDirection.Asc;
    private string _latestToastMessage = string.Empty;

    public MainViewModel(
        IAppServices services,
        ThemeManager themeManager,
        LocalizationService loc,
        SoundFeedbackService sound,
        ThumbnailLoader thumbnailLoader,
        TemplateSessionMemory templateMemory,
        AppLogger logger)
    {
        _services = services;
        _themeManager = themeManager;
        _loc = loc;
        _sound = sound;
        _thumbnailLoader = thumbnailLoader;
        _templateMemory = templateMemory;
        _logger = logger;

        _settings = _services.Database.LoadSettingsSnapshot();
        _sortMode = _settings.ContentSortMode;
        _sortDirection = _settings.ContentSortDirection;
        _layoutMode = AppLayoutModeExtensions.ParseSetting(_services.Database.GetSetting(AppLayoutModeExtensions.SettingKey));

        QuickInsert = new QuickInsertViewModel(
            _services.Database,
            _services.ExpressionParser,
            _services.InsertPlanner,
            _loc);
        SyncQuickInsertFormatting();

        _loc.LocaleChanged += OnLocaleChanged;
        _themeManager.EffectiveThemeChanged += OnEffectiveThemeChanged;
        _themeManager.EffectiveSkinChanged += OnEffectiveSkinChanged;

        // Commands
        ToggleQuickSettingsBarCommand = new RelayCommand(ToggleQuickSettingsBar);
        ToggleLayoutModeCommand = new RelayCommand(ToggleLayoutMode);
        SetSingleColumnLayoutCommand = new RelayCommand(() => LayoutMode = AppLayoutMode.SingleColumn);
        SetTwoPaneSplitLayoutCommand = new RelayCommand(() => LayoutMode = AppLayoutMode.TwoPaneSplit);
        OpenQuickInsertCommand = new RelayCommand(() => QuickInsert.OpenEmpty());
        CycleThemeCommand = new RelayCommand(CycleTheme);
        CycleSkinCommand = new RelayCommand(CycleSkin);
        ToggleLanguageCommand = new RelayCommand(ToggleLanguage);
        CycleWindowModeCommand = new RelayCommand(CycleWindowBehavior);
        ToggleSoundCommand = new RelayCommand(ToggleSound);
        ToggleAutoSeparatorCommand = new RelayCommand(ToggleAutoSeparator);
        ToggleSearchScopeCommand = new RelayCommand(ToggleSearchScope);
        ToggleSortDirectionCommand = new RelayCommand(ToggleSortDirection);
        ClearSearchCommand = new RelayCommand(ClearSearch);
        CancelSwapModeCommand = new RelayCommand(CancelSwapMode);
        ReloadCommand = new RelayCommand(ReloadAll);
        ToggleSelectAllCommand = new RelayCommand(ToggleSelectAll);
        ClearSelectionCommand = new RelayCommand(ClearSelection);
        EnterSwapModeCommand = new RelayCommand(() => ToggleSwapMode());
        ToggleStarSelectedCommand = new RelayCommand(ToggleStarSelected);
        DuplicateSelectedCommand = new RelayCommand(DuplicateSelected);
        CopySelectedCommand = new RelayCommand(CopySelectedToClipboard);
        ToggleClipboardMonitoringCommand = new RelayCommand(ToggleClipboardMonitoring);
        ToggleTagFilterCommand = new RelayCommand<string>(ToggleTagFilter);
        InsertSelectedCommand = new AsyncRelayCommand(InsertSelectedAsync);

        InitializeV4Features();
    }

    // Callbacks provided by AppController / MainWindow
    public Func<IReadOnlyList<string>, TargetWindowSnapshot?, Task<IReadOnlyDictionary<string, string>?>>? PromptTemplateVariablesAsync { get; set; }
    public Action<WindowBehavior>? WindowBehaviorChanged { get; set; }
    public Action<AppSettingsSnapshot>? SettingsApplied { get; set; }
    public Action? MinimizeAfterInsertRequested { get; set; }
    public Func<IReadOnlyList<string>>? ClipboardFileListProvider { get; set; }

    public const long HotkeyTargetRaceGuardMs = 400;

    public void RecordHotkeyTarget(TargetWindowSnapshot target, long? nowTicks = null)
    {
        if (!target.HasRestorableHandle) return;
        lock (_hotkeyTargetSync)
        {
            _hotkeyCapturedTarget = target;
            _hotkeyCapturedAtTicks = nowTicks ?? Environment.TickCount64;
            _hotkeyTargetGeneration++;
        }
    }

    public void ClearHotkeyTarget()
    {
        lock (_hotkeyTargetSync)
        {
            _hotkeyCapturedTarget = null;
            _hotkeyCapturedAtTicks = 0;
            _hotkeyTargetGeneration++;
        }
    }

    /// <summary>
    /// Clears the synchronously captured hotkey target only when a genuinely newer external window
    /// takes foreground outside the async <c>SetWinEventHook</c> race window, guarded by a
    /// generation token against TOCTOU races with concurrent hotkey captures.
    /// </summary>
    public bool TryClearHotkeyTargetOnExternalChange(TargetWindowSnapshot newExternalTarget, long? nowTicks = null)
    {
        TargetWindowSnapshot? captured;
        long capturedTicks;
        long expectedGen;

        lock (_hotkeyTargetSync)
        {
            captured = _hotkeyCapturedTarget;
            capturedTicks = _hotkeyCapturedAtTicks;
            expectedGen = _hotkeyTargetGeneration;
        }

        if (captured is null) return false;

        // Same window as the hotkey capture -> keep it.
        if (captured.WindowHandle == newExternalTarget.WindowHandle) return false;

        // Ignore stale in-flight ThreadPool callbacks arriving immediately after synchronous hotkey capture.
        var elapsed = (nowTicks ?? Environment.TickCount64) - capturedTicks;
        if (elapsed < HotkeyTargetRaceGuardMs) return false;

        // Verify outside the lock that the incoming snapshot matches the live external foreground window.
        var live = _services.ForegroundTracker.CaptureForegroundWindow();
        if (live.HasRestorableHandle &&
            !_services.ForegroundTracker.IsOwnProcessWindow(live.WindowHandle) &&
            live.WindowHandle != newExternalTarget.WindowHandle)
        {
            return false;
        }

        lock (_hotkeyTargetSync)
        {
            if (_hotkeyTargetGeneration != expectedGen)
            {
                // A newer RecordHotkeyTarget/ClearHotkeyTarget raced in during foreground check.
                return false;
            }
            _hotkeyCapturedTarget = null;
            _hotkeyCapturedAtTicks = 0;
            _hotkeyTargetGeneration++;
            return true;
        }
    }

    public ObservableCollection<LibraryTabViewModel> Libraries { get; } = [];
    public ObservableCollection<ContentCardViewModel> ContentList { get; } = [];
    public ObservableCollection<ContentCardViewModel> SearchResultsList { get; } = [];
    public ObservableCollection<string> AvailableTags { get; } = [];
    public ObservableCollection<TagFilterOption> AvailableTagOptions { get; } = [];
    public ObservableCollection<ToastItemViewModel> Toasts { get; } = [];
    public ObservableCollection<SelectionPinChip> SelectedPinChips { get; } = [];

    public QuickInsertViewModel QuickInsert { get; }
    public AppSettingsSnapshot Settings => _settings;

    public IAppServices Services => _services;
    public ThemeManager ThemeManager => _themeManager;
    public LocalizationService Localization => _loc;
    public SoundFeedbackService Sound => _sound;
    public ThumbnailLoader ThumbnailLoader => _thumbnailLoader;
    public TemplateSessionMemory TemplateMemory => _templateMemory;
    public AppLogger Logger => _logger;

    // Commands
    public RelayCommand ToggleQuickSettingsBarCommand { get; }
    public RelayCommand ToggleLayoutModeCommand { get; }
    public RelayCommand SetSingleColumnLayoutCommand { get; }
    public RelayCommand SetTwoPaneSplitLayoutCommand { get; }
    public RelayCommand OpenQuickInsertCommand { get; }
    public RelayCommand CycleThemeCommand { get; }
    public RelayCommand CycleSkinCommand { get; }
    public RelayCommand ToggleLanguageCommand { get; }
    public RelayCommand CycleWindowModeCommand { get; }
    public RelayCommand ToggleSoundCommand { get; }
    public RelayCommand ToggleAutoSeparatorCommand { get; }
    public RelayCommand ToggleSearchScopeCommand { get; }
    public RelayCommand ToggleSortDirectionCommand { get; }
    public RelayCommand ClearSearchCommand { get; }
    public RelayCommand CancelSwapModeCommand { get; }
    public RelayCommand ReloadCommand { get; }
    public RelayCommand ToggleSelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public RelayCommand EnterSwapModeCommand { get; }
    public RelayCommand ToggleStarSelectedCommand { get; }
    public RelayCommand DuplicateSelectedCommand { get; }
    public RelayCommand CopySelectedCommand { get; }
    public RelayCommand ToggleClipboardMonitoringCommand { get; }
    public RelayCommand<string> ToggleTagFilterCommand { get; }
    public AsyncRelayCommand InsertSelectedCommand { get; }

    // Quick settings properties
    public bool IsQuickSettingsBarVisible
    {
        get => _settings.QuickSettingsBarVisible;
        set
        {
            if (_settings.QuickSettingsBarVisible == value) return;
            UpdateSettings(_settings with { QuickSettingsBarVisible = value });
            OnPropertyChanged();
        }
    }

    public bool IsContentTooltipEnabled => _settings.ContentItemTooltipEnabled;
    public bool IsSoundEnabled => _settings.SoundEnabled;
    public bool AutoAppendSeparator => _settings.AutoAppendMultiTokenSpace;
    public bool IsClipboardMonitoringEnabled => _settings.ClipboardMonitoringEnabled;
    public WindowBehavior CurrentWindowBehavior => _settings.WindowBehavior;

    public string ClipboardMonitorStatusText => _settings.ClipboardMonitoringEnabled
        ? _loc.Get("Str.Status.ClipboardOn")
        : _loc.Get("Str.Status.ClipboardOff");

    public string ActiveItemCountText => _loc.Format("Str.Status.ItemCount", ActiveVisibleList.Count);

    public bool IsFileDragOver
    {
        get => _isFileDragOver;
        set
        {
            if (SetProperty(ref _isFileDragOver, value))
            {
                OnPropertyChanged(nameof(DropTargetLibraryTitle));
            }
        }
    }

    public string DropTargetLibraryTitle => _loc.Format("Str.Drop.Title", SelectedLibrary?.DisplayName ?? string.Empty);

    public bool IsCardDragGhostVisible
    {
        get => _isCardDragGhostVisible;
        private set => SetProperty(ref _isCardDragGhostVisible, value);
    }

    public int DraggedCardCount
    {
        get => _draggedCardCount;
        private set
        {
            if (SetProperty(ref _draggedCardCount, value))
            {
                OnPropertyChanged(nameof(HasMultipleDraggedCards));
                OnPropertyChanged(nameof(DraggedCardCountBadgeText));
            }
        }
    }

    public bool HasMultipleDraggedCards => _draggedCardCount > 1;

    public string DraggedCardCountBadgeText => $"×{_draggedCardCount}";

    public string DragGhostPrimaryBadge
    {
        get => _dragGhostPrimaryBadge;
        private set => SetProperty(ref _dragGhostPrimaryBadge, value);
    }

    public string DragGhostPreviewText
    {
        get => _dragGhostPreviewText;
        private set => SetProperty(ref _dragGhostPreviewText, value);
    }

    public string DragGhostActionHint
    {
        get => _dragGhostActionHint;
        private set => SetProperty(ref _dragGhostActionHint, value);
    }

    public bool DragGhostHasValidTarget
    {
        get => _dragGhostHasValidTarget;
        private set => SetProperty(ref _dragGhostHasValidTarget, value);
    }

    public bool IsSelectionDockVisible => SelectedCount >= 1 && !IsSwapMode;

    public string SelectionDockSummaryText
    {
        get
        {
            if (SelectedCount <= 1)
            {
                return _loc.Get("Str.Dock.SelectedSingle");
            }

            var previewCount = Math.Min(SelectedCount, 3);
            var chain = string.Join(" → ", Enumerable.Range(1, previewCount).Select(n => $"#{n}"));
            if (SelectedCount > 3)
            {
                chain += " → …";
            }
            return _loc.Format("Str.Dock.SelectedMulti", SelectedCount, chain);
        }
    }

    public string DockInsertButtonText => SelectedCount <= 1
        ? _loc.Get("Str.Dock.InsertSingle")
        : _loc.Get("Str.Dock.InsertOrdered");

    public AppLayoutMode LayoutMode
    {
        get => _layoutMode;
        set
        {
            if (SetProperty(ref _layoutMode, value))
            {
                try
                {
                    _services.Database.SetSetting(AppLayoutModeExtensions.SettingKey, value.ToSettingValue());
                }
                catch (Exception ex)
                {
                    _logger.Warn("Settings", $"Failed to persist ui_layout_mode setting ({ex.GetType().Name}).");
                }
                OnPropertyChanged(nameof(IsSingleColumnMode));
                OnPropertyChanged(nameof(IsSplitSidebarActive));
                OnPropertyChanged(nameof(IsUtilityDrawerVisible));
                OnPropertyChanged(nameof(WorkspaceWidth));
                OnPropertyChanged(nameof(IsNarrowWorkspace));
                OnPropertyChanged(nameof(UseTwoColumnBento));
                OnPropertyChanged(nameof(ContentListPadding));
            }
        }
    }

    public bool IsSingleColumnMode => !IsSplitSidebarActive;
    public bool IsSplitSidebarActive => _layoutMode == AppLayoutMode.TwoPaneSplit && IsSplitLayoutAllowed;

    public double WorkspaceWidth => IsSplitSidebarActive
        ? Math.Max(0, _windowWidth - (IsCompactWindow ? 176.0 : 214.0))
        : _windowWidth;

    public bool IsCompactWindow => _windowWidth < 680.0;
    public bool IsNarrowWorkspace => WorkspaceWidth < 460.0;
    public bool UseTwoColumnBento => CurrentSkin == AppSkin.Gestalt && WorkspaceWidth >= 600.0;

    public Thickness ContentListPadding
    {
        get
        {
            var left = CurrentSkin == AppSkin.Gestalt ? 10.0 : 14.0;
            var dockReserved = _selectionDockHeight > 0
                ? Math.Ceiling(_selectionDockHeight) + 28.0
                : 96.0;
            var bottom = IsSelectionDockVisible ? Math.Max(78.0, dockReserved) : 78.0;
            return new Thickness(left, 8.0, 6.0, bottom);
        }
    }

    public void UpdateWindowWidth(double width)
    {
        if (width <= 0 || Math.Abs(_windowWidth - width) < 0.5) return;
        _windowWidth = width;
        OnPropertyChanged(nameof(IsSplitLayoutAllowed));
        OnPropertyChanged(nameof(IsSingleColumnMode));
        OnPropertyChanged(nameof(IsSplitSidebarActive));
        OnPropertyChanged(nameof(IsUtilityDrawerVisible));
        OnPropertyChanged(nameof(LayoutToggleTooltip));
        OnPropertyChanged(nameof(IsCompactWindow));
        OnPropertyChanged(nameof(WorkspaceWidth));
        OnPropertyChanged(nameof(IsNarrowWorkspace));
        OnPropertyChanged(nameof(UseTwoColumnBento));
    }

    public void UpdateSelectionDockHeight(double height)
    {
        if (height < 0 || Math.Abs(_selectionDockHeight - height) < 0.5) return;
        _selectionDockHeight = height;
        OnPropertyChanged(nameof(ContentListPadding));
    }

    public bool IsUtilityDrawerExpanded
    {
        get => _isUtilityDrawerExpanded;
        set
        {
            if (SetProperty(ref _isUtilityDrawerExpanded, value))
            {
                OnPropertyChanged(nameof(IsUtilityDrawerVisible));
            }
        }
    }

    public bool IsUtilityDrawerVisible => IsSplitSidebarActive || IsUtilityDrawerExpanded;

    public string OledSyncStatusText => _settings.ClipboardMonitoringEnabled ? "SYNC:ON" : "SYNC:OFF";

    public string SoundIconGlyph => _settings.SoundEnabled ? "\uE767" : "\uE74F";

    public string ThemeShortButtonText => _themeManager.CurrentMode switch
    {
        AppThemeMode.Light => _loc.Get("Str.Theme.ShortLight"),
        AppThemeMode.Dark => _loc.Get("Str.Theme.ShortDark"),
        _ => _loc.Get("Str.Theme.ShortSystem"),
    };

    public string ThemeButtonText => _themeManager.CurrentMode switch
    {
        AppThemeMode.Light => _loc.Get("Str.QuickSettings.Theme.Light"),
        AppThemeMode.Dark => _loc.Get("Str.QuickSettings.Theme.Dark"),
        _ => _loc.Get("Str.QuickSettings.Theme.System"),
    };

    public AppSkin CurrentSkin => _themeManager.CurrentSkin;

    public string SkinButtonText => _themeManager.CurrentSkin switch
    {
        AppSkin.Juice1 => _loc.Get("Str.QuickSettings.Skin.Juice1"),
        AppSkin.Gestalt => _loc.Get("Str.QuickSettings.Skin.Gestalt"),
        _ => _loc.Get("Str.QuickSettings.Skin.Original"),
    };

    public string LanguageButtonText => _loc.Get("Str.QuickSettings.Language");

    public string WindowModeButtonText => _settings.WindowBehavior switch
    {
        WindowBehavior.Minimize => _loc.Get("Str.QuickSettings.WindowMode.Minimize"),
        WindowBehavior.AlwaysOnTop => _loc.Get("Str.QuickSettings.WindowMode.AlwaysOnTop"),
        _ => _loc.Get("Str.QuickSettings.WindowMode.Normal"),
    };

    public string SoundButtonText => _settings.SoundEnabled
        ? _loc.Get("Str.QuickSettings.SoundOn")
        : _loc.Get("Str.QuickSettings.SoundOff");

    public string AutoSeparatorButtonText => _settings.AutoAppendMultiTokenSpace
        ? _loc.Get("Str.QuickSettings.AutoSepOn")
        : _loc.Get("Str.QuickSettings.AutoSepOff");

    public string SearchScopeButtonText => SearchScope == SearchScope.Global
        ? _loc.Get("Str.Search.ScopeGlobal")
        : _loc.Get("Str.Search.ScopeCurrent");

    public string SortDirectionSymbol => SortDirection == SortDirection.Asc ? "↑" : "↓";

    public string AllTagsOptionLabel => _loc.Get("Str.Search.AllTags");

    // Library selection
    public LibraryTabViewModel? SelectedLibrary
    {
        get => _selectedLibrary;
        private set
        {
            if (SetProperty(ref _selectedLibrary, value))
            {
                OnPropertyChanged(nameof(CanRenameOrDeleteSelectedLibrary));
                OnPropertyChanged(nameof(HasSelectedLibrary));
                OnPropertyChanged(nameof(DropTargetLibraryTitle));
            }
        }
    }

    public bool HasSelectedLibrary => SelectedLibrary is not null;
    public bool CanRenameOrDeleteSelectedLibrary => SelectedLibrary is { IsClipboard: false };

    public ContentCardViewModel? FocusedCard
    {
        get => _focusedCard;
        set
        {
            if (SetProperty(ref _focusedCard, value))
            {
                SyncPrimaryCtaArbitration();
            }
        }
    }

    public bool IsSwapMode
    {
        get => _isSwapMode;
        private set
        {
            if (SetProperty(ref _isSwapMode, value))
            {
                UpdateSwapVisuals();
                OnPropertyChanged(nameof(IsSelectionDockVisible));
                OnPropertyChanged(nameof(ContentListPadding));
            }
        }
    }

    public string SwapBannerText
    {
        get => _swapBannerText;
        private set => SetProperty(ref _swapBannerText, value);
    }

    public string LatestToastMessage
    {
        get => _latestToastMessage;
        private set => SetProperty(ref _latestToastMessage, value);
    }

    // Search & filter properties
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            var next = value ?? string.Empty;
            var wasSearchOrFilterActive = IsSearchOrFilterActive;
            if (SetProperty(ref _searchQuery, next))
            {
                OnPropertyChanged(nameof(IsChordExpressionQuery));
                if (IsExpressionQueryString(next))
                {
                    SyncChordFromSearchExpression(next);
                    OnPropertyChanged(nameof(IsSearchOrFilterActive));
                    if (wasSearchOrFilterActive || IsSearchOrFilterActive)
                    {
                        RefreshActiveList();
                        SyncChordOrderBadgesOnCards();
                    }
                }
                else
                {
                    if (_chordDrivenByExpression)
                    {
                        _chordDrivenByExpression = false;
                        ChordNodes.Clear();
                        _hasChordSyntaxError = false;
                        HasChordValidationError = false;
                        ChordErrorMessage = string.Empty;
                        NotifyChordStateChanged();
                    }
                    OnSearchStateChanged();
                }
            }
        }
    }

    public SearchScope SearchScope
    {
        get => _searchScope;
        set
        {
            if (SetProperty(ref _searchScope, value))
            {
                OnPropertyChanged(nameof(SearchScopeButtonText));
                OnSearchStateChanged();
            }
        }
    }

    public bool FilterText
    {
        get => _filterText;
        set { if (SetProperty(ref _filterText, value)) OnSearchStateChanged(); }
    }

    public bool FilterUrl
    {
        get => _filterUrl;
        set { if (SetProperty(ref _filterUrl, value)) OnSearchStateChanged(); }
    }

    public bool FilterFile
    {
        get => _filterFile;
        set { if (SetProperty(ref _filterFile, value)) OnSearchStateChanged(); }
    }

    public bool MatchRapidId
    {
        get => _matchRapidId;
        set { if (SetProperty(ref _matchRapidId, value)) OnSearchStateChanged(); }
    }

    public bool MatchRapidAlias
    {
        get => _matchRapidAlias;
        set { if (SetProperty(ref _matchRapidAlias, value)) OnSearchStateChanged(); }
    }

    public bool MatchNote
    {
        get => _matchNote;
        set { if (SetProperty(ref _matchNote, value)) OnSearchStateChanged(); }
    }

    public string? ActiveTagFilter => _activeTagFilter;

    public bool IsTagFilterActive => _activeTagFilter is not null;

    public TagFilterOption? SelectedTagFilterOption
    {
        get
        {
            if (_activeTagFilter is null)
            {
                return AvailableTagOptions.FirstOrDefault(o => o.IsAll);
            }
            return AvailableTagOptions.FirstOrDefault(o =>
                       !o.IsAll && string.Equals(o.TagValue, _activeTagFilter, StringComparison.OrdinalIgnoreCase))
                   ?? AvailableTagOptions.FirstOrDefault(o => o.IsAll);
        }
        set => SetActiveTagFilter(value?.TagValue);
    }

    public string SelectedTagFilter
    {
        get => _activeTagFilter ?? AllTagsOptionLabel;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || string.Equals(value, AllTagsOptionLabel, StringComparison.Ordinal))
            {
                SetActiveTagFilter(null);
            }
            else
            {
                SetActiveTagFilter(value.Trim());
            }
        }
    }

    public void SetActiveTagFilter(string? tagValue)
    {
        var normalized = string.IsNullOrWhiteSpace(tagValue) ? null : tagValue.Trim();
        if (string.Equals(_activeTagFilter, normalized, StringComparison.Ordinal))
        {
            return;
        }
        _activeTagFilter = normalized;
        OnPropertyChanged(nameof(ActiveTagFilter));
        OnPropertyChanged(nameof(IsTagFilterActive));
        OnPropertyChanged(nameof(SelectedTagFilter));
        OnPropertyChanged(nameof(SelectedTagFilterOption));
        OnSearchStateChanged();
    }

    public SortMode SortMode
    {
        get => _sortMode;
        set
        {
            if (SetProperty(ref _sortMode, value))
            {
                UpdateSettings(_settings with { ContentSortMode = value });
                RefreshActiveList();
            }
        }
    }

    public SortDirection SortDirection
    {
        get => _sortDirection;
        set
        {
            if (SetProperty(ref _sortDirection, value))
            {
                OnPropertyChanged(nameof(SortDirectionSymbol));
                UpdateSettings(_settings with { ContentSortDirection = value });
                RefreshActiveList();
            }
        }
    }

    public bool IsSearchOrFilterActive =>
        (!string.IsNullOrWhiteSpace(SearchQuery) && !IsChordExpressionQuery) ||
        SearchScope == SearchScope.Global ||
        FilterText || FilterUrl || FilterFile ||
        IsTagFilterActive;

    public ObservableCollection<ContentCardViewModel> ActiveVisibleList =>
        IsSearchOrFilterActive ? SearchResultsList : ContentList;

    public bool IsActiveListEmpty => ActiveVisibleList.Count == 0;

    public int SelectedCount => _orderedSelectionIds.Count;

    public void Initialize()
    {
        _services.Database.GetOrCreateClipboardLibrary();
        ReloadLibrariesAndContents(preserveLibraryId: null);
    }

    public void ApplySettingsSnapshot(AppSettingsSnapshot snapshot)
    {
        _settings = snapshot;
        _sortMode = snapshot.ContentSortMode;
        _sortDirection = snapshot.ContentSortDirection;
        _sound.IsEnabled = snapshot.SoundEnabled;
        SyncQuickInsertFormatting();
        OnPropertyChanged(nameof(IsQuickSettingsBarVisible));
        OnPropertyChanged(nameof(IsContentTooltipEnabled));
        OnPropertyChanged(nameof(IsSoundEnabled));
        OnPropertyChanged(nameof(AutoAppendSeparator));
        OnPropertyChanged(nameof(IsClipboardMonitoringEnabled));
        OnPropertyChanged(nameof(ClipboardMonitorStatusText));
        OnPropertyChanged(nameof(CurrentWindowBehavior));
        OnPropertyChanged(nameof(SortMode));
        OnPropertyChanged(nameof(SortDirection));
        OnPropertyChanged(nameof(SortDirectionSymbol));
        RaiseQuickSettingsLabels();
        WindowBehaviorChanged?.Invoke(snapshot.WindowBehavior);
        SettingsApplied?.Invoke(snapshot);
        RefreshActiveList();
    }

    public void ReloadAll()
    {
        ReloadLibrariesAndContents(SelectedLibrary?.Id);
        ShowToast(_loc.Get("Str.Toast.Reloaded"), ToastSeverity.Info);
    }

    public void ReloadLibrariesAndContents(long? preserveLibraryId = null)
    {
        var libs = _services.Database.GetLibraries();
        var allContents = _services.Database.GetAllContents();
        var counts = allContents
            .GroupBy(c => c.LibraryId)
            .ToDictionary(g => g.Key, g => g.Count());

        var targetLibId = preserveLibraryId ?? SelectedLibrary?.Id;

        Libraries.Clear();
        foreach (var lib in libs)
        {
            var displayName = lib.LibraryType == LibraryType.Clipboard
                ? _loc.Get("Str.Library.ClipboardHistory")
                : lib.Name;
            counts.TryGetValue(lib.Id, out var cnt);
            Libraries.Add(new LibraryTabViewModel(lib, displayName, cnt));
        }

        var nextSelected = Libraries.FirstOrDefault(l => l.Id == targetLibId) ?? Libraries.FirstOrDefault();
        foreach (var tab in Libraries)
        {
            tab.IsSelected = nextSelected is not null && tab.Id == nextSelected.Id;
        }
        SelectedLibrary = nextSelected;

        RebuildAvailableTags(allContents);
        RefreshActiveList();
    }

    public void OnLibraryTabClicked(LibraryTabViewModel tab)
    {
        if (IsSwapMode && SelectedLibrary is not null && tab.Id != SelectedLibrary.Id)
        {
            TransferSelectedToLibrary(tab);
            return;
        }

        SelectLibrary(tab);
    }

    public void SelectLibrary(LibraryTabViewModel tab)
    {
        if (SelectedLibrary?.Id == tab.Id) return;

        CancelSwapMode();
        ClearSelection();
        foreach (var item in Libraries)
        {
            item.IsSelected = item.Id == tab.Id;
        }
        SelectedLibrary = tab;
        RefreshActiveList();
    }

    public void SwitchLibraryByDelta(int delta)
    {
        if (Libraries.Count <= 1 || SelectedLibrary is null) return;
        var currentIndex = Libraries.IndexOf(SelectedLibrary);
        if (currentIndex < 0) return;
        var nextIndex = (currentIndex + delta + Libraries.Count) % Libraries.Count;
        SelectLibrary(Libraries[nextIndex]);
    }

    public bool CanReorderCustomLibrary(LibraryTabViewModel? tab, int delta)
    {
        if (tab is null || tab.IsClipboard || delta == 0) return false;
        var customTabs = Libraries.Where(l => !l.IsClipboard).ToList();
        var idx = customTabs.FindIndex(l => l.Id == tab.Id);
        var targetIdx = idx + delta;
        return idx >= 0 && targetIdx >= 0 && targetIdx < customTabs.Count;
    }

    public void ReorderSelectedCustomLibrary(int delta)
    {
        if (SelectedLibrary is not null)
        {
            ReorderCustomLibrary(SelectedLibrary, delta);
        }
    }

    public bool ReorderCustomLibrary(LibraryTabViewModel? tab, int delta)
    {
        if (!CanReorderCustomLibrary(tab, delta)) return false;

        var customTabs = Libraries.Where(l => !l.IsClipboard).ToList();
        var idx = customTabs.FindIndex(l => l.Id == tab!.Id);
        var targetIdx = idx + delta;

        (customTabs[idx], customTabs[targetIdx]) = (customTabs[targetIdx], customTabs[idx]);
        for (var i = 0; i < customTabs.Count; i++)
        {
            _services.Database.UpdateLibraryPosition(customTabs[i].Id, i + 1);
        }

        ReloadLibrariesAndContents(SelectedLibrary?.Id);
        return true;
    }

    public void CreateLibrary(string name)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        try
        {
            var created = _services.Database.CreateLibrary(new CreateLibraryRequest(trimmed, LibraryType.Custom));
            ReloadLibrariesAndContents(created.Id);
            ShowToast(_loc.Get("Str.Toast.Saved"), ToastSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, ToastSeverity.Error);
            _logger.Error("Library", "Create library failed", ex);
        }
    }

    public void RenameSelectedLibrary(string newName)
    {
        if (SelectedLibrary is not null)
        {
            RenameLibrary(SelectedLibrary, newName);
        }
    }

    public void RenameLibrary(LibraryTabViewModel? tab, string newName)
    {
        if (tab is null || tab.IsClipboard) return;
        var trimmed = newName.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        try
        {
            _services.Database.RenameLibrary(tab.Id, trimmed);
            ReloadLibrariesAndContents(SelectedLibrary?.Id);
            ShowToast(_loc.Get("Str.Toast.Saved"), ToastSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, ToastSeverity.Error);
        }
    }

    public void ClearSelectedLibrary()
    {
        if (SelectedLibrary is not null)
        {
            ClearLibrary(SelectedLibrary);
        }
    }

    public void ClearLibrary(LibraryTabViewModel? tab)
    {
        if (tab is null) return;
        try
        {
            _services.Database.ClearLibraryContents(tab.Id);
            if (SelectedLibrary?.Id == tab.Id)
            {
                ClearSelection();
                CancelSwapMode();
            }
            ReloadLibrariesAndContents(SelectedLibrary?.Id);
            ShowToast(_loc.Get("Str.Toast.Deleted"), ToastSeverity.Info);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, ToastSeverity.Error);
        }
    }

    public void DeleteSelectedLibrary()
    {
        if (SelectedLibrary is not null)
        {
            DeleteLibrary(SelectedLibrary);
        }
    }

    public void DeleteLibrary(LibraryTabViewModel? tab)
    {
        if (tab is null || tab.IsClipboard) return;
        try
        {
            var deletingSelected = SelectedLibrary?.Id == tab.Id;
            _services.Database.DeleteLibrary(tab.Id);
            if (deletingSelected)
            {
                ClearSelection();
                CancelSwapMode();
            }
            ReloadLibrariesAndContents(deletingSelected ? null : SelectedLibrary?.Id);
            ShowToast(_loc.Get("Str.Toast.Deleted"), ToastSeverity.Info);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, ToastSeverity.Error);
        }
    }

    public ContentRecord? SaveContentFromEditor(ContentEditorViewModel editorVm)
    {
        if (SelectedLibrary is null) return null;
        try
        {
            var tags = editorVm.ParseTags();
            editorVm.TryParseOptionalRapidId(out var requestedRapidId, out _);
            var alias = string.IsNullOrWhiteSpace(editorVm.RapidAlias) ? null : editorVm.RapidAlias.Trim();
            var note = string.IsNullOrWhiteSpace(editorVm.NoteText) ? null : editorVm.NoteText;

            ContentRecord saved;
            if (editorVm.ExistingRecord is null)
            {
                saved = _services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: SelectedLibrary.Id,
                    ContentType: editorVm.SelectedContentType,
                    TextValue: editorVm.SelectedContentType == ContentType.Text ? editorVm.TextValue : null,
                    FilePath: editorVm.SelectedContentType == ContentType.File ? editorVm.FilePath.Trim() : null,
                    NoteText: note,
                    Tags: tags,
                    UrlValue: editorVm.SelectedContentType == ContentType.Url ? editorVm.UrlValue.Trim() : null,
                    RapidAlias: alias,
                    IsStarred: editorVm.IsStarred));

                if (requestedRapidId.HasValue && requestedRapidId.Value != saved.RapidId)
                {
                    saved = _services.Database.UpdateContentRapidId(saved.Id, requestedRapidId.Value);
                }
            }
            else
            {
                var id = editorVm.ExistingRecord.Id;
                saved = _services.Database.UpdateContent(new UpdateContentRequest(
                    Id: id,
                    TextValue: editorVm.SelectedContentType == ContentType.Text ? editorVm.TextValue : null,
                    FilePath: editorVm.SelectedContentType == ContentType.File ? editorVm.FilePath.Trim() : null,
                    NoteText: note,
                    UrlValue: editorVm.SelectedContentType == ContentType.Url ? editorVm.UrlValue.Trim() : null));

                saved = _services.Database.UpdateContentTags(id, tags);
                if (editorVm.IsStarred != editorVm.ExistingRecord.IsStarred)
                {
                    saved = _services.Database.UpdateContentStarred(id, editorVm.IsStarred);
                }
                if (requestedRapidId.HasValue && requestedRapidId.Value != editorVm.ExistingRecord.RapidId)
                {
                    saved = _services.Database.UpdateContentRapidId(id, requestedRapidId.Value);
                }
                if (!string.Equals(alias, editorVm.ExistingRecord.RapidAlias, StringComparison.Ordinal))
                {
                    saved = _services.Database.UpdateContentRapidAlias(id, alias);
                }
            }

            if (saved.ContentType == ContentType.File)
            {
                _thumbnailLoader.Invalidate(saved.FilePath);
            }

            ReloadLibrariesAndContents(SelectedLibrary.Id);
            ShowToast(_loc.Get("Str.Toast.Saved"), ToastSeverity.Success);
            return saved;
        }
        catch (Exception ex)
        {
            editorVm.FormValidationError = ex.Message;
            ShowToast(ex.Message, ToastSeverity.Error);
            return null;
        }
    }

    public void BeginInlineEditRapidId(ContentCardViewModel card)
    {
        foreach (var item in ActiveVisibleList)
        {
            if (item != card && item.IsEditingRapidId)
            {
                item.IsEditingRapidId = false;
            }
            if (item.IsEditingRapidAlias)
            {
                item.EditingRapidAliasText = item.RapidAlias ?? string.Empty;
                item.IsEditingRapidAlias = false;
            }
        }
        card.EditingRapidIdText = card.RapidId.ToString();
        card.IsEditingRapidId = true;
    }

    public void CommitInlineEditRapidId(ContentCardViewModel card)
    {
        if (!card.IsEditingRapidId) return;
        card.IsEditingRapidId = false;

        if (!long.TryParse(card.EditingRapidIdText.Trim(), out var newId) ||
            newId < 1 || newId > PressInsertConstants.MaxRapidId)
        {
            card.EditingRapidIdText = card.RapidId.ToString();
            ShowToast($"Rapid ID must be 1..{PressInsertConstants.MaxRapidId}.", ToastSeverity.Warning);
            return;
        }

        if (newId == card.RapidId) return;

        try
        {
            _services.Database.UpdateContentRapidId(card.Id, newId);
            RefreshActiveList();
            ShowToast(_loc.Get("Str.Toast.Saved"), ToastSeverity.Success);
        }
        catch (Exception ex)
        {
            card.EditingRapidIdText = card.RapidId.ToString();
            ShowToast(ex.Message, ToastSeverity.Error);
        }
    }

    public void CancelInlineEditRapidId(ContentCardViewModel card)
    {
        card.EditingRapidIdText = card.RapidId.ToString();
        card.IsEditingRapidId = false;
    }

    public void BeginInlineEditRapidAlias(ContentCardViewModel card)
    {
        foreach (var item in ActiveVisibleList)
        {
            if (item.IsEditingRapidId)
            {
                item.EditingRapidIdText = item.RapidId.ToString();
                item.IsEditingRapidId = false;
            }
            if (item != card && item.IsEditingRapidAlias)
            {
                item.EditingRapidAliasText = item.RapidAlias ?? string.Empty;
                item.IsEditingRapidAlias = false;
            }
        }
        card.EditingRapidAliasText = card.RapidAlias ?? string.Empty;
        card.IsEditingRapidAlias = true;
    }

    public bool CommitInlineRapidAliasEdit(ContentCardViewModel card, string? rawAlias)
    {
        card.IsEditingRapidAlias = false;

        var trimmed = string.IsNullOrWhiteSpace(rawAlias) ? null : rawAlias.Trim();
        if (string.Equals(trimmed, card.RapidAlias, StringComparison.Ordinal))
        {
            card.EditingRapidAliasText = card.RapidAlias ?? string.Empty;
            return true;
        }

        if (trimmed is not null && !_services.ExpressionParser.IsValidRapidAlias(trimmed, out _))
        {
            card.EditingRapidAliasText = card.RapidAlias ?? string.Empty;
            ShowToast(FormatLocalizedAliasError(trimmed), ToastSeverity.Error);
            return false;
        }

        try
        {
            _services.Database.UpdateContentRapidAlias(card.Id, trimmed);
            RefreshActiveList();
            if (trimmed is null)
            {
                ShowToast(_loc.Get("Str.Toast.AliasCleared"), ToastSeverity.Info);
            }
            else
            {
                ShowToast(_loc.Format("Str.Toast.AliasSaved", trimmed), ToastSeverity.Success);
            }
            return true;
        }
        catch (Exception ex)
        {
            card.EditingRapidAliasText = card.RapidAlias ?? string.Empty;
            var isDuplicate = ex.Message.Contains("unique", StringComparison.OrdinalIgnoreCase) ||
                              ex.Message.Contains("already", StringComparison.OrdinalIgnoreCase) ||
                              ex.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
                              ex.Message.Contains("exists", StringComparison.OrdinalIgnoreCase);
            var msg = isDuplicate && trimmed is not null
                ? _loc.Format("Str.Toast.AliasDuplicate", trimmed)
                : ex.Message;
            ShowToast(msg, ToastSeverity.Error);
            return false;
        }
    }

    public void CancelInlineEditRapidAlias(ContentCardViewModel card)
    {
        card.EditingRapidAliasText = card.RapidAlias ?? string.Empty;
        card.IsEditingRapidAlias = false;
    }

    private string FormatLocalizedAliasError(string invalidAlias)
    {
        if (invalidAlias.Length > PressInsertConstants.MaxRapidAliasLength)
        {
            return _loc.Format("Str.Toast.AliasTooLong", PressInsertConstants.MaxRapidAliasLength);
        }

        if (invalidAlias.Length > 0 && invalidAlias.All(char.IsAsciiDigit))
        {
            return _loc.Get("Str.Toast.AliasNumericOnly");
        }

        return _loc.Get("Str.Toast.AliasInvalidChars");
    }

    public void HandleCardClick(ContentCardViewModel card, bool isCtrl, bool isShift)
    {
        if (IsSwapMode)
        {
            ExecuteIntraLibrarySwap(card);
            return;
        }

        var visible = ActiveVisibleList;
        if (isShift && _selectionAnchorId.HasValue)
        {
            var anchorIdx = IndexOfCard(visible, _selectionAnchorId.Value);
            var targetIdx = IndexOfCard(visible, card.Id);
            if (anchorIdx >= 0 && targetIdx >= 0)
            {
                var start = Math.Min(anchorIdx, targetIdx);
                var end = Math.Max(anchorIdx, targetIdx);
                _orderedSelectionIds.Clear();
                for (var i = start; i <= end; i++)
                {
                    _orderedSelectionIds.Add(visible[i].Id);
                }
                FocusedCard = card;
                SyncSelectionBadges();
                return;
            }
        }

        if (isCtrl)
        {
            var existingIdx = _orderedSelectionIds.IndexOf(card.Id);
            if (existingIdx >= 0)
            {
                _orderedSelectionIds.RemoveAt(existingIdx);
            }
            else
            {
                _orderedSelectionIds.Add(card.Id);
                _selectionAnchorId = card.Id;
            }
            FocusedCard = card;
            SyncSelectionBadges();
            return;
        }

        _orderedSelectionIds.Clear();
        _orderedSelectionIds.Add(card.Id);
        _selectionAnchorId = card.Id;
        FocusedCard = card;
        SyncSelectionBadges();
    }

    public void NavigateSelection(int delta, bool extendRange)
    {
        if (IsSwapMode) return;
        var visible = ActiveVisibleList;
        if (visible.Count == 0) return;

        var currentIdx = FocusedCard is not null
            ? IndexOfCard(visible, FocusedCard.Id)
            : _orderedSelectionIds.Count > 0
                ? IndexOfCard(visible, _orderedSelectionIds[^1])
                : -1;

        var nextIdx = currentIdx < 0
            ? (delta > 0 ? 0 : visible.Count - 1)
            : Math.Clamp(currentIdx + delta, 0, visible.Count - 1);

        NavigateSelectionToIndex(nextIdx, extendRange);
    }

    public void NavigateSelectionToIndex(int targetIndex, bool extendRange)
    {
        if (IsSwapMode) return;
        var visible = ActiveVisibleList;
        if (visible.Count == 0) return;

        var clamped = Math.Clamp(targetIndex, 0, visible.Count - 1);
        var target = visible[clamped];
        if (extendRange)
        {
            if (!_selectionAnchorId.HasValue)
            {
                var currentIdx = FocusedCard is not null
                    ? IndexOfCard(visible, FocusedCard.Id)
                    : _orderedSelectionIds.Count > 0
                        ? IndexOfCard(visible, _orderedSelectionIds[^1])
                        : -1;
                _selectionAnchorId = currentIdx >= 0 ? visible[currentIdx].Id : target.Id;
            }
            HandleCardClick(target, isCtrl: false, isShift: true);
        }
        else
        {
            HandleCardClick(target, isCtrl: false, isShift: false);
        }
    }

    public void NavigateSelectionHome(bool extendRange) =>
        NavigateSelectionToIndex(0, extendRange);

    public void NavigateSelectionEnd(bool extendRange) =>
        NavigateSelectionToIndex(ActiveVisibleList.Count - 1, extendRange);

    public void ToggleSelectAll()
    {
        var visible = ActiveVisibleList;
        if (visible.Count == 0) return;

        if (_orderedSelectionIds.Count == visible.Count)
        {
            ClearSelection();
        }
        else
        {
            _orderedSelectionIds.Clear();
            foreach (var card in visible)
            {
                _orderedSelectionIds.Add(card.Id);
            }
            _selectionAnchorId = visible[0].Id;
            FocusedCard = visible[^1];
            SyncSelectionBadges();
        }
    }

    public void ClearSelection()
    {
        _orderedSelectionIds.Clear();
        _selectionAnchorId = null;
        FocusedCard = null;
        SyncSelectionBadges();
    }

    public void ToggleSwapMode(ContentCardViewModel? explicitCard = null)
    {
        if (explicitCard is not null && !_orderedSelectionIds.Contains(explicitCard.Id))
        {
            _orderedSelectionIds.Clear();
            _orderedSelectionIds.Add(explicitCard.Id);
            _selectionAnchorId = explicitCard.Id;
            SyncSelectionBadges();
        }

        if (IsSwapMode && explicitCard is null)
        {
            CancelSwapMode();
            return;
        }

        if (_orderedSelectionIds.Count == 0) return;

        IsSwapMode = true;
        SwapBannerText = _loc.Format("Str.Swap.Banner", _orderedSelectionIds.Count);
    }

    public void CancelSwapMode()
    {
        if (!IsSwapMode) return;
        IsSwapMode = false;
        SwapBannerText = string.Empty;
    }

    private void ExecuteIntraLibrarySwap(ContentCardViewModel targetCard)
    {
        if (SelectedLibrary is null || _orderedSelectionIds.Count == 0)
        {
            CancelSwapMode();
            return;
        }

        if (IsSearchOrFilterActive || SortMode != SortMode.Manual)
        {
            ShowToast(_loc.Get("Str.Swap.OnlyManualSort"), ToastSeverity.Warning);
            return;
        }

        var selectedSet = new HashSet<long>(_orderedSelectionIds);
        if (selectedSet.Contains(targetCard.Id))
        {
            CancelSwapMode();
            return;
        }

        var libItems = _services.Database.GetContents(SelectedLibrary.Id).ToList();
        var movingItems = _orderedSelectionIds
            .Select(id => libItems.FirstOrDefault(c => c.Id == id))
            .Where(c => c is not null)
            .Cast<ContentRecord>()
            .ToList();

        if (movingItems.Count == 0)
        {
            CancelSwapMode();
            return;
        }

        if (movingItems.Any(m => m.IsStarred != targetCard.IsStarred))
        {
            ShowToast(_loc.Get("Str.Swap.SameGroupOnly"), ToastSeverity.Warning);
            return;
        }

        var partition = libItems
            .Where(c => c.IsStarred == targetCard.IsStarred)
            .OrderBy(c => c.Position)
            .ThenBy(c => c.Id)
            .ToList();

        var remaining = partition.Where(c => !selectedSet.Contains(c.Id)).ToList();
        var targetIdx = remaining.FindIndex(c => c.Id == targetCard.Id);
        if (targetIdx < 0)
        {
            CancelSwapMode();
            return;
        }

        remaining.InsertRange(targetIdx + 1, movingItems);
        var updates = remaining
            .Select((item, idx) => new ContentPositionUpdate(item.Id, idx + 1))
            .ToList();

        _services.Database.UpdateContentPositions(SelectedLibrary.Id, updates);
        CancelSwapMode();
        RefreshActiveList();
        ShowToast(_loc.Format("Str.Swap.Moved", movingItems.Count), ToastSeverity.Success);
    }

    private void TransferSelectedToLibrary(LibraryTabViewModel targetLibrary)
    {
        var ids = _orderedSelectionIds.ToList();
        if (ids.Count == 0)
        {
            CancelSwapMode();
            return;
        }

        TransferCardsToLibrary(ids, targetLibrary);
    }

    public long[] GetCardIdsForDrag(ContentCardViewModel draggedCard)
    {
        if (_orderedSelectionIds.Contains(draggedCard.Id))
        {
            return _orderedSelectionIds.ToArray();
        }
        return [draggedCard.Id];
    }

    public IReadOnlyList<ContentCardViewModel> GetTargetCardsForAction(ContentCardViewModel clickedCard)
    {
        if (_orderedSelectionIds.Contains(clickedCard.Id))
        {
            var selected = GetSelectedCards();
            if (selected.Count > 0) return selected;
        }
        return [clickedCard];
    }

    public ContentCardViewModel? GetPrimaryActionCard()
    {
        if (FocusedCard is not null)
        {
            var current = ActiveVisibleList.FirstOrDefault(c => c.Id == FocusedCard.Id);
            if (current is not null &&
                (_orderedSelectionIds.Count == 0 || _orderedSelectionIds.Contains(current.Id)))
            {
                FocusedCard = current;
                return current;
            }
        }

        var selected = GetSelectedCards();
        return selected.Count > 0 ? selected[0] : null;
    }

    public void BeginCardDrag(IReadOnlyList<long> draggedIds) => BeginCardDragVisual(draggedIds);

    public void BeginCardDragVisual(IReadOnlyList<long> draggedIds)
    {
        if (draggedIds is null || draggedIds.Count == 0)
        {
            EndCardDragVisual();
            return;
        }

        var dragSet = new HashSet<long>(draggedIds);
        var visibleById = new Dictionary<long, ContentCardViewModel>(ActiveVisibleList.Count);
        foreach (var card in ActiveVisibleList)
        {
            visibleById[card.Id] = card;
            card.IsDraggingSource = dragSet.Contains(card.Id);
            card.IsDropInsertBefore = false;
            card.IsDropInsertAfter = false;
        }
        foreach (var tab in Libraries)
        {
            tab.IsDragOverTarget = false;
        }

        // Cache dragged cards' (LibraryId, IsStarred) once at drag start so 60fps DragOver stays O(K) with 0 DB queries.
        var dragMeta = new Dictionary<long, (long LibraryId, bool IsStarred)>(dragSet.Count);
        foreach (var id in dragSet)
        {
            if (visibleById.TryGetValue(id, out var visibleCard))
            {
                dragMeta[id] = (visibleCard.LibraryId, visibleCard.IsStarred);
            }
            else
            {
                var rec = _services.Database.GetContent(id);
                if (rec is not null)
                {
                    dragMeta[id] = (rec.LibraryId, rec.IsStarred);
                }
            }
        }
        _activeDragCardMeta = dragMeta;

        var primaryCard = visibleById.TryGetValue(draggedIds[0], out var foundPrimary) ? foundPrimary : null;
        if (primaryCard is not null)
        {
            DragGhostPrimaryBadge = primaryCard.HasRapidAlias
                ? primaryCard.DirectTriggerSyntax
                : $"#{primaryCard.RapidId}";
            DragGhostPreviewText = FormatSingleLineGhostPreview(primaryCard.PrimaryPreviewText);
        }
        else
        {
            var rec = _services.Database.GetContent(draggedIds[0]);
            if (rec is not null)
            {
                DragGhostPrimaryBadge = !string.IsNullOrWhiteSpace(rec.RapidAlias)
                    ? $"--{rec.RapidAlias}"
                    : $"#{rec.RapidId}";
                var raw = rec.ContentType switch
                {
                    ContentType.Url => rec.UrlValue ?? rec.TextValue ?? string.Empty,
                    ContentType.File => string.IsNullOrWhiteSpace(rec.FilePath) ? "(file)" : Path.GetFileName(rec.FilePath),
                    _ => rec.TextValue ?? string.Empty,
                };
                DragGhostPreviewText = FormatSingleLineGhostPreview(raw);
            }
            else
            {
                DragGhostPrimaryBadge = $"#{draggedIds[0]}";
                DragGhostPreviewText = string.Empty;
            }
        }

        DraggedCardCount = draggedIds.Count;
        DragGhostHasValidTarget = false;
        DragGhostActionHint = _loc.Get("Str.Drag.HintDefault");
        IsCardDragGhostVisible = true;
    }

    public void SetCardDragGhostTemporarilyHidden(bool hidden)
    {
        if (hidden)
        {
            IsCardDragGhostVisible = false;
        }
        else if (_draggedCardCount > 0)
        {
            IsCardDragGhostVisible = true;
        }
    }

    public void EndCardDragVisual()
    {
        ClearAllDragVisualStates();
    }

    public void SetLibraryDropHighlight(LibraryTabViewModel? targetLibrary)
    {
        foreach (var card in ActiveVisibleList)
        {
            card.IsDropInsertBefore = false;
            card.IsDropInsertAfter = false;
        }
        foreach (var tab in Libraries)
        {
            tab.IsDragOverTarget = targetLibrary is not null && tab.Id == targetLibrary.Id;
        }

        if (targetLibrary is not null)
        {
            DragGhostHasValidTarget = true;
            DragGhostActionHint = _loc.Format("Str.Drag.HintMoveToLibrary", targetLibrary.DisplayName);
        }
        else
        {
            DragGhostHasValidTarget = false;
            if (IsCardDragGhostVisible)
            {
                DragGhostActionHint = _loc.Get("Str.Drag.HintDefault");
            }
        }
    }

    public void SetCardDropIndicator(ContentCardViewModel? targetCard, bool insertBefore)
    {
        foreach (var tab in Libraries)
        {
            tab.IsDragOverTarget = false;
        }
        foreach (var card in ActiveVisibleList)
        {
            if (targetCard is not null && card.Id == targetCard.Id)
            {
                card.IsDropInsertBefore = insertBefore;
                card.IsDropInsertAfter = !insertBefore;
            }
            else
            {
                card.IsDropInsertBefore = false;
                card.IsDropInsertAfter = false;
            }
        }

        if (targetCard is not null)
        {
            DragGhostHasValidTarget = true;
            DragGhostActionHint = _loc.Get("Str.Drag.HintInsertHere");
        }
        else
        {
            DragGhostHasValidTarget = false;
            if (IsCardDragGhostVisible)
            {
                DragGhostActionHint = _loc.Get("Str.Drag.HintDefault");
            }
        }
    }

    public void ClearDragTargetVisualStates()
    {
        foreach (var tab in Libraries)
        {
            tab.IsDragOverTarget = false;
        }
        foreach (var card in ActiveVisibleList)
        {
            card.IsDropInsertBefore = false;
            card.IsDropInsertAfter = false;
        }
        DragGhostHasValidTarget = false;
        if (IsCardDragGhostVisible)
        {
            DragGhostActionHint = _loc.Get("Str.Drag.HintDefault");
        }
    }

    public void ClearAllDragVisualStates()
    {
        foreach (var tab in Libraries)
        {
            tab.IsDragOverTarget = false;
        }
        foreach (var card in ActiveVisibleList)
        {
            card.IsDropInsertBefore = false;
            card.IsDropInsertAfter = false;
            card.IsDraggingSource = false;
        }

        _activeDragCardMeta = null;
        IsCardDragGhostVisible = false;
        DraggedCardCount = 0;
        DragGhostHasValidTarget = false;
        DragGhostActionHint = string.Empty;
        DragGhostPrimaryBadge = string.Empty;
        DragGhostPreviewText = string.Empty;
    }

    public void TriggerLibraryDropSuccessPulse(long targetLibraryId)
    {
        _libraryDropPulseTimer?.Stop();
        _libraryDropPulseTimer = null;

        LibraryTabViewModel? pulsedTab = null;
        foreach (var tab in Libraries)
        {
            var isTarget = tab.Id == targetLibraryId;
            tab.IsDropSuccessPulse = isTarget;
            if (isTarget)
            {
                pulsedTab = tab;
            }
        }

        if (pulsedTab is null) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        var timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(320),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            pulsedTab.IsDropSuccessPulse = false;
            if (ReferenceEquals(_libraryDropPulseTimer, timer))
            {
                _libraryDropPulseTimer = null;
            }
        };
        _libraryDropPulseTimer = timer;
        timer.Start();
    }

    public void TriggerCardDropLandingHighlight(IReadOnlyCollection<long> movedCardIds)
    {
        _cardLandingHighlightTimer?.Stop();
        _cardLandingHighlightTimer = null;

        if (movedCardIds is null || movedCardIds.Count == 0) return;

        var highlightedCards = new List<ContentCardViewModel>();
        foreach (var card in ActiveVisibleList)
        {
            var isMoved = movedCardIds.Contains(card.Id);
            card.IsDropLandingHighlight = isMoved;
            if (isMoved)
            {
                highlightedCards.Add(card);
            }
        }

        if (highlightedCards.Count == 0) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        var timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(360),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            foreach (var c in highlightedCards)
            {
                c.IsDropLandingHighlight = false;
            }
            if (ReferenceEquals(_cardLandingHighlightTimer, timer))
            {
                _cardLandingHighlightTimer = null;
            }
        };
        _cardLandingHighlightTimer = timer;
        timer.Start();
    }

    private static string FormatSingleLineGhostPreview(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var collapsed = string.Join(" ", raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length > 64 ? collapsed[..64] + "…" : collapsed;
    }

    public bool CanDropCardsOnLibrary(IReadOnlyList<long> contentIds, LibraryTabViewModel? targetLibrary)
    {
        if (contentIds is null || contentIds.Count == 0 || targetLibrary is null) return false;

        // Hot path during active 60fps drag: O(K) against pre-cached drag metadata with zero dictionary rebuilds and zero DB calls.
        var cache = _activeDragCardMeta;
        if (cache is not null && cache.Count > 0)
        {
            var seenCached = new HashSet<long>();
            var cachedTransferCount = 0;
            var allHit = true;
            foreach (var id in contentIds)
            {
                if (!seenCached.Add(id)) continue;
                if (cache.TryGetValue(id, out var meta))
                {
                    if (meta.LibraryId != targetLibrary.Id)
                    {
                        cachedTransferCount++;
                    }
                }
                else
                {
                    allHit = false;
                    break;
                }
            }

            if (allHit)
            {
                return cachedTransferCount > 0 &&
                       (targetLibrary.ItemCount + cachedTransferCount <= PressInsertConstants.MaxLibraryContentItems);
            }
        }

        var visibleById = ActiveVisibleList.ToDictionary(c => c.Id);
        var seen = new HashSet<long>();
        var transferableCount = 0;

        foreach (var id in contentIds)
        {
            if (!seen.Add(id)) continue;

            if (visibleById.TryGetValue(id, out var visibleCard))
            {
                if (visibleCard.LibraryId != targetLibrary.Id)
                {
                    transferableCount++;
                }
                continue;
            }

            var rec = _services.Database.GetContent(id);
            if (rec is not null && rec.LibraryId != targetLibrary.Id)
            {
                transferableCount++;
            }
        }

        return transferableCount > 0 &&
               (targetLibrary.ItemCount + transferableCount <= PressInsertConstants.MaxLibraryContentItems);
    }

    public int TransferCardsToLibrary(IReadOnlyList<long> contentIds, LibraryTabViewModel? targetLibrary)
    {
        if (contentIds is null || contentIds.Count == 0 || targetLibrary is null)
        {
            ClearAllDragVisualStates();
            return 0;
        }

        var targetLimit = PressInsertConstants.MaxLibraryContentItems;
        var distinctIds = new List<long>(contentIds.Count);
        var rejectedForCapacity = false;
        var actualMoved = 0;

        try
        {
            using var pauseMonitor = _services.ClipboardMonitor.PauseMonitoring();
            lock (ClipboardWriteGate)
            {
                var seen = new HashSet<long>();
                foreach (var id in contentIds)
                {
                    if (!seen.Add(id)) continue;
                    var existing = _services.Database.GetContent(id);
                    if (existing is not null && existing.LibraryId != targetLibrary.Id)
                    {
                        distinctIds.Add(id);
                    }
                }

                if (distinctIds.Count > 0)
                {
                    var currentTargetCount = _services.Database.GetContents(targetLibrary.Id).Count;
                    if (currentTargetCount + distinctIds.Count > targetLimit)
                    {
                        rejectedForCapacity = true;
                    }
                    else
                    {
                        // Transfer in reverse so the first selected item lands at the top of the target partition,
                        // preserving exact multi-selection visual order.
                        for (var i = distinctIds.Count - 1; i >= 0; i--)
                        {
                            _services.Database.TransferContentToLibrary(distinctIds[i], targetLibrary.Id);
                        }

                        var presentInTarget = _services.Database.GetContents(targetLibrary.Id)
                            .Select(c => c.Id)
                            .ToHashSet();
                        actualMoved = distinctIds.Count(id => presentInTarget.Contains(id));
                    }
                }
            }

            if (distinctIds.Count == 0)
            {
                CancelSwapMode();
                ClearAllDragVisualStates();
                return 0;
            }

            if (rejectedForCapacity)
            {
                CancelSwapMode();
                ClearAllDragVisualStates();
                _sound.PlayCancel();
                ShowToast(_loc.Format("Str.Toast.TargetLibraryFull", targetLibrary.DisplayName, targetLimit), ToastSeverity.Error);
                return 0;
            }

            CancelSwapMode();
            ClearAllDragVisualStates();
            ClearSelection();
            ReloadLibrariesAndContents(SelectedLibrary?.Id);
            if (actualMoved > 0)
            {
                TriggerLibraryDropSuccessPulse(targetLibrary.Id);
                _sound.PlaySuccess();
                ShowToast(_loc.Format("Str.Toast.CardsMovedToLibrary", actualMoved, targetLibrary.DisplayName), ToastSeverity.Success);
            }
            else
            {
                _sound.PlayCancel();
                ShowToast(_loc.Format("Str.Toast.TargetLibraryFull", targetLibrary.DisplayName, targetLimit), ToastSeverity.Error);
            }
            return actualMoved;
        }
        catch (Exception ex)
        {
            ClearAllDragVisualStates();
            ShowToast(ex.Message, ToastSeverity.Error);
            return 0;
        }
    }

    public bool CanDropCardsOnCard(IReadOnlyList<long> draggedIds, ContentCardViewModel? targetCard)
    {
        if (SelectedLibrary is null || targetCard is null || draggedIds is null || draggedIds.Count == 0)
        {
            return false;
        }

        if (IsSearchOrFilterActive || SortMode != SortMode.Manual)
        {
            return false;
        }

        var draggedSet = new HashSet<long>(draggedIds);
        if (draggedSet.Contains(targetCard.Id))
        {
            return false;
        }

        // Hot path during active 60fps drag: O(K) against pre-cached metadata with zero DB queries.
        var cache = _activeDragCardMeta;
        if (cache is not null && cache.Count > 0)
        {
            var allHit = true;
            foreach (var id in draggedSet)
            {
                if (cache.TryGetValue(id, out var meta))
                {
                    if (meta.LibraryId != targetCard.LibraryId || meta.IsStarred != targetCard.IsStarred)
                    {
                        return false;
                    }
                }
                else
                {
                    allHit = false;
                    break;
                }
            }
            if (allHit) return true;
        }

        var visibleById = ActiveVisibleList.ToDictionary(c => c.Id);
        foreach (var id in draggedSet)
        {
            if (visibleById.TryGetValue(id, out var card))
            {
                if (card.LibraryId != targetCard.LibraryId || card.IsStarred != targetCard.IsStarred)
                {
                    return false;
                }
                continue;
            }

            var rec = _services.Database.GetContent(id);
            if (rec is null || rec.LibraryId != targetCard.LibraryId || rec.IsStarred != targetCard.IsStarred)
            {
                return false;
            }
        }

        return true;
    }

    public bool ReorderCardsByDrop(IReadOnlyList<long> draggedIds, ContentCardViewModel? targetCard, bool insertBefore)
    {
        if (!CanDropCardsOnCard(draggedIds, targetCard))
        {
            ClearAllDragVisualStates();
            return false;
        }

        var target = targetCard!;
        var draggedSet = new HashSet<long>(draggedIds);
        var visualPartition = ContentList
            .Where(c => c.LibraryId == SelectedLibrary!.Id && c.IsStarred == target.IsStarred)
            .Select(c => c.Record)
            .ToList();

        var byId = visualPartition.ToDictionary(c => c.Id);
        var movingItems = new List<ContentRecord>(draggedIds.Count);
        var seen = new HashSet<long>();
        foreach (var id in draggedIds)
        {
            if (seen.Add(id) && byId.TryGetValue(id, out var rec))
            {
                movingItems.Add(rec);
            }
        }

        if (movingItems.Count == 0)
        {
            ClearAllDragVisualStates();
            return false;
        }

        var remaining = visualPartition.Where(c => !draggedSet.Contains(c.Id)).ToList();
        var targetVisualIdx = remaining.FindIndex(c => c.Id == target.Id);
        if (targetVisualIdx < 0)
        {
            ClearAllDragVisualStates();
            return false;
        }

        var insertVisualIdx = insertBefore ? targetVisualIdx : targetVisualIdx + 1;
        remaining.InsertRange(insertVisualIdx, movingItems);

        // SortMode.Manual always orders by ascending Position regardless of SortDirection.
        var updates = remaining
            .Select((item, idx) => new ContentPositionUpdate(item.Id, idx + 1))
            .ToList();

        _services.Database.UpdateContentPositions(SelectedLibrary!.Id, updates);
        CancelSwapMode();
        ClearAllDragVisualStates();
        RefreshActiveList();
        TriggerCardDropLandingHighlight(movingItems.Select(m => m.Id).ToHashSet());
        _sound.PlaySuccess();
        ShowToast(_loc.Format("Str.Swap.Moved", movingItems.Count), ToastSeverity.Success);
        return true;
    }

    public void ToggleStarSelected()
    {
        var selected = GetSelectedCards();
        if (selected.Count == 0) return;

        var targetState = selected.Any(c => !c.IsStarred);
        foreach (var card in selected)
        {
            _services.Database.UpdateContentStarred(card.Id, targetState);
        }
        RefreshActiveList();
    }

    public void ToggleStarCard(ContentCardViewModel card)
    {
        _services.Database.UpdateContentStarred(card.Id, !card.IsStarred);
        RefreshActiveList();
    }

    public void DuplicateSelected() => DuplicateCards(GetSelectedCards());

    public void DuplicateCards(IReadOnlyList<ContentCardViewModel> cards)
    {
        if (cards is null || cards.Count == 0) return;

        var count = 0;
        foreach (var card in cards)
        {
            var r = card.Record;
            _services.Database.CreateContent(new CreateContentRequest(
                LibraryId: r.LibraryId,
                ContentType: r.ContentType,
                TextValue: r.TextValue,
                FilePath: r.FilePath,
                NoteText: r.NoteText,
                Tags: r.Tags,
                UrlValue: r.UrlValue,
                ThumbnailPath: r.ThumbnailPath,
                ThumbnailFingerprint: r.ThumbnailFingerprint,
                RapidAlias: null, // Aliases are globally unique
                IsStarred: r.IsStarred));
            count++;
        }

        ReloadLibrariesAndContents(SelectedLibrary?.Id);
        ShowToast(_loc.Format("Str.Toast.Duplicated", count), ToastSeverity.Success);
    }

    public void ToggleTagFilter(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        var trimmed = tag.Trim();
        if (_activeTagFilter is not null &&
            string.Equals(_activeTagFilter, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            SetActiveTagFilter(null);
            return;
        }

        var existing = AvailableTagOptions.FirstOrDefault(o =>
            !o.IsAll && string.Equals(o.TagValue, trimmed, StringComparison.OrdinalIgnoreCase));
        SetActiveTagFilter(existing?.TagValue ?? trimmed);
    }

    public int PasteClipboardToCurrentLibrary()
    {
        if (SelectedLibrary is null) return 0;

        if (SelectedLibrary.IsClipboard)
        {
            ShowToast(_loc.Get("Str.Toast.PasteIgnoredClipboardLibrary"), ToastSeverity.Info);
            return 0;
        }

        try
        {
            var currentText = _services.ClipboardEngine.GetText();
            if (currentText is not null &&
                currentText.StartsWith(PressInsertConstants.ClipboardTestSentinel, StringComparison.Ordinal))
            {
                return 0;
            }

            // 1. Multi-file CF_HDROP support (creates 1 File card per valid existing file)
            var droppedFiles = ReadClipboardFilesForPaste();
            if (droppedFiles.Count > 0)
            {
                var createdFileIds = new List<long>();
                foreach (var rawPath in droppedFiles)
                {
                    if (string.IsNullOrWhiteSpace(rawPath)) continue;
                    var path = rawPath.Trim();
                    if (!File.Exists(path)) continue;

                    var created = _services.Database.CreateContent(new CreateContentRequest(
                        LibraryId: SelectedLibrary.Id,
                        ContentType: ContentType.File,
                        FilePath: path));
                    _thumbnailLoader.Invalidate(created.FilePath);
                    createdFileIds.Add(created.Id);
                }

                if (createdFileIds.Count > 0)
                {
                    FinalizePastedCards(createdFileIds, SelectedLibrary.Id, SelectedLibrary.DisplayName, isMultiFile: true);
                    return createdFileIds.Count;
                }
            }

            // 2. Single structured clipboard item (Text / URL / ImageBytes / FilePath)
            var item = _services.ClipboardEngine.ReadCurrentItem();
            if (item is null)
            {
                ShowToast(_loc.Get("Str.Toast.PasteEmptyClipboard"), ToastSeverity.Info);
                return 0;
            }

            if (item.TextValue is not null &&
                item.TextValue.StartsWith(PressInsertConstants.ClipboardTestSentinel, StringComparison.Ordinal))
            {
                return 0;
            }

            ContentRecord? pastedRecord = null;
            switch (item.Kind)
            {
                case ClipboardCapturedKind.Text:
                {
                    if (string.IsNullOrWhiteSpace(item.TextValue))
                    {
                        ShowToast(_loc.Get("Str.Toast.PasteEmptyClipboard"), ToastSeverity.Info);
                        return 0;
                    }
                    var text = item.TextValue.Length > PressInsertConstants.MaxTextLength
                        ? item.TextValue[..PressInsertConstants.MaxTextLength]
                        : item.TextValue;
                    pastedRecord = _services.Database.CreateContent(new CreateContentRequest(
                        LibraryId: SelectedLibrary.Id,
                        ContentType: ContentType.Text,
                        TextValue: text));
                    break;
                }

                case ClipboardCapturedKind.Url:
                {
                    var url = (item.UrlValue ?? item.TextValue ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        ShowToast(_loc.Get("Str.Toast.PasteEmptyClipboard"), ToastSeverity.Info);
                        return 0;
                    }
                    pastedRecord = _services.Database.CreateContent(new CreateContentRequest(
                        LibraryId: SelectedLibrary.Id,
                        ContentType: ContentType.Url,
                        UrlValue: url));
                    break;
                }

                case ClipboardCapturedKind.FilePath:
                {
                    var path = item.FilePath?.Trim();
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    {
                        ShowToast(_loc.Get("Str.Toast.PasteEmptyClipboard"), ToastSeverity.Info);
                        return 0;
                    }
                    pastedRecord = _services.Database.CreateContent(new CreateContentRequest(
                        LibraryId: SelectedLibrary.Id,
                        ContentType: ContentType.File,
                        FilePath: path));
                    _thumbnailLoader.Invalidate(pastedRecord.FilePath);
                    break;
                }

                case ClipboardCapturedKind.ImageBytes:
                {
                    if (item.BinaryData is null || item.BinaryData.Length == 0)
                    {
                        ShowToast(_loc.Get("Str.Toast.PasteEmptyClipboard"), ToastSeverity.Info);
                        return 0;
                    }
                    var ext = string.IsNullOrWhiteSpace(item.Extension)
                        ? "png"
                        : item.Extension.Trim().TrimStart('.').ToLowerInvariant();
                    var mediaDir = Path.Combine(
                        _services.Database.AppDataDirectory,
                        PressInsertConstants.ClipboardMediaFilesDirName);
                    Directory.CreateDirectory(mediaDir);
                    var savedPath = Path.Combine(mediaDir, $"{Guid.NewGuid():N}.{ext}");
                    File.WriteAllBytes(savedPath, item.BinaryData);

                    pastedRecord = _services.Database.CreateContent(new CreateContentRequest(
                        LibraryId: SelectedLibrary.Id,
                        ContentType: ContentType.File,
                        FilePath: savedPath));
                    _thumbnailLoader.Invalidate(pastedRecord.FilePath);
                    break;
                }
            }

            if (pastedRecord is null) return 0;

            FinalizePastedCards([pastedRecord.Id], SelectedLibrary.Id, SelectedLibrary.DisplayName, isMultiFile: false);
            return 1;
        }
        catch (Exception ex)
        {
            _logger.Warn("Clipboard", $"Ctrl+V paste-to-create failed ({ex.GetType().Name}).");
            ShowToast(ex.Message, ToastSeverity.Error);
            return 0;
        }
    }

    private IReadOnlyList<string> ReadClipboardFilesForPaste()
    {
        if (ClipboardFileListProvider is not null)
        {
            return ClipboardFileListProvider() ?? [];
        }

        if (_services.ClipboardEngine is ClipboardEngine concreteClipboard && concreteClipboard.IsFileListReady())
        {
            return concreteClipboard.GetFileList();
        }

        return [];
    }

    private void FinalizePastedCards(IReadOnlyList<long> createdIds, long libraryId, string libraryDisplayName, bool isMultiFile)
    {
        ReloadLibrariesAndContents(libraryId);

        _orderedSelectionIds.Clear();
        foreach (var id in createdIds)
        {
            if (ActiveVisibleList.Any(c => c.Id == id))
            {
                _orderedSelectionIds.Add(id);
            }
        }
        if (_orderedSelectionIds.Count > 0)
        {
            _selectionAnchorId = _orderedSelectionIds[0];
            FocusedCard = ActiveVisibleList.FirstOrDefault(c => c.Id == _orderedSelectionIds[0]);
        }
        else
        {
            _selectionAnchorId = null;
            FocusedCard = null;
        }
        SyncSelectionBadges();

        _sound.PlaySuccess();
        var toastMsg = isMultiFile && createdIds.Count > 1
            ? _loc.Format("Str.Toast.PastedFilesToLibrary", createdIds.Count, libraryDisplayName)
            : _loc.Format("Str.Toast.PastedToLibrary", libraryDisplayName);
        ShowToast(toastMsg, ToastSeverity.Success);
    }

    public void CopyCardToClipboard(ContentCardViewModel card)
    {
        using var pause = _services.ClipboardMonitor.PauseMonitoring();
        var ok = card.ContentType switch
        {
            ContentType.File when !string.IsNullOrWhiteSpace(card.Record.FilePath) && File.Exists(card.Record.FilePath)
                => _services.ClipboardEngine.SetFileList([card.Record.FilePath]),
            ContentType.Url => _services.ClipboardEngine.SetText(card.Record.UrlValue ?? string.Empty),
            _ => _services.ClipboardEngine.SetText(card.Record.TextValue ?? string.Empty),
        };

        if (ok)
        {
            _sound.PlaySuccess();
            ShowToast(_loc.Get("Str.Toast.Copied"), ToastSeverity.Success);
        }
        else
        {
            _sound.PlayCancel();
            ShowToast(_loc.Get("Str.Toast.CopyFailed"), ToastSeverity.Error);
        }
    }

    public void CopySelectedToClipboard()
    {
        var selected = GetSelectedCards();
        if (selected.Count == 0) return;

        if (selected.Count == 1)
        {
            CopyCardToClipboard(selected[0]);
            return;
        }

        using var pause = _services.ClipboardMonitor.PauseMonitoring();
        var sep = _settings.AutoAppendMultiTokenSpace ? _settings.MultiTokenSeparator : string.Empty;
        var textParts = selected.Select(c => c.ContentType switch
        {
            ContentType.Url => c.Record.UrlValue ?? string.Empty,
            ContentType.File => c.Record.FilePath ?? string.Empty,
            _ => c.Record.TextValue ?? string.Empty,
        }).Where(s => !string.IsNullOrEmpty(s)).ToList();

        var joined = string.Join(sep, textParts);
        var ok = _services.ClipboardEngine.SetText(joined);
        if (ok)
        {
            _sound.PlaySuccess();
            ShowToast(_loc.Get("Str.Toast.Copied"), ToastSeverity.Success);
        }
        else
        {
            _sound.PlayCancel();
            ShowToast(_loc.Get("Str.Toast.CopyFailed"), ToastSeverity.Error);
        }
    }

    public void CopyDirectTrigger(ContentCardViewModel card)
    {
        var trigger = card.DirectTriggerSyntax;
        using var pause = _services.ClipboardMonitor.PauseMonitoring();
        if (_services.ClipboardEngine.SetText(trigger))
        {
            _sound.PlaySuccess();
            ShowToast(_loc.Format("Str.Toast.TriggerCopied", trigger), ToastSeverity.Success);
        }
        else
        {
            _sound.PlayCancel();
            ShowToast(_loc.Get("Str.Toast.CopyFailed"), ToastSeverity.Error);
        }
    }

    public bool SelectFirstVisibleCard()
    {
        var visible = ActiveVisibleList;
        if (visible.Count == 0) return false;

        var first = visible[0];
        _orderedSelectionIds.Clear();
        _orderedSelectionIds.Add(first.Id);
        _selectionAnchorId = first.Id;
        FocusedCard = first;
        SyncSelectionBadges();
        return true;
    }

    public int ImportDroppedFiles(IReadOnlyList<string> filePaths)
    {
        if (SelectedLibrary is null || filePaths is null || filePaths.Count == 0) return 0;

        var addedIds = new List<long>();
        foreach (var raw in filePaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var path = raw.Trim();
            if (!File.Exists(path)) continue;

            try
            {
                var created = _services.Database.CreateContent(new CreateContentRequest(
                    LibraryId: SelectedLibrary.Id,
                    ContentType: ContentType.File,
                    FilePath: path));
                _thumbnailLoader.Invalidate(created.FilePath);
                addedIds.Add(created.Id);
            }
            catch (Exception ex)
            {
                _logger.Warn("Drop", $"Failed to import dropped file ({ex.GetType().Name}).");
            }
        }

        if (addedIds.Count == 0) return 0;

        var targetLibName = SelectedLibrary.DisplayName;
        ReloadLibrariesAndContents(SelectedLibrary.Id);

        _orderedSelectionIds.Clear();
        foreach (var id in addedIds)
        {
            if (ActiveVisibleList.Any(c => c.Id == id))
            {
                _orderedSelectionIds.Add(id);
            }
        }
        if (_orderedSelectionIds.Count > 0)
        {
            _selectionAnchorId = _orderedSelectionIds[0];
            FocusedCard = ActiveVisibleList.FirstOrDefault(c => c.Id == _orderedSelectionIds[0]);
        }
        else
        {
            _selectionAnchorId = null;
            FocusedCard = null;
        }
        SyncSelectionBadges();

        _sound.PlaySuccess();
        ShowToast(_loc.Format("Str.Toast.FilesDropped", addedIds.Count, targetLibName), ToastSeverity.Success);
        return addedIds.Count;
    }

    private void ToggleClipboardMonitoring()
    {
        var next = !_settings.ClipboardMonitoringEnabled;
        var faulted = false;
        try
        {
            if (next) _services.ClipboardMonitor.Start();
            else _services.ClipboardMonitor.Stop();
        }
        catch (Exception ex)
        {
            faulted = true;
            _logger.Warn("Clipboard", $"Toggle clipboard monitor failed ({ex.GetType().Name}).");
        }

        UpdateSettings(_settings with { ClipboardMonitoringEnabled = next });
        CaptureState = faulted
            ? K8CaptureState.Faulted
            : (next ? K8CaptureState.Listening : K8CaptureState.Paused);
        OnPropertyChanged(nameof(IsClipboardMonitoringEnabled));
        OnPropertyChanged(nameof(ClipboardMonitorStatusText));
        OnPropertyChanged(nameof(OledSyncStatusText));
        ShowToast(ClipboardMonitorStatusText, ToastSeverity.Info);
    }

    public IReadOnlyList<ContentCardViewModel> GetSelectedCards()
    {
        var byId = ActiveVisibleList.ToDictionary(c => c.Id);
        var list = new List<ContentCardViewModel>(_orderedSelectionIds.Count);
        foreach (var id in _orderedSelectionIds)
        {
            if (byId.TryGetValue(id, out var card))
            {
                list.Add(card);
            }
        }
        return list;
    }

    public void DeleteCards(IReadOnlyList<ContentCardViewModel> cards)
    {
        if (cards.Count == 0) return;
        foreach (var card in cards)
        {
            _services.Database.DeleteContent(card.Id);
            _orderedSelectionIds.Remove(card.Id);
        }
        ReloadLibrariesAndContents(SelectedLibrary?.Id);
        ShowToast(_loc.Get("Str.Toast.Deleted"), ToastSeverity.Info);
    }

    public Task InsertSelectedAsync()
    {
        var selected = GetSelectedCards().Select(c => c.Record).ToList();
        if (selected.Count == 0) return Task.CompletedTask;
        return ExecuteOrderedInsertWorkflowAsync(selected);
    }

    public Task InsertCardOrSelectionOnMiddleClickAsync(ContentCardViewModel card)
    {
        if (_orderedSelectionIds.Contains(card.Id) && _orderedSelectionIds.Count > 1)
        {
            return InsertSelectedAsync();
        }
        return ExecuteOrderedInsertWorkflowAsync([card.Record]);
    }

    public Task InsertSingleCardAsync(ContentCardViewModel card, TriggerMode mode = TriggerMode.Standard, IReadOnlyDictionary<string, string>? prefilledTemplateValues = null) =>
        ExecuteOrderedInsertWorkflowAsync([card.Record], mode, prefilledTemplateValues);

    public async Task ExecuteQuickInsertAsync()
    {
        var resolved = QuickInsert.TryResolveForInsert();
        if (resolved is null)
        {
            _sound.PlayCancel();
            return;
        }

        QuickInsert.Reset();
        await ExecuteOrderedInsertWorkflowAsync(resolved.Value.Contents);
    }

    public async Task<bool> ExecuteOrderedInsertWorkflowAsync(
        IReadOnlyList<ContentRecord> orderedContents,
        TriggerMode mode = TriggerMode.Standard,
        IReadOnlyDictionary<string, string>? prefilledTemplateValues = null)
    {
        if (orderedContents.Count == 0) return false;

        var target = ResolveInsertionTarget();

        // Collect unique template variables (with defaults & choices) in exact order of appearance.
        var tokens = orderedContents.Select(c => RapidToken.FromId(c.RapidId)).ToList();
        var specs = _services.TemplateEngine.CollectVariableSpecs(tokens, orderedContents);
        IReadOnlyDictionary<string, string>? templateValues = prefilledTemplateValues;

        if (specs.Count > 0 && templateValues is null)
        {
            if (PromptTemplateVariableSpecsAsync is not null)
            {
                templateValues = await PromptTemplateVariableSpecsAsync(specs, target);
            }
            else if (PromptTemplateVariablesAsync is not null)
            {
                var names = specs.Select(s => s.Name).ToList();
                templateValues = await PromptTemplateVariablesAsync(names, target);
            }

            if (templateValues is null && (PromptTemplateVariableSpecsAsync is not null || PromptTemplateVariablesAsync is not null))
            {
                _sound.PlayCancel();
                SetInsertionFeedback(K8InsertionState.Blocked, _loc.Get("Str.K8.ClipboardGuardBlocked"));
                return false;
            }
            if (templateValues is not null)
            {
                _templateMemory.Remember(templateValues);
            }
        }

        var separator = _settings.AutoAppendMultiTokenSpace ? _settings.MultiTokenSeparator : string.Empty;
        var sentenceEnd = _settings.AutoAppendMultiTokenSpace ? _settings.MultiTokenSentenceEnd : string.Empty;

        if (_settings.WindowBehavior == WindowBehavior.Minimize)
        {
            MinimizeAfterInsertRequested?.Invoke();
        }

        try
        {
            var result = await _services.PasteExecutor.ExecuteOrderedInsertAsync(
                orderedContents,
                target,
                mode,
                templateValues,
                separator,
                sentenceEnd,
                ocrTextLookup: GetCachedOcrTextByPath);

            HandleInsertResult(result, mode);
            return result.Success;
        }
        catch (Exception ex)
        {
            _sound.PlayCancel();
            SetInsertionFeedback(K8InsertionState.Blocked, ex.Message);
            ShowToast(ex.Message, ToastSeverity.Error);
            _logger.Error("Insert", "Ordered insert failed", ex);
            return false;
        }
    }

    private TargetWindowSnapshot ResolveInsertionTarget()
    {
        // 1. E2E target-state override always takes precedence when active.
        if (_services.ForegroundTracker is ForegroundTracker concreteTracker)
        {
            var e2eOverride = concreteTracker.TryReadE2ETargetOverride();
            if (e2eOverride is { HasRestorableHandle: true })
            {
                return e2eOverride;
            }
        }

        // 2. Synchronous target captured right as the global hotkey fired (before MainWindow stole focus).
        TargetWindowSnapshot? hotkeyTarget;
        lock (_hotkeyTargetSync)
        {
            hotkeyTarget = _hotkeyCapturedTarget;
        }
        if (hotkeyTarget is { HasRestorableHandle: true } &&
            !_services.ForegroundTracker.IsOwnProcessWindow(hotkeyTarget.WindowHandle))
        {
            return hotkeyTarget;
        }

        // 3. Background WinEvent foreground tracker snapshot, or live foreground fallback.
        var current = _services.ForegroundTracker.CurrentTarget;
        if (current is { HasRestorableHandle: true })
        {
            return current;
        }

        return _services.ForegroundTracker.CaptureForegroundWindow();
    }

    public void HandleInsertResult(InsertResult result, TriggerMode mode = TriggerMode.Standard)
    {
        if (result.Success)
        {
            _sound.PlaySuccess();
            if (mode == TriggerMode.PlainText)
            {
                SetInsertionFeedback(K8InsertionState.Degraded, _loc.Get("Str.K8.ClipboardGuardDegraded"));
            }
            else
            {
                SetInsertionFeedback(K8InsertionState.Confirmed, _loc.Get("Str.K8.ClipboardGuardRestored"));
            }
            if (!result.SuppressNotification)
            {
                ShowToast(_loc.Get("Str.Toast.Inserted"), ToastSeverity.Success);
            }
            return;
        }

        _sound.PlayCancel();
        if (result.DegradedToClipboard)
        {
            SetInsertionFeedback(K8InsertionState.Degraded, _loc.Get("Str.Toast.DegradedClipboard"));
        }
        else if (!result.SuppressNotification)
        {
            SetInsertionFeedback(K8InsertionState.Blocked, _loc.Get("Str.K8.ClipboardGuardBlocked"));
        }

        if (result.SuppressNotification) return;

        if (result.DegradedToClipboard)
        {
            ShowToast(_loc.Get("Str.Toast.DegradedClipboard"), ToastSeverity.Warning);
        }
        else if (result.ErrorKind == InsertErrorKind.TargetUnavailable)
        {
            ShowToast(_loc.Get("Str.Toast.NoTarget"), ToastSeverity.Warning);
        }
        else
        {
            ShowToast(result.Message, ToastSeverity.Error);
        }
    }

    public void ShowToast(string message, ToastSeverity severity = ToastSeverity.Info)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        void AddToast()
        {
            var toast = new ToastItemViewModel(message, severity);
            Toasts.Add(toast);
            LatestToastMessage = message;
            while (Toasts.Count > 4)
            {
                Toasts.RemoveAt(0);
            }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3200) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Toasts.Remove(toast);
            };
            timer.Start();
        }

        if (dispatcher.CheckAccess()) AddToast();
        else _ = dispatcher.BeginInvoke(AddToast);
    }

    public void RefreshActiveList()
    {
        var libLookup = Libraries.ToDictionary(l => l.Id, l => l.DisplayName);
        var activeSearch = IsSearchOrFilterActive;

        IReadOnlyList<ContentRecord> records;
        var effectiveSearchQuery = IsChordExpressionQuery ? string.Empty : SearchQuery.Trim();
        if (activeSearch)
        {
            var types = new List<ContentType>(3);
            if (FilterText) types.Add(ContentType.Text);
            if (FilterUrl) types.Add(ContentType.Url);
            if (FilterFile) types.Add(ContentType.File);

            var tags = _activeTagFilter is not null
                ? new[] { _activeTagFilter }
                : null;

            var searchOpts = new SearchFilterOptions(
                Query: effectiveSearchQuery,
                Scope: SearchScope,
                SelectedLibraryId: SelectedLibrary?.Id,
                ContentTypes: types.Count > 0 ? types : null,
                SelectedTags: tags,
                MatchRapidId: MatchRapidId,
                MatchRapidAlias: MatchRapidAlias,
                MatchNote: MatchNote);

            var libRecordsById = Libraries.ToDictionary(l => l.Id, l => l.Record);
            var candidatePool = SearchScope == SearchScope.Global || SelectedLibrary is null
                ? _services.Database.GetAllContents()
                : _services.Database.GetContents(SelectedLibrary.Id);

            // Offline Chinese Pinyin initials + offline Windows OCR search!
            records = ContentOrdering.FilterAndSort(
                candidatePool,
                libRecordsById,
                searchOpts,
                SortMode,
                SortDirection,
                ocrTextLookup: GetCachedOcrText,
                enablePinyinMatch: true);
        }
        else if (SelectedLibrary is not null)
        {
            records = _services.Database.SearchContents(
                new SearchFilterOptions(
                    Query: string.Empty,
                    Scope: SearchScope.Current,
                    SelectedLibraryId: SelectedLibrary.Id),
                SortMode,
                SortDirection);
        }
        else
        {
            records = [];
        }

        // Enforce Starred-above-Unstarred invariant strictly on the rendered collection as well.
        var starred = records.Where(r => r.IsStarred).ToList();
        var unstarred = records.Where(r => !r.IsStarred).ToList();
        var ordered = starred.Concat(unstarred).ToList();

        var targetCollection = activeSearch ? SearchResultsList : ContentList;
        var otherCollection = activeSearch ? ContentList : SearchResultsList;
        otherCollection.Clear();
        targetCollection.Clear();

        var hasStarred = starred.Count > 0;
        var markedFirstStarred = false;
        var markedFirstUnstarred = false;

        var activeTagFilter = _activeTagFilter;
        string FormatTagTooltip(string tag) => _loc.Format("Str.Card.TagFilterTooltipWithName", tag);

        foreach (var rec in ordered)
        {
            var payload = rec.ContentType == ContentType.Url ? rec.UrlValue : rec.ContentType == ContentType.Text ? rec.TextValue : null;
            var vars = string.IsNullOrEmpty(payload)
                ? (IReadOnlyList<string>)[]
                : _services.TemplateEngine.ExtractVariables(payload);

            var cachedOcr = GetCachedOcrText(rec);
            var ocrHit = !string.IsNullOrEmpty(effectiveSearchQuery) &&
                         !string.IsNullOrEmpty(cachedOcr) &&
                         PinyinMatcher.Matches(cachedOcr, effectiveSearchQuery);

            libLookup.TryGetValue(rec.LibraryId, out var libName);
            var vm = new ContentCardViewModel(
                rec,
                libName,
                vars,
                _thumbnailLoader,
                activeTagFilter,
                FormatTagTooltip,
                cachedOcr,
                ocrHit);
            vm.DirectTriggerTooltip = vm.HasRapidAlias
                ? _loc.Format("Str.Card.EditAliasTooltip", vm.DirectTriggerSyntax)
                : _loc.Get("Str.Card.AddAliasTooltip");
            vm.BeginEditRapidAliasCommand = new RelayCommand(() => BeginInlineEditRapidAlias(vm));
            vm.CommitEditRapidAliasCommand = new RelayCommand(() => CommitInlineRapidAliasEdit(vm, vm.EditingRapidAliasText));
            vm.CancelEditRapidAliasCommand = new RelayCommand(() => CancelInlineEditRapidAlias(vm));
            vm.AddToChordCommand = new RelayCommand(() => AddCardToChord(vm));
            vm.QuickLookCommand = new RelayCommand(() => OpenQuickLookRequested?.Invoke(vm));

            if (rec.IsStarred && !markedFirstStarred)
            {
                vm.IsFirstStarred = true;
                markedFirstStarred = true;
            }
            else if (hasStarred && !rec.IsStarred && !markedFirstUnstarred)
            {
                vm.IsFirstUnstarred = true;
                markedFirstUnstarred = true;
            }

            targetCollection.Add(vm);
        }

        // Keep selection & FocusedCard valid against current visible items (never retain stale pre-refresh VM)
        var visibleIds = new HashSet<long>(targetCollection.Select(c => c.Id));
        _orderedSelectionIds.RemoveAll(id => !visibleIds.Contains(id));
        if (FocusedCard is not null)
        {
            FocusedCard = targetCollection.FirstOrDefault(c => c.Id == FocusedCard.Id);
        }
        SyncSelectionBadges();
        SyncChordOrderBadgesOnCards();
        UpdateSwapVisuals();
        ScheduleBackgroundOcrIndexing(ordered);

        OnPropertyChanged(nameof(IsSearchOrFilterActive));
        OnPropertyChanged(nameof(IsActiveListEmpty));
        OnPropertyChanged(nameof(ActiveItemCountText));
    }

    private void RebuildAvailableTags(IReadOnlyList<ContentRecord> allContents)
    {
        var previous = _activeTagFilter;
        var allLabel = AllTagsOptionLabel;
        var uniqueTags = allContents
            .SelectMany(c => c.Tags)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AvailableTags.Clear();
        AvailableTags.Add(allLabel);
        AvailableTagOptions.Clear();
        AvailableTagOptions.Add(new TagFilterOption(null, allLabel));
        foreach (var tag in uniqueTags)
        {
            AvailableTags.Add(tag);
            AvailableTagOptions.Add(new TagFilterOption(tag, tag));
        }

        _activeTagFilter = previous is not null
            ? uniqueTags.FirstOrDefault(t => string.Equals(t, previous, StringComparison.OrdinalIgnoreCase))
            : null;
        OnPropertyChanged(nameof(ActiveTagFilter));
        OnPropertyChanged(nameof(IsTagFilterActive));
        OnPropertyChanged(nameof(SelectedTagFilter));
        OnPropertyChanged(nameof(SelectedTagFilterOption));
    }

    private void SyncSelectionBadges()
    {
        var orderMap = new Dictionary<long, int>(_orderedSelectionIds.Count);
        for (var i = 0; i < _orderedSelectionIds.Count; i++)
        {
            orderMap[_orderedSelectionIds[i]] = i + 1;
        }

        foreach (var card in ActiveVisibleList)
        {
            if (orderMap.TryGetValue(card.Id, out var order))
            {
                card.IsSelected = true;
                card.SelectionOrder = _orderedSelectionIds.Count > 1 ? order : 0;
            }
            else
            {
                card.IsSelected = false;
                card.SelectionOrder = 0;
            }
        }
        var cardLookup = ActiveVisibleList.ToDictionary(c => c.Id);
        SelectedPinChips.Clear();
        var visiblePins = Math.Min(_orderedSelectionIds.Count, 3);
        for (var i = 0; i < visiblePins; i++)
        {
            if (cardLookup.TryGetValue(_orderedSelectionIds[i], out var selectedCard))
            {
                var hasNext = i < visiblePins - 1 || _orderedSelectionIds.Count > 3;
                SelectedPinChips.Add(new SelectionPinChip($"#{i + 1} {selectedCard.ShortPinLabel}", hasNext));
            }
        }
        if (_orderedSelectionIds.Count > 3)
        {
            SelectedPinChips.Add(new SelectionPinChip($"+{_orderedSelectionIds.Count - 3}", false));
        }

        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(IsSelectionDockVisible));
        OnPropertyChanged(nameof(SelectionDockSummaryText));
        OnPropertyChanged(nameof(DockInsertButtonText));
        OnPropertyChanged(nameof(ContentListPadding));

        SyncChordFromSelectionIfAppropriate();
        SyncPrimaryCtaArbitration();
    }

    private void UpdateSwapVisuals()
    {
        var selectedSet = new HashSet<long>(_orderedSelectionIds);
        foreach (var card in ActiveVisibleList)
        {
            card.IsSwapSource = IsSwapMode && selectedSet.Contains(card.Id);
        }
        foreach (var tab in Libraries)
        {
            tab.IsSwapTarget = IsSwapMode && SelectedLibrary is not null && tab.Id != SelectedLibrary.Id;
        }
    }

    private void OnSearchStateChanged()
    {
        OnPropertyChanged(nameof(IsSearchOrFilterActive));
        RefreshActiveList();
    }

    private void ToggleQuickSettingsBar() => IsUtilityDrawerExpanded = !IsUtilityDrawerExpanded;

    private void ToggleLayoutMode()
    {
        if (!IsSplitLayoutAllowed)
        {
            if (LayoutMode != AppLayoutMode.SingleColumn)
            {
                LayoutMode = AppLayoutMode.SingleColumn;
            }
            return;
        }

        LayoutMode = LayoutMode == AppLayoutMode.SingleColumn
            ? AppLayoutMode.TwoPaneSplit
            : AppLayoutMode.SingleColumn;
    }

    private void CycleTheme()
    {
        var next = _themeManager.CycleTheme();
        UpdateSettings(_settings with { Theme = next });
        foreach (var card in ActiveVisibleList)
        {
            card.DirectTriggerTooltip = card.HasRapidAlias
                ? _loc.Format("Str.Card.EditAliasTooltip", card.DirectTriggerSyntax)
                : _loc.Get("Str.Card.AddAliasTooltip");
        }
        OnPropertyChanged(nameof(ClipboardMonitorStatusText));
        OnPropertyChanged(nameof(ActiveItemCountText));
        OnPropertyChanged(nameof(DropTargetLibraryTitle));
        OnPropertyChanged(nameof(SelectionDockSummaryText));
        OnPropertyChanged(nameof(DockInsertButtonText));
        RaiseQuickSettingsLabels();
        RaiseV4LocalizedLabels();
    }

    private void CycleSkin()
    {
        var next = _themeManager.CycleSkin();
        try
        {
            _services.Database.SetSetting(AppSkinExtensions.SettingKey, next.ToSettingValue());
        }
        catch (Exception ex)
        {
            _logger.Warn("Settings", $"Failed to persist ui_skin setting ({ex.GetType().Name}).");
        }
        OnPropertyChanged(nameof(CurrentSkin));
        foreach (var card in ActiveVisibleList)
        {
            card.DirectTriggerTooltip = card.HasRapidAlias
                ? _loc.Format("Str.Card.EditAliasTooltip", card.DirectTriggerSyntax)
                : _loc.Get("Str.Card.AddAliasTooltip");
        }
        OnPropertyChanged(nameof(ClipboardMonitorStatusText));
        OnPropertyChanged(nameof(ActiveItemCountText));
        OnPropertyChanged(nameof(DropTargetLibraryTitle));
        OnPropertyChanged(nameof(SelectionDockSummaryText));
        OnPropertyChanged(nameof(DockInsertButtonText));
        RaiseQuickSettingsLabels();
        RaiseV4LocalizedLabels();
    }

    private void ToggleLanguage()
    {
        var next = _loc.ToggleLocale();
        UpdateSettings(_settings with { Locale = next });
    }

    public void CycleWindowBehavior()
    {
        var next = _settings.WindowBehavior switch
        {
            WindowBehavior.Normal => WindowBehavior.Minimize,
            WindowBehavior.Minimize => WindowBehavior.AlwaysOnTop,
            _ => WindowBehavior.Normal,
        };
        SetWindowBehavior(next);
    }

    public void SetWindowBehavior(WindowBehavior behavior)
    {
        if (_settings.WindowBehavior == behavior) return;
        UpdateSettings(_settings with { WindowBehavior = behavior });
        OnPropertyChanged(nameof(CurrentWindowBehavior));
        RaiseQuickSettingsLabels();
        WindowBehaviorChanged?.Invoke(behavior);
    }

    private void ToggleSound()
    {
        var next = !_settings.SoundEnabled;
        _sound.IsEnabled = next;
        UpdateSettings(_settings with { SoundEnabled = next });
        OnPropertyChanged(nameof(IsSoundEnabled));
        foreach (var card in ActiveVisibleList)
        {
            card.DirectTriggerTooltip = card.HasRapidAlias
                ? _loc.Format("Str.Card.EditAliasTooltip", card.DirectTriggerSyntax)
                : _loc.Get("Str.Card.AddAliasTooltip");
        }
        OnPropertyChanged(nameof(ClipboardMonitorStatusText));
        OnPropertyChanged(nameof(ActiveItemCountText));
        OnPropertyChanged(nameof(DropTargetLibraryTitle));
        OnPropertyChanged(nameof(SelectionDockSummaryText));
        OnPropertyChanged(nameof(DockInsertButtonText));
        RaiseQuickSettingsLabels();
        RaiseV4LocalizedLabels();
    }

    private void ToggleAutoSeparator()
    {
        var next = !_settings.AutoAppendMultiTokenSpace;
        UpdateSettings(_settings with { AutoAppendMultiTokenSpace = next });
        SyncQuickInsertFormatting();
        OnPropertyChanged(nameof(AutoAppendSeparator));
        foreach (var card in ActiveVisibleList)
        {
            card.DirectTriggerTooltip = card.HasRapidAlias
                ? _loc.Format("Str.Card.EditAliasTooltip", card.DirectTriggerSyntax)
                : _loc.Get("Str.Card.AddAliasTooltip");
        }
        OnPropertyChanged(nameof(ClipboardMonitorStatusText));
        OnPropertyChanged(nameof(ActiveItemCountText));
        OnPropertyChanged(nameof(DropTargetLibraryTitle));
        OnPropertyChanged(nameof(SelectionDockSummaryText));
        OnPropertyChanged(nameof(DockInsertButtonText));
        RaiseQuickSettingsLabels();
        RaiseV4LocalizedLabels();
    }

    private void ToggleSearchScope()
    {
        SearchScope = SearchScope == SearchScope.Current ? SearchScope.Global : SearchScope.Current;
    }

    private void ToggleSortDirection()
    {
        SortDirection = SortDirection == SortDirection.Asc ? SortDirection.Desc : SortDirection.Asc;
    }

    public void ClearSearch()
    {
        _searchQuery = string.Empty;
        _searchScope = SearchScope.Current;
        _filterText = false;
        _filterUrl = false;
        _filterFile = false;
        _activeTagFilter = null;

        if (_chordDrivenByExpression)
        {
            _chordDrivenByExpression = false;
            ChordNodes.Clear();
            _hasChordSyntaxError = false;
            HasChordValidationError = false;
            ChordErrorMessage = string.Empty;
            NotifyChordStateChanged();
        }

        OnPropertyChanged(nameof(SearchQuery));
        OnPropertyChanged(nameof(IsChordExpressionQuery));
        OnPropertyChanged(nameof(SearchScope));
        OnPropertyChanged(nameof(SearchScopeButtonText));
        OnPropertyChanged(nameof(FilterText));
        OnPropertyChanged(nameof(FilterUrl));
        OnPropertyChanged(nameof(FilterFile));
        OnPropertyChanged(nameof(ActiveTagFilter));
        OnPropertyChanged(nameof(IsTagFilterActive));
        OnPropertyChanged(nameof(SelectedTagFilter));
        OnPropertyChanged(nameof(SelectedTagFilterOption));
        OnSearchStateChanged();
    }

    private void UpdateSettings(AppSettingsSnapshot updated)
    {
        _settings = updated;
        try
        {
            _services.Database.SaveSettingsSnapshot(updated);
        }
        catch (Exception ex)
        {
            _logger.Warn("Settings", $"Failed to persist settings snapshot ({ex.GetType().Name}).");
        }
    }

    private void SyncQuickInsertFormatting()
    {
        QuickInsert.UpdateFormatting(
            _settings.AutoAppendMultiTokenSpace,
            _settings.MultiTokenSeparator,
            _settings.MultiTokenSentenceEnd);
    }

    private void OnLocaleChanged(object? sender, string locale)
    {
        foreach (var tab in Libraries)
        {
            if (tab.IsClipboard)
            {
                tab.DisplayName = _loc.Get("Str.Library.ClipboardHistory");
            }
        }
        if (AvailableTags.Count > 0)
        {
            AvailableTags[0] = AllTagsOptionLabel;
        }
        if (AvailableTagOptions.Count > 0 && AvailableTagOptions[0].IsAll)
        {
            AvailableTagOptions[0] = new TagFilterOption(null, AllTagsOptionLabel);
        }
        OnPropertyChanged(nameof(SelectedTagFilter));
        OnPropertyChanged(nameof(SelectedTagFilterOption));
        foreach (var card in ActiveVisibleList)
        {
            card.DirectTriggerTooltip = card.HasRapidAlias
                ? _loc.Format("Str.Card.EditAliasTooltip", card.DirectTriggerSyntax)
                : _loc.Get("Str.Card.AddAliasTooltip");
            foreach (var chip in card.TagChips)
            {
                chip.TooltipText = _loc.Format("Str.Card.TagFilterTooltipWithName", chip.Name);
            }
        }
        OnPropertyChanged(nameof(ClipboardMonitorStatusText));
        OnPropertyChanged(nameof(ActiveItemCountText));
        OnPropertyChanged(nameof(DropTargetLibraryTitle));
        OnPropertyChanged(nameof(SelectionDockSummaryText));
        OnPropertyChanged(nameof(DockInsertButtonText));
        RaiseQuickSettingsLabels();
        RaiseV4LocalizedLabels();
    }

    private void OnEffectiveThemeChanged(object? sender, bool isDark) => RaiseQuickSettingsLabels();

    private void OnEffectiveSkinChanged(object? sender, AppSkin skin)
    {
        OnPropertyChanged(nameof(CurrentSkin));
        OnPropertyChanged(nameof(UseTwoColumnBento));
        OnPropertyChanged(nameof(ContentListPadding));
        foreach (var card in ActiveVisibleList)
        {
            card.DirectTriggerTooltip = card.HasRapidAlias
                ? _loc.Format("Str.Card.EditAliasTooltip", card.DirectTriggerSyntax)
                : _loc.Get("Str.Card.AddAliasTooltip");
        }
        OnPropertyChanged(nameof(ClipboardMonitorStatusText));
        OnPropertyChanged(nameof(ActiveItemCountText));
        OnPropertyChanged(nameof(DropTargetLibraryTitle));
        OnPropertyChanged(nameof(SelectionDockSummaryText));
        OnPropertyChanged(nameof(DockInsertButtonText));
        RaiseQuickSettingsLabels();
        RaiseV4LocalizedLabels();
    }

    private void RaiseQuickSettingsLabels()
    {
        OnPropertyChanged(nameof(ThemeButtonText));
        OnPropertyChanged(nameof(ThemeShortButtonText));
        OnPropertyChanged(nameof(SkinButtonText));
        OnPropertyChanged(nameof(LanguageButtonText));
        OnPropertyChanged(nameof(WindowModeButtonText));
        OnPropertyChanged(nameof(SoundButtonText));
        OnPropertyChanged(nameof(SoundIconGlyph));
        OnPropertyChanged(nameof(OledSyncStatusText));
        OnPropertyChanged(nameof(AutoSeparatorButtonText));
        OnPropertyChanged(nameof(SearchScopeButtonText));
    }

    private static int IndexOfCard(ObservableCollection<ContentCardViewModel> list, long contentId)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Id == contentId) return i;
        }
        return -1;
    }

    public void Dispose()
    {
        DisposeV4Features();
        _libraryDropPulseTimer?.Stop();
        _libraryDropPulseTimer = null;
        _cardLandingHighlightTimer?.Stop();
        _cardLandingHighlightTimer = null;
        _loc.LocaleChanged -= OnLocaleChanged;
        _themeManager.EffectiveThemeChanged -= OnEffectiveThemeChanged;
        _themeManager.EffectiveSkinChanged -= OnEffectiveSkinChanged;
        QuickInsert.Dispose();
    }
}
