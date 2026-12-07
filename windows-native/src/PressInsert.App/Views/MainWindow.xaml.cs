using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PressInsert.App.Services;
using PressInsert.App.ViewModels;
using PressInsert.App.Views.Dialogs;
using PressInsert.Core.Contracts;

namespace PressInsert.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _geometrySaveDebounce;
    private uint _wakeWindowMessage;
    private HwndSource? _hwndSource;
    private bool _allowClose;
    private bool _isLoaded;
    private Point? _cardDragStartPoint;
    private ContentCardViewModel? _cardDragCandidate;
    private ContentCardViewModel? _pendingSingleSelectCard;
    private Point? _lastDragGhostCursorPosition;
    private bool _isInternalCardDragging;

    internal Func<IReadOnlyList<ContentCardViewModel>, bool>? ConfirmDeleteCardsOverrideForTest { get; set; }
    internal Action<ContentRecord>? OpenEditContentOverrideForTest { get; set; }
    internal Action<LibraryTabViewModel>? OpenRenameLibraryOverrideForTest { get; set; }
    internal Action<ContentCardViewModel>? OpenQuickLookOverrideForTest { get; set; }

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
        _viewModel.OpenQuickLookRequested = OpenQuickLookForCard;

        _geometrySaveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _geometrySaveDebounce.Tick += OnSaveGeometryTick;

        WindowGeometryHelper.ApplyClampedGeometry(this, _viewModel.Settings.WindowGeometry);
        ApplyWindowBehavior(_viewModel.CurrentWindowBehavior);

        Loaded += OnMainWindowLoaded;
        Closed += (_, _) => _hwndSource?.RemoveHook(WndProc);
    }

    public void RegisterWakeMessage(uint wakeWindowMessage)
    {
        _wakeWindowMessage = wakeWindowMessage;
        AttachWakeHookIfReady(ensureHandle: true);
    }

    private void AttachWakeHookIfReady(bool ensureHandle = false)
    {
        if (_wakeWindowMessage == 0 || _hwndSource is not null) return;
        var helper = new WindowInteropHelper(this);
        var handle = ensureHandle ? helper.EnsureHandle() : helper.Handle;
        if (handle == nint.Zero) return;
        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(WndProc);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_wakeWindowMessage != 0 && (uint)msg == _wakeWindowMessage)
        {
            ShowAndActivate();
            handled = true;
        }
        return nint.Zero;
    }

    public void AllowFinalClose() => _allowClose = true;

    public void ApplyWindowBehavior(WindowBehavior behavior)
    {
        Topmost = behavior == WindowBehavior.AlwaysOnTop;
    }

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        WindowGeometryHelper.ForceForegroundActivate(this);
        ApplyWindowBehavior(_viewModel.CurrentWindowBehavior);
        FocusActiveList();
    }

    private void FocusActiveList()
    {
        var activeList = _viewModel.IsSearchOrFilterActive ? SearchResultsListBox : ContentListBox;
        DisableImeOnElement(activeList);
        activeList.Focus();
        Keyboard.Focus(activeList);
    }

    private void OnWindowPreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is DependencyObject target && !IsTextEditorControl(target))
        {
            DisableImeOnElement(target);
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        var focused = Keyboard.FocusedElement as DependencyObject;
        if (focused is null || ReferenceEquals(focused, this))
        {
            FocusActiveList();
            return;
        }

        if (!IsTextEditorControl(focused))
        {
            DisableImeOnElement(focused);
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        ResetCardDragTracking();
        if (!_isInternalCardDragging)
        {
            EndCardDragSessionVisual();
        }
    }

    private static bool IsTextEditorControl(DependencyObject element) =>
        element is TextBoxBase or PasswordBox;

    private static void DisableImeOnElement(DependencyObject element)
    {
        if (InputMethod.GetIsInputMethodEnabled(element))
        {
            InputMethod.SetIsInputMethodEnabled(element, false);
        }
        if (InputMethod.GetPreferredImeState(element) != InputMethodState.Off)
        {
            InputMethod.SetPreferredImeState(element, InputMethodState.Off);
        }
    }

    public void HideToTray()
    {
        _viewModel.QuickInsert.Reset();
        _viewModel.CancelSwapMode();
        Hide();
    }

    private void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        UpdateCompactSidebarMode(ActualWidth);
        AttachWakeHookIfReady();
        _viewModel.ThemeManager.ApplyToWindow(this, enableMica: true, roundedCorners: true);
        FocusActiveList();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        SaveWindowGeometryNow();

        if (!_allowClose)
        {
            e.Cancel = true;
            HideToTray();
        }
    }

    private void OnWindowBoundsChanged(object? sender, EventArgs e)
    {
        UpdateCompactSidebarMode(ActualWidth);
        if (!_isLoaded) return;
        _geometrySaveDebounce.Stop();
        _geometrySaveDebounce.Start();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateCompactSidebarMode(sizeInfo.NewSize.Width);
    }

    private void UpdateCompactSidebarMode(double width)
    {
        if (width > 0)
        {
            _viewModel.UpdateWindowWidth(width);
        }
    }

    private void OnSelectionCommandDockSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewModel.UpdateSelectionDockHeight(e.NewSize.Height);
    }

    private void OnSaveGeometryTick(object? sender, EventArgs e)
    {
        _geometrySaveDebounce.Stop();
        SaveWindowGeometryNow();
    }

    private void SaveWindowGeometryNow()
    {
        try
        {
            var geom = WindowGeometryHelper.CaptureGeometry(this);
            var current = _viewModel.Services.Database.LoadSettingsSnapshot();
            _viewModel.Services.Database.SaveSettingsSnapshot(current with { WindowGeometry = geom });
        }
        catch (Exception ex)
        {
            _viewModel.Logger.Warn("Window", $"Failed to persist geometry ({ex.GetType().Name}).");
        }
    }

    // -----------------------------------------------------------------------
    // Keyboard shortcuts & Quick Insert (InputIndicator) capture
    // -----------------------------------------------------------------------

    private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var focusedInTextInput = IsKeyboardFocusInsideTextInput();

        // Quick Insert overlay takes priority when open
        if (_viewModel.QuickInsert.IsOpen)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _viewModel.QuickInsert.Reset();
                _viewModel.Sound.PlayCancel();
                return;
            }
            if (e.Key == Key.Back)
            {
                e.Handled = true;
                _viewModel.QuickInsert.Backspace();
                return;
            }
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await _viewModel.ExecuteQuickInsertAsync();
                return;
            }
            // Let printable characters continue to PreviewTextInput while blocking main-list shortcuts.
            return;
        }

        var mods = Keyboard.Modifiers;
        var ctrl = (mods & ModifierKeys.Control) == ModifierKeys.Control;
        var shift = (mods & ModifierKeys.Shift) == ModifierKeys.Shift;
        var alt = (mods & ModifierKeys.Alt) == ModifierKeys.Alt;

        // Escape works even inside SearchInputBox, inline Rapid ID/Alias editors, or ComboBoxes
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (Keyboard.FocusedElement is TextBox { DataContext: ContentCardViewModel editingCard })
            {
                if (editingCard.IsEditingRapidAlias)
                {
                    _viewModel.CancelInlineEditRapidAlias(editingCard);
                    FocusActiveList();
                    return;
                }
                if (editingCard.IsEditingRapidId)
                {
                    _viewModel.CancelInlineEditRapidId(editingCard);
                    FocusActiveList();
                    return;
                }
            }
            if (_viewModel.IsSwapMode)
            {
                _viewModel.CancelSwapMode();
            }
            else if (focusedInTextInput)
            {
                if (SearchInputBox.IsKeyboardFocusWithin && _viewModel.IsSearchOrFilterActive)
                {
                    _viewModel.ClearSearch();
                }
                Keyboard.ClearFocus();
                FocusActiveList();
            }
            else if (_viewModel.IsSearchOrFilterActive)
            {
                _viewModel.ClearSearch();
                FocusActiveList();
            }
            else
            {
                _viewModel.ClearSelection();
                FocusActiveList();
            }
            return;
        }

        // Global in-app Ctrl shortcuts (safe even when search box is focused)
        if (ctrl && !alt)
        {
            if (!shift && e.Key == Key.Enter && _viewModel.IsChordRailExpanded)
            {
                e.Handled = true;
                await _viewModel.LaunchChordAsync();
                return;
            }
            if (!shift && e.Key == Key.F)
            {
                e.Handled = true;
                SearchInputBox.Focus();
                Keyboard.Focus(SearchInputBox);
                SearchInputBox.SelectAll();
                return;
            }
            if (shift && e.Key == Key.N)
            {
                e.Handled = true;
                OpenCreateLibraryDialog();
                return;
            }
            if (!shift && e.Key == Key.N)
            {
                e.Handled = true;
                OpenCreateContentDialog();
                return;
            }
            if (!shift && e.Key == Key.W)
            {
                e.Handled = true;
                _viewModel.CycleWindowBehavior();
                return;
            }
            if (!shift && e.Key == Key.B)
            {
                e.Handled = true;
                _viewModel.ToggleAutoSeparatorCommand.Execute(null);
                return;
            }
            if (!shift && e.Key == Key.R)
            {
                e.Handled = true;
                _viewModel.ReloadAll();
                return;
            }
        }

        // Raycast flow: Down arrow inside SearchInput jumps straight to first visible card (IME off -> Enter inserts!)
        if (!ctrl && !alt && !shift && e.Key == Key.Down && SearchInputBox.IsKeyboardFocusWithin)
        {
            if (_viewModel.SelectFirstVisibleCard())
            {
                e.Handled = true;
                FocusActiveList();
                ScrollFocusedCardIntoView();
                return;
            }
        }

        // Space Quick Look: ONLY when focus is outside TextBox/PasswordBox/ComboBox/Button/Slider/MenuItem!
        if (!ctrl && !alt && !shift && e.Key == Key.Space)
        {
            if (TryHandleSpaceQuickLook())
            {
                e.Handled = true;
                return;
            }
        }

        // Do not hijack typing or selection navigation while inside TextBox/ComboBox
        if (focusedInTextInput) return;

        if (ctrl && !alt)
        {
            switch (e.Key)
            {
                case Key.A:
                    e.Handled = true;
                    _viewModel.ToggleSelectAll();
                    return;
                case Key.C:
                    if (!shift && _viewModel.SelectedCount > 0)
                    {
                        e.Handled = true;
                        _viewModel.CopySelectedToClipboard();
                    }
                    return;
                case Key.V:
                    if (!shift)
                    {
                        e.Handled = true;
                        _viewModel.PasteClipboardToCurrentLibrary();
                        ScrollFocusedCardIntoView();
                    }
                    return;
                case Key.S:
                    e.Handled = true;
                    _viewModel.ToggleSwapMode();
                    return;
                case Key.M:
                    e.Handled = true;
                    _viewModel.ToggleStarSelected();
                    return;
                case Key.D:
                    e.Handled = true;
                    _viewModel.DuplicateSelected();
                    return;
                case Key.Left:
                    e.Handled = true;
                    _viewModel.ReorderSelectedCustomLibrary(-1);
                    return;
                case Key.Right:
                    e.Handled = true;
                    _viewModel.ReorderSelectedCustomLibrary(1);
                    return;
            }
        }

        if (!ctrl && !alt)
        {
            switch (e.Key)
            {
                case Key.Left:
                    e.Handled = true;
                    _viewModel.SwitchLibraryByDelta(-1);
                    return;
                case Key.Right:
                    e.Handled = true;
                    _viewModel.SwitchLibraryByDelta(1);
                    return;
                case Key.Up:
                    e.Handled = true;
                    _viewModel.NavigateSelection(-1, extendRange: shift);
                    ScrollFocusedCardIntoView();
                    return;
                case Key.Down:
                    e.Handled = true;
                    _viewModel.NavigateSelection(1, extendRange: shift);
                    ScrollFocusedCardIntoView();
                    return;
                case Key.Home:
                    e.Handled = true;
                    _viewModel.NavigateSelectionHome(extendRange: shift);
                    ScrollFocusedCardIntoView();
                    return;
                case Key.End:
                    e.Handled = true;
                    _viewModel.NavigateSelectionEnd(extendRange: shift);
                    ScrollFocusedCardIntoView();
                    return;
                case Key.PageUp:
                    e.Handled = true;
                    _viewModel.NavigateSelection(-5, extendRange: shift);
                    ScrollFocusedCardIntoView();
                    return;
                case Key.PageDown:
                    e.Handled = true;
                    _viewModel.NavigateSelection(5, extendRange: shift);
                    ScrollFocusedCardIntoView();
                    return;
                case Key.Delete:
                    if (!shift && _viewModel.SelectedCount > 0)
                    {
                        e.Handled = true;
                        DeleteSelectedWithConfirm();
                    }
                    return;
                case Key.F2:
                    if (!shift && TryHandleF2Shortcut(e.OriginalSource as DependencyObject))
                    {
                        e.Handled = true;
                    }
                    return;
                case Key.Enter:
                    if (_viewModel.SelectedCount > 0)
                    {
                        e.Handled = true;
                        await _viewModel.InsertSelectedAsync();
                    }
                    return;
            }
        }
    }

    private void OnWindowPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text) || IsKeyboardFocusInsideTextInput())
        {
            return;
        }

        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            return;
        }

        foreach (var ch in e.Text)
        {
            if (_viewModel.QuickInsert.IsOpen && (ch == '+' || ch == ','))
            {
                _viewModel.QuickInsert.ConfirmCurrentTokenSeparator();
                e.Handled = true;
            }
            else if (QuickInsertViewModel.IsTokenChar(ch))
            {
                _viewModel.QuickInsert.AppendChar(ch);
                e.Handled = true;
            }
        }
    }

    private static bool IsKeyboardFocusInsideTextInput()
    {
        var focused = Keyboard.FocusedElement;
        return focused is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem;
    }

    internal static bool IsElementInsideInteractiveControl(DependencyObject? element)
    {
        var current = element;
        while (current is not null)
        {
            if (current is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem or ButtonBase or Slider or MenuItem)
            {
                return true;
            }
            if (current is Window)
            {
                return false;
            }
            current = GetSafeParent(current);
        }
        return false;
    }

    internal bool TryHandleSpaceQuickLook(DependencyObject? focusedElement = null)
    {
        if (_viewModel.QuickInsert.IsOpen) return false;
        var focused = focusedElement ?? Keyboard.FocusedElement as DependencyObject;
        if (IsElementInsideInteractiveControl(focused)) return false;

        var targetCard = _viewModel.FocusedCard
            ?? _viewModel.GetSelectedCards().LastOrDefault()
            ?? _viewModel.ActiveVisibleList.FirstOrDefault();
        if (targetCard is null) return false;

        OpenQuickLookForCard(targetCard);
        return true;
    }

    private async void OnSearchInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Alt) != 0) return;

        if (_viewModel.IsChordExpressionQuery)
        {
            e.Handled = true;
            await _viewModel.LaunchChordAsync();
            return;
        }

        if (_viewModel.SelectFirstVisibleCard())
        {
            e.Handled = true;
            FocusActiveList();
            ScrollFocusedCardIntoView();
        }
    }

    private void OnChordNodeMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChordNodeViewModel { ContentId: long id } })
        {
            _viewModel.SetResonantCard(id);
        }
    }

    private void OnChordNodeMouseLeave(object sender, MouseEventArgs e)
    {
        _viewModel.SetResonantCard(null);
    }

    private void ScrollFocusedCardIntoView()
    {
        if (_viewModel.FocusedCard is null) return;
        var activeList = _viewModel.IsSearchOrFilterActive ? SearchResultsListBox : ContentListBox;
        activeList.ScrollIntoView(_viewModel.FocusedCard);
    }

    // -----------------------------------------------------------------------
    // Library Bar Interactions
    // -----------------------------------------------------------------------

    private void OnLibraryTabMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibraryTabViewModel tab })
        {
            _viewModel.OnLibraryTabClicked(tab);
            FocusActiveList();
        }
    }

    private void OnLibraryTabsPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv && HandleLibraryStripMouseWheel(sv, e.Delta))
        {
            e.Handled = true;
        }
    }

    internal bool HandleLibraryStripMouseWheel(ScrollViewer sv, int delta)
    {
        if (!_viewModel.IsSingleColumnMode || sv.ScrollableWidth <= 0 || delta == 0)
        {
            return false;
        }

        var step = -(delta / 2.5);
        var nextOffset = Math.Clamp(sv.HorizontalOffset + step, 0, sv.ScrollableWidth);
        sv.ScrollToHorizontalOffset(nextOffset);
        return true;
    }

    private void OnLibraryTabContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget: FrameworkElement { DataContext: LibraryTabViewModel tab } } menu)
        {
            PopulateLibraryTabContextMenu(menu, tab);
        }
    }

    internal void PopulateLibraryTabContextMenu(ContextMenu menu, LibraryTabViewModel tab)
    {
        menu.Tag = tab;
        foreach (var item in menu.Items)
        {
            if (item is not MenuItem mi) continue;
            mi.DataContext = tab;
            switch (mi.Tag as string)
            {
                case "LibRename":
                    mi.IsEnabled = !tab.IsClipboard;
                    break;
                case "LibClear":
                    mi.IsEnabled = true;
                    break;
                case "LibDelete":
                    mi.IsEnabled = !tab.IsClipboard;
                    break;
                case "LibMoveEarlier":
                    mi.IsEnabled = _viewModel.CanReorderCustomLibrary(tab, -1);
                    break;
                case "LibMoveLater":
                    mi.IsEnabled = _viewModel.CanReorderCustomLibrary(tab, 1);
                    break;
            }
        }
    }

    private void OnLibraryTabMenuRenameClick(object sender, RoutedEventArgs e)
    {
        if (TryGetLibraryTabFromMenuItem(sender) is { IsClipboard: false } tab)
        {
            OpenRenameLibraryDialog(tab);
        }
    }

    private void OnLibraryTabMenuClearClick(object sender, RoutedEventArgs e)
    {
        if (TryGetLibraryTabFromMenuItem(sender) is { } tab)
        {
            ConfirmAndClearLibrary(tab);
        }
    }

    private void OnLibraryTabMenuDeleteClick(object sender, RoutedEventArgs e)
    {
        if (TryGetLibraryTabFromMenuItem(sender) is { IsClipboard: false } tab)
        {
            ConfirmAndDeleteLibrary(tab);
        }
    }

    private void OnLibraryTabMenuMoveEarlierClick(object sender, RoutedEventArgs e)
    {
        if (TryGetLibraryTabFromMenuItem(sender) is { IsClipboard: false } tab)
        {
            _viewModel.ReorderCustomLibrary(tab, -1);
            FocusActiveList();
        }
    }

    private void OnLibraryTabMenuMoveLaterClick(object sender, RoutedEventArgs e)
    {
        if (TryGetLibraryTabFromMenuItem(sender) is { IsClipboard: false } tab)
        {
            _viewModel.ReorderCustomLibrary(tab, 1);
            FocusActiveList();
        }
    }

    private void OnCreateLibraryClick(object sender, RoutedEventArgs e) => OpenCreateLibraryDialog();

    private void OpenCreateLibraryDialog()
    {
        var dialog = new LibraryNameDialog(_viewModel.Localization.Get("Str.Library.New")) { Owner = this };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.CreateLibrary(dialog.LibraryName);
        }
        FocusActiveList();
    }

    private void OnRenameLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedLibrary is { IsClipboard: false } tab)
        {
            OpenRenameLibraryDialog(tab);
        }
    }

    private void OpenRenameLibraryDialog(LibraryTabViewModel tab)
    {
        if (tab.IsClipboard) return;
        if (OpenRenameLibraryOverrideForTest is not null)
        {
            OpenRenameLibraryOverrideForTest(tab);
            return;
        }

        var dialog = new LibraryNameDialog(
            _viewModel.Localization.Get("Str.Library.Rename"),
            tab.Record.Name)
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.RenameLibrary(tab, dialog.LibraryName);
        }
        FocusActiveList();
    }

    private void OnClearLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedLibrary is { } tab)
        {
            ConfirmAndClearLibrary(tab);
        }
    }

    private void ConfirmAndClearLibrary(LibraryTabViewModel tab)
    {
        var dialog = new ConfirmDialog(
            _viewModel.Localization.Get("Str.Library.ConfirmClearTitle"),
            _viewModel.Localization.Format("Str.Library.ConfirmClearMessage", tab.DisplayName),
            _viewModel.Localization.Get("Str.Clear"))
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.ClearLibrary(tab);
        }
        FocusActiveList();
    }

    private void OnDeleteLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedLibrary is { IsClipboard: false } tab)
        {
            ConfirmAndDeleteLibrary(tab);
        }
    }

    private void ConfirmAndDeleteLibrary(LibraryTabViewModel tab)
    {
        if (tab.IsClipboard) return;
        var dialog = new ConfirmDialog(
            _viewModel.Localization.Get("Str.Library.ConfirmDeleteTitle"),
            _viewModel.Localization.Format("Str.Library.ConfirmDeleteMessage", tab.DisplayName),
            _viewModel.Localization.Get("Str.Delete"))
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.DeleteLibrary(tab);
        }
        FocusActiveList();
    }

    // -----------------------------------------------------------------------
    // Content Card Mouse, Inline Edit & Context Menu Interactions
    // -----------------------------------------------------------------------

    private async void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ContentCardViewModel card }) return;
        if (IsClickInsideInteractiveChild(e.OriginalSource as DependencyObject)) return;
        if (card.IsEditingRapidId || card.IsEditingRapidAlias) return;

        FocusActiveList();
        var ctrl = IsCtrlModifierDown();
        var shift = IsShiftModifierDown();

        if (e.ClickCount >= 2 && !ctrl && !shift && !_viewModel.IsSwapMode)
        {
            ResetCardDragTracking();
            _viewModel.HandleCardClick(card, isCtrl: false, isShift: false);
            e.Handled = true;
            await _viewModel.InsertSingleCardAsync(card);
            return;
        }

        if (_viewModel.IsSwapMode || ctrl || shift)
        {
            ResetCardDragTracking();
            _viewModel.HandleCardClick(card, ctrl, shift);
            e.Handled = true;
            return;
        }

        // Plain left-button down: arm drag tracking. If clicking a card that is already part of
        // a multi-selection, defer collapsing selection to MouseLeftButtonUp so dragging moves
        // the entire multi-selection in order.
        _cardDragStartPoint = e.GetPosition(this);
        _cardDragCandidate = card;

        if (card.IsSelected && _viewModel.SelectedCount > 1)
        {
            _pendingSingleSelectCard = card;
        }
        else
        {
            _pendingSingleSelectCard = null;
            _viewModel.HandleCardClick(card, isCtrl: false, isShift: false);
        }

        e.Handled = true;
    }

    private void OnCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card } &&
            ReferenceEquals(_pendingSingleSelectCard, card) &&
            !_isInternalCardDragging)
        {
            _viewModel.HandleCardClick(card, isCtrl: false, isShift: false);
        }

        ResetCardDragTracking();
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (_isInternalCardDragging || _viewModel.IsSwapMode || _viewModel.QuickInsert.IsOpen) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_cardDragStartPoint is not null)
            {
                ResetCardDragTracking();
            }
            return;
        }

        if (_cardDragStartPoint is null || _cardDragCandidate is null) return;
        if (sender is not FrameworkElement { DataContext: ContentCardViewModel card } element ||
            !ReferenceEquals(card, _cardDragCandidate))
        {
            return;
        }

        if (card.IsEditingRapidId || card.IsEditingRapidAlias)
        {
            ResetCardDragTracking();
            return;
        }

        var currentPos = e.GetPosition(this);
        var diff = currentPos - _cardDragStartPoint.Value;
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var dragIds = _viewModel.GetCardIdsForDrag(card);
        var startCanvasPos = e.GetPosition(DragGhostCanvas);
        ResetCardDragTracking();
        if (dragIds.Length == 0) return;

        _isInternalCardDragging = true;
        try
        {
            BeginCardDragSessionVisual(dragIds, startCanvasPos);
            var data = new DataObject();
            data.SetData(MainViewModel.CardDragDataFormat, dragIds);
            DragDrop.DoDragDrop(element, data, DragDropEffects.Move);
        }
        finally
        {
            _isInternalCardDragging = false;
            EndCardDragSessionVisual();
        }
    }

    internal void BeginCardDragSessionVisual(IReadOnlyList<long> draggedIds, Point cursorInCanvas)
    {
        _viewModel.BeginCardDragVisual(draggedIds);
        ShowCardDragGhostAt(cursorInCanvas);
    }

    internal void ShowCardDragGhostAt(Point cursorInCanvas)
    {
        UpdateDragGhostPosition(cursorInCanvas);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scaleAnim = new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd,
        };
        DragGhostScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        DragGhostScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    internal void UpdateDragGhostPosition(Point cursorInCanvas)
    {
        _lastDragGhostCursorPosition = cursorInCanvas;
        const double cursorOffsetX = 14.0;
        const double cursorOffsetY = 14.0;
        // Reserve overhang margin for -1.8 deg rotation + 5px stacked back-card offset so bottom-right never clips.
        const double extraVisualMarginX = 14.0;
        const double extraVisualMarginY = 12.0;

        var ghostWidth = CardDragGhost.ActualWidth > 0 ? CardDragGhost.ActualWidth : 276.0;
        var ghostHeight = CardDragGhost.ActualHeight > 0 ? CardDragGhost.ActualHeight : 104.0;
        var canvasWidth = DragGhostCanvas.ActualWidth > 0 ? DragGhostCanvas.ActualWidth : ActualWidth;
        var canvasHeight = DragGhostCanvas.ActualHeight > 0 ? DragGhostCanvas.ActualHeight : ActualHeight;

        var maxX = Math.Max(4.0, canvasWidth - ghostWidth - extraVisualMarginX - 8.0);
        var maxY = Math.Max(4.0, canvasHeight - ghostHeight - extraVisualMarginY - 8.0);
        DragGhostTransform.X = Math.Clamp(cursorInCanvas.X + cursorOffsetX, 4.0, maxX);
        DragGhostTransform.Y = Math.Clamp(cursorInCanvas.Y + cursorOffsetY, 4.0, maxY);
    }

    private void OnCardDragGhostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_viewModel.IsCardDragGhostVisible && _lastDragGhostCursorPosition.HasValue)
        {
            UpdateDragGhostPosition(_lastDragGhostCursorPosition.Value);
        }
    }

    internal void EndCardDragSessionVisual()
    {
        _lastDragGhostCursorPosition = null;
        DragGhostScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        DragGhostScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        DragGhostScaleTransform.ScaleX = 1.0;
        DragGhostScaleTransform.ScaleY = 1.0;
        _viewModel.EndCardDragVisual();
    }

    private void ResetCardDragTracking()
    {
        _cardDragStartPoint = null;
        _cardDragCandidate = null;
        _pendingSingleSelectCard = null;
    }

    private static bool IsCtrlModifierDown() =>
        (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control ||
        (GetAsyncKeyState(VkControl) & 0x8000) != 0;

    private static bool IsShiftModifierDown() =>
        (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ||
        (GetAsyncKeyState(VkShift) & 0x8000) != 0;

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private async void OnCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        if (sender is not FrameworkElement { DataContext: ContentCardViewModel card }) return;

        e.Handled = true;
        await _viewModel.InsertCardOrSelectionOnMiddleClickAsync(card);
    }

    private void OnCardMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        ResetCardDragTracking();
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            FocusActiveList();
            if (!card.IsSelected)
            {
                _viewModel.HandleCardClick(card, isCtrl: false, isShift: false);
            }
        }
    }

    private void OnRapidIdBadgeClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            e.Handled = true;
            _viewModel.BeginInlineEditRapidId(card);
        }
    }

    private void OnInlineRapidIdVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.Visibility == Visibility.Visible)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                tb.Focus();
                tb.SelectAll();
            });
        }
    }

    private void OnInlineRapidIdKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: ContentCardViewModel card }) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _viewModel.CommitInlineEditRapidId(card);
            FocusActiveList();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.CancelInlineEditRapidId(card);
            FocusActiveList();
        }
    }

    private void OnInlineRapidIdLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: ContentCardViewModel card } && card.IsEditingRapidId)
        {
            _viewModel.CommitInlineEditRapidId(card);
        }
    }

    private void OnInlineRapidAliasVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.Visibility == Visibility.Visible)
        {
            DisableImeOnElement(tb);
            _ = Dispatcher.BeginInvoke(() =>
            {
                DisableImeOnElement(tb);
                tb.Focus();
                Keyboard.Focus(tb);
                tb.SelectAll();
            });
        }
    }

    private void OnInlineRapidAliasKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: ContentCardViewModel card } tb) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _viewModel.CommitInlineRapidAliasEdit(card, tb.Text);
            FocusActiveList();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.CancelInlineEditRapidAlias(card);
            FocusActiveList();
        }
    }

    private void OnInlineRapidAliasLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: ContentCardViewModel card } tb && card.IsEditingRapidAlias)
        {
            _viewModel.CommitInlineRapidAliasEdit(card, tb.Text);
        }
    }

    private async void OnQuickInsertLaunchClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await _viewModel.ExecuteQuickInsertAsync();
        FocusActiveList();
    }

    private async void OnCardInsertButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            await _viewModel.InsertSingleCardAsync(card);
        }
    }

    private void OnCardCopyButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            _viewModel.CopyCardToClipboard(card);
        }
    }

    private void OnCardEditButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            OpenEditContentDialog(card.Record);
        }
    }

    private void OnDockDeleteSelectedClick(object sender, RoutedEventArgs e) => DeleteSelectedWithConfirm();

    private void DeleteSelectedWithConfirm()
    {
        var targets = _viewModel.GetSelectedCards();
        if (targets.Count == 0) return;
        ConfirmAndDeleteCards(targets);
    }

    private void ConfirmAndDeleteCards(IReadOnlyList<ContentCardViewModel> targets)
    {
        if (targets.Count == 0) return;

        if (ConfirmDeleteCardsOverrideForTest is not null)
        {
            if (ConfirmDeleteCardsOverrideForTest(targets))
            {
                _viewModel.DeleteCards(targets);
            }
            FocusActiveList();
            return;
        }

        var dialog = new ConfirmDialog(
            _viewModel.Localization.Get("Str.Content.ConfirmDeleteTitle"),
            _viewModel.Localization.Format("Str.Content.ConfirmDeleteMessage", targets.Count),
            _viewModel.Localization.Get("Str.Delete"))
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.DeleteCards(targets);
        }
        FocusActiveList();
    }

    private bool TryHandleF2Shortcut(DependencyObject? eventSource = null)
    {
        if ((TryGetLibraryTabAncestor(Keyboard.FocusedElement as DependencyObject) ?? TryGetLibraryTabAncestor(eventSource)) is { IsClipboard: false } focusedTab)
        {
            OpenRenameLibraryDialog(focusedTab);
            return true;
        }

        if (_viewModel.GetPrimaryActionCard() is { } card)
        {
            OpenEditContentDialog(card.Record);
            return true;
        }

        if (_viewModel.SelectedLibrary is { IsClipboard: false } selectedCustomLibrary)
        {
            OpenRenameLibraryDialog(selectedCustomLibrary);
            return true;
        }

        return false;
    }

    private static LibraryTabViewModel? TryGetLibraryTabAncestor(DependencyObject? start)
    {
        var current = start;
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: LibraryTabViewModel tab })
            {
                return tab;
            }
            current = GetSafeParent(current);
        }
        return null;
    }

    // -----------------------------------------------------------------------
    // Drag & Drop: Internal Card Transfer/Reorder + External FileDrop Import
    // -----------------------------------------------------------------------

    private void OnWindowPreviewDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(MainViewModel.CardDragDataFormat))
        {
            HandleInternalDragCursorMove(e.GetPosition(DragGhostCanvas));
        }
        HandleFileDragFeedback(e);
    }

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(MainViewModel.CardDragDataFormat))
        {
            HandleInternalDragCursorMove(e.GetPosition(DragGhostCanvas));
        }
        HandleFileDragFeedback(e);
    }

    internal void HandleInternalDragCursorMove(Point cursorInCanvas)
    {
        _viewModel.SetCardDragGhostTemporarilyHidden(false);
        UpdateDragGhostPosition(cursorInCanvas);
    }

    private void HandleFileDragFeedback(DragEventArgs e)
    {
        if (EvaluateWindowPreviewDrag(e.Data, out var effects, out var handled))
        {
            e.Effects = effects;
            e.Handled = handled;
        }
    }

    internal bool EvaluateWindowPreviewDrag(IDataObject data, out DragDropEffects effects, out bool handled)
    {
        // CRITICAL: Never intercept internal card drags at window PreviewDragOver!
        // Let the routed DragOver/Drop events reach Library tabs and Content cards cleanly.
        if (data.GetDataPresent(MainViewModel.CardDragDataFormat))
        {
            _viewModel.IsFileDragOver = false;
            effects = DragDropEffects.Move;
            handled = false;
            return false;
        }

        if (_viewModel.HasSelectedLibrary && data.GetDataPresent(DataFormats.FileDrop))
        {
            effects = DragDropEffects.Copy;
            handled = true;
            _viewModel.IsFileDragOver = true;
            return true;
        }

        effects = DragDropEffects.None;
        handled = false;
        _viewModel.IsFileDragOver = false;
        return true;
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        // Bubbling fallback: if an internal card drag hovers over non-droppable chrome
        // (header, search bar, whitespace), clear target highlights and show None cursor.
        if (e.Data.GetDataPresent(MainViewModel.CardDragDataFormat))
        {
            _viewModel.ClearDragTargetVisualStates();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void OnWindowPreviewDragLeave(object sender, DragEventArgs e)
    {
        HandleWindowDragLeaveAt(e.GetPosition(this), e.Data);
    }

    internal void HandleWindowDragLeaveAt(Point cursorPos, IDataObject data)
    {
        if (cursorPos.X <= 1 || cursorPos.Y <= 1 || cursorPos.X >= ActualWidth - 1 || cursorPos.Y >= ActualHeight - 1)
        {
            _viewModel.IsFileDragOver = false;
            if (data.GetDataPresent(MainViewModel.CardDragDataFormat))
            {
                _viewModel.ClearDragTargetVisualStates();
                _viewModel.SetCardDragGhostTemporarilyHidden(true);
            }
        }
    }

    private void OnWindowPreviewDrop(object sender, DragEventArgs e)
    {
        _viewModel.IsFileDragOver = false;

        // Internal card drags are handled by target library tab / target card Drop handlers.
        if (e.Data.GetDataPresent(MainViewModel.CardDragDataFormat))
        {
            return;
        }

        if (!_viewModel.HasSelectedLibrary || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            e.Handled = true;
            _viewModel.ImportDroppedFiles(files);
            FocusActiveList();
        }
    }

    private void OnLibraryTabDragOver(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LibraryTabViewModel tab }) return;
        if (!EvaluateLibraryTabDragOver(tab, e.Data, out var effects)) return;
        e.Effects = effects;
        e.Handled = true;
    }

    internal bool EvaluateLibraryTabDragOver(LibraryTabViewModel tab, IDataObject data, out DragDropEffects effects)
    {
        if (!TryExtractCardDragIds(data, out var dragIds))
        {
            effects = DragDropEffects.None;
            return false;
        }

        if (_viewModel.CanDropCardsOnLibrary(dragIds, tab))
        {
            _viewModel.SetLibraryDropHighlight(tab);
            effects = DragDropEffects.Move;
        }
        else
        {
            _viewModel.ClearDragTargetVisualStates();
            effects = DragDropEffects.None;
        }

        return true;
    }

    private void OnLibraryTabDragLeave(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibraryTabViewModel tab } && tab.IsDragOverTarget)
        {
            tab.IsDragOverTarget = false;
        }
    }

    private void OnLibraryTabDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LibraryTabViewModel tab }) return;
        if (!TryExtractCardDragIds(e.Data, out _)) return;

        e.Handled = true;
        ExecuteLibraryTabDrop(tab, e.Data);
        FocusActiveList();
    }

    internal int ExecuteLibraryTabDrop(LibraryTabViewModel tab, IDataObject data)
    {
        if (!TryExtractCardDragIds(data, out var dragIds))
        {
            _viewModel.ClearAllDragVisualStates();
            return 0;
        }

        return _viewModel.TransferCardsToLibrary(dragIds, tab);
    }

    private void OnCardDragOver(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ContentCardViewModel card } element) return;
        var pos = e.GetPosition(element);
        if (!EvaluateCardDragOver(card, e.Data, pos.Y, element.ActualHeight, out var effects)) return;
        e.Effects = effects;
        e.Handled = true;
    }

    internal bool EvaluateCardDragOver(
        ContentCardViewModel card,
        IDataObject data,
        double pointerY,
        double cardHeight,
        out DragDropEffects effects)
    {
        if (!TryExtractCardDragIds(data, out var dragIds))
        {
            effects = DragDropEffects.None;
            return false;
        }

        if (_viewModel.CanDropCardsOnCard(dragIds, card))
        {
            var insertBefore = cardHeight > 0 && pointerY < (cardHeight / 2.0);
            _viewModel.SetCardDropIndicator(card, insertBefore);
            effects = DragDropEffects.Move;
        }
        else
        {
            _viewModel.ClearDragTargetVisualStates();
            effects = DragDropEffects.None;
        }

        return true;
    }

    private void OnCardDragLeave(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            card.IsDropInsertBefore = false;
            card.IsDropInsertAfter = false;
        }
    }

    private void OnCardDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ContentCardViewModel card } element) return;
        if (!TryExtractCardDragIds(e.Data, out _)) return;

        e.Handled = true;
        var pos = e.GetPosition(element);
        ExecuteCardDrop(card, e.Data, pos.Y, element.ActualHeight);
        FocusActiveList();
    }

    internal bool ExecuteCardDrop(ContentCardViewModel card, IDataObject data, double pointerY, double cardHeight)
    {
        if (!TryExtractCardDragIds(data, out var dragIds))
        {
            _viewModel.ClearAllDragVisualStates();
            return false;
        }

        var insertBefore = cardHeight > 0 && pointerY < (cardHeight / 2.0);
        return _viewModel.ReorderCardsByDrop(dragIds, card, insertBefore);
    }

    private static bool TryExtractCardDragIds(IDataObject data, out long[] ids)
    {
        if (data.GetDataPresent(MainViewModel.CardDragDataFormat) &&
            data.GetData(MainViewModel.CardDragDataFormat) is long[] arr &&
            arr.Length > 0)
        {
            ids = arr;
            return true;
        }

        ids = [];
        return false;
    }

    private void OnCardStarButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            _viewModel.ToggleStarCard(card);
        }
    }

    private void OnCardSwapButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            _viewModel.ToggleSwapMode(card);
        }
    }

    private void OnCardPreviewButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ContentCardViewModel card })
        {
            OpenPreviewDialog(card.Record);
        }
    }

    private void OnCardContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget: FrameworkElement { DataContext: ContentCardViewModel card } } menu)
        {
            PopulateCardContextMenu(menu, card);
        }
    }

    internal void PopulateCardContextMenu(ContextMenu menu, ContentCardViewModel card)
    {
        menu.Tag = card;
        MenuItem? moveSubmenu = null;
        foreach (var item in menu.Items)
        {
            if (item is MenuItem mi && string.Equals(mi.Tag as string, "MoveToLibraryMenu", StringComparison.Ordinal))
            {
                moveSubmenu = mi;
                break;
            }
        }

        if (moveSubmenu is null) return;

        moveSubmenu.Items.Clear();
        var targetCards = _viewModel.GetTargetCardsForAction(card);
        var targetIds = targetCards.Select(c => c.Id).ToArray();
        var destinationLibraries = _viewModel.Libraries
            .Where(lib => _viewModel.CanDropCardsOnLibrary(targetIds, lib))
            .ToList();

        if (destinationLibraries.Count == 0)
        {
            moveSubmenu.IsEnabled = false;
            moveSubmenu.Items.Add(new MenuItem
            {
                Header = _viewModel.Localization.Get("Str.Content.NoOtherLibraries"),
                IsEnabled = false,
            });
            return;
        }

        moveSubmenu.IsEnabled = true;
        foreach (var destLib in destinationLibraries)
        {
            var capturedLib = destLib;
            var capturedIds = targetIds;
            var libItem = new MenuItem
            {
                Header = new TextBlock { Text = capturedLib.DisplayName },
                Tag = capturedLib,
            };
            System.Windows.Automation.AutomationProperties.SetName(libItem, capturedLib.DisplayName);
            libItem.Click += (_, _) =>
            {
                _viewModel.TransferCardsToLibrary(capturedIds, capturedLib);
                FocusActiveList();
            };
            moveSubmenu.Items.Add(libItem);
        }
    }

    private void OnCardMenuDuplicateClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            var targets = _viewModel.GetTargetCardsForAction(card);
            _viewModel.DuplicateCards(targets);
            FocusActiveList();
        }
    }

    private async void OnCardMenuInsertClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            await _viewModel.InsertSingleCardAsync(card);
        }
    }

    private void OnCardMenuAddToChordClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            _viewModel.AddCardToChord(card);
        }
    }

    private void OnCardMenuQuickLookClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            OpenQuickLookForCard(card);
        }
    }

    private void OnCardMenuStarClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            _viewModel.ToggleStarCard(card);
        }
    }

    private void OnCardMenuSwapClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            _viewModel.ToggleSwapMode(card);
        }
    }

    private void OnCardMenuEditClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            OpenEditContentDialog(card.Record);
        }
    }

    private void OnCardMenuCopyClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            _viewModel.CopyCardToClipboard(card);
        }
    }

    private void OnCardMenuCopyTriggerClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            _viewModel.CopyDirectTrigger(card);
        }
    }

    private void OnCardMenuPreviewClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            OpenPreviewDialog(card.Record);
        }
    }

    private void OnCardMenuDeleteClick(object sender, RoutedEventArgs e)
    {
        var targets = _viewModel.GetSelectedCards();
        if (targets.Count == 0 && TryGetCardFromMenuItem(sender) is { } card)
        {
            targets = [card];
        }
        if (targets.Count == 0) return;

        ConfirmAndDeleteCards(targets);
    }

    // -----------------------------------------------------------------------
    // Dialog Launchers (Create/Edit Content, Preview, Settings)
    // -----------------------------------------------------------------------

    private void OnCreateContentClick(object sender, RoutedEventArgs e) => OpenCreateContentDialog();

    private void OpenCreateContentDialog()
    {
        if (!_viewModel.HasSelectedLibrary) return;
        var vm = new ContentEditorViewModel(
            _viewModel.Services.ExpressionParser,
            _viewModel.Services.TemplateEngine);
        var dialog = new ContentEditorDialog(
            vm,
            _viewModel.Localization.Get("Str.Editor.CreateTitle"),
            editorVm => _viewModel.SaveContentFromEditor(editorVm) is not null)
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        dialog.ShowDialog();
        FocusActiveList();
    }

    private void OpenEditContentDialog(ContentRecord record)
    {
        if (OpenEditContentOverrideForTest is not null)
        {
            OpenEditContentOverrideForTest(record);
            return;
        }

        var vm = new ContentEditorViewModel(
            _viewModel.Services.ExpressionParser,
            _viewModel.Services.TemplateEngine,
            record);
        var dialog = new ContentEditorDialog(
            vm,
            _viewModel.Localization.Get("Str.Editor.EditTitle"),
            editorVm => _viewModel.SaveContentFromEditor(editorVm) is not null)
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        dialog.ShowDialog();
        FocusActiveList();
    }

    private void OpenPreviewDialog(ContentRecord record)
    {
        var vm = new MediaPreviewViewModel(record, _viewModel.ThumbnailLoader);
        var dialog = new MediaPreviewDialog(vm, _viewModel.Localization) { Owner = this };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        dialog.ShowDialog();
    }

    internal void OpenQuickLookForCard(ContentCardViewModel card)
    {
        if (card is null) return;
        if (OpenQuickLookOverrideForTest is not null)
        {
            OpenQuickLookOverrideForTest(card);
            return;
        }

        string? liveClipboard = null;
        try
        {
            liveClipboard = _viewModel.Services.ClipboardEngine.GetText();
        }
        catch
        {
            liveClipboard = null;
        }

        var cachedOcr = _viewModel.GetCachedOcrText(card.Record);
        var vm = new QuickLookViewModel(
            card.Record,
            card.LibraryName,
            _viewModel.Services.TemplateEngine,
            _viewModel.ThumbnailLoader,
            _viewModel.TemplateMemory,
            _viewModel.Localization,
            liveClipboard,
            cachedOcr,
            card.ColorSwatch,
            ocrLoader: _viewModel.EnsureOcrTextForImageAsync);

        var dialog = new QuickLookWindow(
            vm,
            _viewModel.Localization,
            copyOcrAction: text => _viewModel.CopyTextToClipboardWithFeedback(
                text,
                _viewModel.Localization.Get("Str.QuickLook.OcrCopied")))
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false, roundedCorners: true);
        dialog.ShowDialog();

        switch (dialog.RequestedAction)
        {
            case QuickLookAction.AddToChord:
                _viewModel.AddCardToChord(card);
                break;
            case QuickLookAction.LaunchPlainDegrade:
                _ = _viewModel.InsertSingleCardAsync(card, TriggerMode.PlainText, dialog.ConfirmedTemplateValues);
                break;
            case QuickLookAction.LaunchStandard:
                _ = _viewModel.InsertSingleCardAsync(card, TriggerMode.Standard, dialog.ConfirmedTemplateValues);
                break;
        }

        FocusActiveList();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialTabIndex: 0);

    private void OnFindLostFilesClick(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialTabIndex: 2);

    private void OnImportExportClick(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialTabIndex: 2);

    private void OpenSettingsDialog(int initialTabIndex)
    {
        var vm = new SettingsViewModel(
            _viewModel.Services,
            _viewModel.ThemeManager,
            _viewModel.Localization,
            _viewModel.Sound,
            _viewModel.Logger,
            _viewModel.Settings,
            snapshot => _viewModel.ApplySettingsSnapshot(snapshot),
            () => _viewModel.ReloadLibrariesAndContents(_viewModel.SelectedLibrary?.Id),
            initialTabIndex);

        var dialog = new SettingsDialog(vm) { Owner = this };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        dialog.ShowDialog();
    }

    private static LibraryTabViewModel? TryGetLibraryTabFromMenuItem(object sender)
    {
        if (sender is MenuItem { DataContext: LibraryTabViewModel direct })
        {
            return direct;
        }
        if (sender is MenuItem { Parent: ContextMenu { Tag: LibraryTabViewModel fromTag } })
        {
            return fromTag;
        }
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { DataContext: LibraryTabViewModel fromTarget } } })
        {
            return fromTarget;
        }
        return null;
    }

    private static ContentCardViewModel? TryGetCardFromMenuItem(object sender)
    {
        if (sender is MenuItem { DataContext: ContentCardViewModel direct })
        {
            return direct;
        }
        if (sender is MenuItem { Parent: ContextMenu { Tag: ContentCardViewModel fromTag } })
        {
            return fromTag;
        }
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { DataContext: ContentCardViewModel fromTarget } } })
        {
            return fromTarget;
        }
        return null;
    }

    private static bool IsClickInsideInteractiveChild(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase or TextBoxBase or ScrollBar or Thumb or ComboBox)
            {
                return true;
            }
            if (current is Border { Name: "CardRoot" })
            {
                return false;
            }
            current = GetSafeParent(current);
        }
        return false;
    }

    private static DependencyObject? GetSafeParent(DependencyObject element) =>
        element is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(element)
            : LogicalTreeHelper.GetParent(element);
}
