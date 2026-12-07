using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using PressInsert.App.Localization;
using PressInsert.App.ViewModels;

namespace PressInsert.App.Views;

public enum QuickLookAction
{
    None,
    LaunchStandard,
    LaunchPlainDegrade,
    AddToChord,
}

public partial class QuickLookWindow : Window
{
    private readonly QuickLookViewModel _viewModel;
    private readonly LocalizationService _loc;
    private readonly Action<string>? _copyOcrAction;
    private bool _spaceReadyForClose;

    public QuickLookWindow(
        QuickLookViewModel viewModel,
        LocalizationService loc,
        Action<string>? copyOcrAction = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _loc = loc;
        _copyOcrAction = copyOcrAction;
        DataContext = _viewModel;

        _viewModel.LivePreviewChanged += OnLivePreviewChanged;
        Loaded += OnLoaded;
        Closed += (_, _) => _viewModel.LivePreviewChanged -= OnLivePreviewChanged;
    }

    public QuickLookAction RequestedAction { get; private set; } = QuickLookAction.None;
    public IReadOnlyDictionary<string, string>? ConfirmedTemplateValues { get; private set; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RenderLiveTemplateInlines();
        QuickLookRootBorder.Focus();
        Keyboard.Focus(QuickLookRootBorder);
        // Defer arming Space-to-close to the next dispatcher turn so the opening Space keystroke can never bounce-close.
        _ = Dispatcher.BeginInvoke(() => _spaceReadyForClose = true);
    }

    private void OnLivePreviewChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) RenderLiveTemplateInlines();
        else _ = Dispatcher.BeginInvoke(RenderLiveTemplateInlines);
    }

    private void RenderLiveTemplateInlines()
    {
        if (LiveTemplatePreviewTextBlock is null) return;
        LiveTemplatePreviewTextBlock.Inlines.Clear();

        if (!string.IsNullOrEmpty(_viewModel.EvaluatedBeforeCursor))
        {
            LiveTemplatePreviewTextBlock.Inlines.Add(new Run(_viewModel.EvaluatedBeforeCursor));
        }

        if (_viewModel.HasCursorAnchor)
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(3, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            badge.SetResourceReference(Border.BackgroundProperty, "AccentPrimaryBrush");

            var label = new TextBlock
            {
                Text = _loc.Get("Str.QuickLook.CursorPin"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "AccentForegroundBrush");
            badge.Child = label;

            LiveTemplatePreviewTextBlock.Inlines.Add(new InlineUIContainer(badge)
            {
                BaselineAlignment = BaselineAlignment.Center,
            });
        }

        if (!string.IsNullOrEmpty(_viewModel.EvaluatedAfterCursor))
        {
            LiveTemplatePreviewTextBlock.Inlines.Add(new Run(_viewModel.EvaluatedAfterCursor));
        }
    }

    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    internal bool HandlePreviewKeyDownForTest(Key key, DependencyObject? focusedElement = null)
    {
        var focused = focusedElement ?? Keyboard.FocusedElement as DependencyObject;
        if (key == Key.Escape)
        {
            Close();
            return true;
        }

        if (key == Key.Space)
        {
            if (IsInteractiveOrEditableFocus(focused))
            {
                return false;
            }
            if (_spaceReadyForClose)
            {
                Close();
                return true;
            }
            return true;
        }

        return false;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (e.Key == Key.Space)
        {
            if (IsInteractiveOrEditableFocus(Keyboard.FocusedElement as DependencyObject))
            {
                return;
            }
            e.Handled = true;
            if (_spaceReadyForClose)
            {
                Close();
            }
        }
    }

    private static bool IsInteractiveOrEditableFocus(DependencyObject? element)
    {
        var current = element;
        while (current is not null)
        {
            if (current is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem or ButtonBase)
            {
                return true;
            }
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private void OnCopyOcrClick(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasOcrText) return;
        _copyOcrAction?.Invoke(_viewModel.OcrText);
    }

    private void OnOpenExplorerClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_viewModel.FilePath)) return;
        try
        {
            var args = File.Exists(_viewModel.FilePath)
                ? $"/select,\"{_viewModel.FilePath}\""
                : $"\"{Path.GetDirectoryName(_viewModel.FilePath)}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell errors.
        }
    }

    private void OnOpenDefaultClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_viewModel.FilePath) || !File.Exists(_viewModel.FilePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_viewModel.FilePath) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell errors.
        }
    }

    private void OnAddToChordClick(object sender, RoutedEventArgs e)
    {
        RequestedAction = QuickLookAction.AddToChord;
        Close();
    }

    private void OnDegradeLaunchClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RememberCurrentTemplateValues();
        ConfirmedTemplateValues = _viewModel.BuildTemplateValues();
        RequestedAction = QuickLookAction.LaunchPlainDegrade;
        Close();
    }

    private void OnFireNowClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RememberCurrentTemplateValues();
        ConfirmedTemplateValues = _viewModel.BuildTemplateValues();
        RequestedAction = QuickLookAction.LaunchStandard;
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
