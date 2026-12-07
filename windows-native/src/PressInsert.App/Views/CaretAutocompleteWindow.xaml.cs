using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PressInsert.App.Services;
using PressInsert.App.ViewModels;
using PressInsert.Core.Contracts;

namespace PressInsert.App.Views;

/// <summary>
/// Pure native non-activating caret-following candidate popup (<c>WS_EX_NOACTIVATE</c> + <c>ShowActivated="False"</c>).
/// Never steals keyboard focus from the external target window while displaying alias candidates.
/// </summary>
public partial class CaretAutocompleteWindow : Window
{
    internal const int WmMouseActivate = 0x0021;
    internal const nint MaNoActivate = 3;

    private readonly CaretAutocompleteViewModel _viewModel;
    private readonly IDwmHelper _dwmHelper;
    private HwndSource? _hwndSource;

    public CaretAutocompleteWindow(CaretAutocompleteViewModel viewModel, IDwmHelper dwmHelper)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _dwmHelper = dwmHelper;
        DataContext = _viewModel;

        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => _hwndSource?.RemoveHook(WndProc);
    }

    public event EventHandler<CaretCandidateViewModel>? CandidateClicked;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = WindowGeometryHelper.GetHandle(this);
        if (hwnd == nint.Zero) return;

        try
        {
            _dwmHelper.MakeNoActivateToolWindow(hwnd);
        }
        catch
        {
            // Graceful fallback when running under test doubles.
        }

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmMouseActivate)
        {
            handled = true;
            return MaNoActivate;
        }
        return nint.Zero;
    }

    public void PositionNearCaret(ScreenRect? caretPhysicalRect, ScreenRect? monitorWorkAreaPhysical)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var workAreaDip = monitorWorkAreaPhysical is { Width: > 0, Height: > 0 }
            ? new Rect(
                monitorWorkAreaPhysical.X / scaleX,
                monitorWorkAreaPhysical.Y / scaleY,
                monitorWorkAreaPhysical.Width / scaleX,
                monitorWorkAreaPhysical.Height / scaleY)
            : SystemParameters.WorkArea;

        var popupWidth = ActualWidth > 0 ? ActualWidth : Width;
        var popupHeight = ActualHeight > 0 ? ActualHeight : 220;

        double left;
        double top;
        if (caretPhysicalRect is { Width: >= 0, Height: >= 0 } && (caretPhysicalRect.X != 0 || caretPhysicalRect.Y != 0))
        {
            var caretLeft = caretPhysicalRect.X / scaleX;
            var caretTop = caretPhysicalRect.Y / scaleY;
            var caretBottom = (caretPhysicalRect.Y + Math.Max(16, caretPhysicalRect.Height)) / scaleY;

            left = Math.Clamp(caretLeft, workAreaDip.Left + 8, Math.Max(workAreaDip.Left + 8, workAreaDip.Right - popupWidth - 8));
            top = caretBottom + 6;
            if (top + popupHeight > workAreaDip.Bottom - 8)
            {
                top = Math.Max(workAreaDip.Top + 8, caretTop - popupHeight - 6);
            }
        }
        else
        {
            left = workAreaDip.Left + Math.Max(8, (workAreaDip.Width - popupWidth) / 2.0);
            top = workAreaDip.Top + Math.Max(8, (workAreaDip.Height - popupHeight) / 3.0);
        }

        Left = Math.Round(left);
        Top = Math.Round(top);
    }

    public void ShowWithoutActivating(ScreenRect? caretRect, ScreenRect? workArea)
    {
        if (!IsVisible)
        {
            Show();
        }
        UpdateLayout();
        PositionNearCaret(caretRect, workArea);
    }

    public void HidePopup()
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    private void OnCandidateMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: CaretCandidateViewModel candidate })
        {
            var idx = _viewModel.Candidates.IndexOf(candidate);
            if (idx >= 0)
            {
                _viewModel.ConfirmCandidate(idx);
            }
            CandidateClicked?.Invoke(this, candidate);
        }
    }
}
