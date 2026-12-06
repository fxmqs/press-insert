using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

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
        if (_viewModel.SelectedLibrary is null || _viewModel.SelectedLibrary.IsClipboard) return;
        var dialog = new LibraryNameDialog(
            _viewModel.Localization.Get("Str.Library.Rename"),
            _viewModel.SelectedLibrary.Record.Name)
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.RenameSelectedLibrary(dialog.LibraryName);
        }
    }

    private void OnClearLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedLibrary is null) return;
        var dialog = new ConfirmDialog(
            _viewModel.Localization.Get("Str.Library.ConfirmClearTitle"),
            _viewModel.Localization.Format("Str.Library.ConfirmClearMessage", _viewModel.SelectedLibrary.DisplayName),
            _viewModel.Localization.Get("Str.Clear"))
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.ClearSelectedLibrary();
        }
    }

    private void OnDeleteLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedLibrary is null || _viewModel.SelectedLibrary.IsClipboard) return;
        var dialog = new ConfirmDialog(
            _viewModel.Localization.Get("Str.Library.ConfirmDeleteTitle"),
            _viewModel.Localization.Format("Str.Library.ConfirmDeleteMessage", _viewModel.SelectedLibrary.DisplayName),
            _viewModel.Localization.Get("Str.Delete"))
        {
            Owner = this,
        };
        _viewModel.ThemeManager.ApplyToWindow(dialog, enableMica: false);
        if (dialog.ShowDialog() == true)
        {
            _viewModel.DeleteSelectedLibrary();
        }
    }

    // -----------------------------------------------------------------------
    // Content Card Mouse, Inline Edit & Context Menu Interactions
    // -----------------------------------------------------------------------

    private async void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ContentCardViewModel card }) return;
        if (IsClickInsideInteractiveChild(e.OriginalSource as DependencyObject)) return;

        FocusActiveList();
        var ctrl = IsCtrlModifierDown();
        var shift = IsShiftModifierDown();

        if (e.ClickCount >= 2 && !ctrl && !shift && !_viewModel.IsSwapMode)
        {
            _viewModel.HandleCardClick(card, isCtrl: false, isShift: false);
            e.Handled = true;
            await _viewModel.InsertSingleCardAsync(card);
            return;
        }

        _viewModel.HandleCardClick(card, ctrl, shift);
        e.Handled = true;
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

    private void OnDockDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        var targets = _viewModel.GetSelectedCards();
        if (targets.Count == 0) return;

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

    // -----------------------------------------------------------------------
    // Drag & Drop Local File Import
    // -----------------------------------------------------------------------

    private void OnWindowPreviewDragEnter(object sender, DragEventArgs e) => HandleFileDragFeedback(e);

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e) => HandleFileDragFeedback(e);

    private void HandleFileDragFeedback(DragEventArgs e)
    {
        if (_viewModel.HasSelectedLibrary && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            _viewModel.IsFileDragOver = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            _viewModel.IsFileDragOver = false;
        }
    }

    private void OnWindowPreviewDragLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (pos.X <= 1 || pos.Y <= 1 || pos.X >= ActualWidth - 1 || pos.Y >= ActualHeight - 1)
        {
            _viewModel.IsFileDragOver = false;
        }
    }

    private void OnWindowPreviewDrop(object sender, DragEventArgs e)
    {
        _viewModel.IsFileDragOver = false;
        if (!_viewModel.HasSelectedLibrary || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            e.Handled = true;
            _viewModel.ImportDroppedFiles(files);
            FocusActiveList();
        }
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

    private async void OnCardMenuInsertClick(object sender, RoutedEventArgs e)
    {
        if (TryGetCardFromMenuItem(sender) is { } card)
        {
            await _viewModel.InsertSingleCardAsync(card);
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

    private static ContentCardViewModel? TryGetCardFromMenuItem(object sender)
    {
        if (sender is MenuItem { DataContext: ContentCardViewModel direct })
        {
            return direct;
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
            if (current is ButtonBase or TextBoxBase)
            {
                return true;
            }
            if (current is Border { Name: "CardRoot" })
            {
                return false;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }
}
