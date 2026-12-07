using System.IO;
using System.Windows;
using PressInsert.App.Bootstrap;
using PressInsert.App.Localization;
using PressInsert.App.Themes;
using PressInsert.App.ViewModels;
using PressInsert.App.Views;
using PressInsert.Core.Contracts;
using PressInsert.Core.Parsing;
using PressInsert.Win32;

namespace PressInsert.App.Services;

/// <summary>
/// Application-level orchestrator connecting Win32 global hooks, hotkeys, system tray,
/// clipboard monitoring, privacy shield telemetry, non-activating caret autocomplete popup,
/// Direct Insert Phase 1 -> Phase 2 template prompting, and MainWindow.
/// </summary>
public sealed class AppController : IDisposable
{
    private readonly AppLogger _logger;
    private readonly IAppServices _services;
    private readonly LocalizationService _localization;
    private readonly ThemeManager _themeManager;
    private readonly SoundFeedbackService _sound;
    private readonly ThumbnailLoader _thumbnailLoader;
    private readonly TemplateSessionMemory _templateMemory;
    private readonly MainViewModel _mainViewModel;
    private readonly MainWindow _mainWindow;
    private readonly CaretAutocompleteViewModel _caretViewModel;
    private CaretAutocompleteWindow? _caretWindow;
    private nint _caretTargetHwnd;
    private readonly SystemTrayService? _winTray;
    private bool _disposed;

    public AppController(AppLogger logger, IAppServices services)
    {
        _logger = logger;
        _services = services;
        _winTray = _services.SystemTray as SystemTrayService;

        _services.Database.Initialize();
        _services.Database.CreateBackupIfNeeded();

        var settings = _services.Database.LoadSettingsSnapshot();

        _localization = new LocalizationService();
        _localization.ApplyLocale(string.IsNullOrWhiteSpace(settings.Locale)
            ? LocalizationService.DetectSystemLocale()
            : settings.Locale);

        _themeManager = new ThemeManager(_services.DwmHelper, _logger);
        var initialSkin = AppSkinExtensions.ParseSetting(_services.Database.GetSetting(AppSkinExtensions.SettingKey));
        _themeManager.Apply(settings.Theme, initialSkin);

        _sound = new SoundFeedbackService(_logger) { IsEnabled = settings.SoundEnabled };
        _thumbnailLoader = new ThumbnailLoader();
        _templateMemory = new TemplateSessionMemory();

        _mainViewModel = new MainViewModel(
            _services,
            _themeManager,
            _localization,
            _sound,
            _thumbnailLoader,
            _templateMemory,
            _logger);

        _mainViewModel.Initialize();

        _mainWindow = new MainWindow(_mainViewModel);
        _mainViewModel.PromptTemplateVariablesAsync = PromptTemplateVariablesOnUiThreadAsync;
        _mainViewModel.PromptTemplateVariableSpecsAsync = PromptTemplateVariableSpecsOnUiThreadAsync;
        _mainViewModel.WindowBehaviorChanged = OnWindowBehaviorChanged;
        _mainViewModel.SettingsApplied = OnSettingsApplied;
        _mainViewModel.MinimizeAfterInsertRequested = () => _mainWindow.HideToTray();

        _caretViewModel = new CaretAutocompleteViewModel(_localization);

        WireBackgroundServices(settings);
    }

    public MainWindow MainWindow => _mainWindow;
    public MainViewModel MainViewModel => _mainViewModel;
    public CaretAutocompleteViewModel CaretAutocompleteViewModel => _caretViewModel;

    public void Start(string[]? startupArgs = null)
    {
        var settings = _mainViewModel.Settings;
        var startupOptions = StartupOptions.Parse(startupArgs);
        var isE2E = SingleInstanceGuard.IsDesktopE2EMode();

        // Tray icon
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
        _services.SystemTray.Initialize(File.Exists(iconPath) ? iconPath : null);
        _services.SystemTray.UpdateTooltip(settings.WindowBehavior);
        _winTray?.UpdateAutoStartState(SafeReadAutoStart());

        // Foreground tracker + global hotkeys (always enabled including E2E Ctrl+Alt+I)
        _services.ForegroundTracker.Start();
        if (!_services.GlobalHotkey.RegisterDefaults())
        {
            _logger.Warn("Hotkey", "One or more default global hotkeys (Insert / Ctrl+Alt+I) could not be registered.");
        }

        // Direct Insert keyboard hook: always enabled in normal mode; gated in E2E by PRESSINSERT_E2E_ENABLE_DIRECT_INSERT
        if (!isE2E || IsEnvTruthy("PRESSINSERT_E2E_ENABLE_DIRECT_INSERT"))
        {
            _services.KeyboardHook.Start();
        }
        else
        {
            _logger.Info("App", "E2E mode: KeyboardHook skipped (PRESSINSERT_E2E_ENABLE_DIRECT_INSERT not set).");
        }

        // Clipboard monitor: disabled by default in E2E mode so clipboard assertions & selection are never polluted
        if (isE2E)
        {
            if (IsEnvTruthy("PRESSINSERT_E2E_ENABLE_CLIPBOARD_MONITOR") && settings.ClipboardMonitoringEnabled)
            {
                _services.ClipboardMonitor.Start();
            }
            else
            {
                _logger.Info("App", "E2E mode: ClipboardMonitor paused by default.");
            }
        }
        else if (settings.ClipboardMonitoringEnabled)
        {
            try
            {
                _services.ClipboardMonitor.Start();
            }
            catch (Exception ex)
            {
                _logger.Warn("Clipboard", $"ClipboardMonitor failed to start ({ex.GetType().Name}).");
                _mainViewModel.ReportCaptureFault();
            }
        }

        _mainViewModel.RefreshCaptureStatusFromService();

        if (!startupOptions.ShouldStartMinimized(settings.StartMinimized))
        {
            _mainWindow.ShowAndActivate();
        }
        else
        {
            _logger.Info(
                "App",
                $"Started minimized to system tray (autostart={startupOptions.IsAutoStartLaunch}, minimizedFlag={startupOptions.IsExplicitMinimized}).");
        }
    }

    public void RequestShutdown()
    {
        _logger.Info("App", "Explicit shutdown requested.");
        HideCaretPopup();
        _mainWindow.AllowFinalClose();
        _mainWindow.Close();
        Application.Current?.Shutdown();
    }

    private void WireBackgroundServices(AppSettingsSnapshot settings)
    {
        _services.SystemTray.ShowMainWindowRequested += OnShowMainWindowRequested;
        _services.SystemTray.QuitRequested += OnTrayQuitRequested;
        _services.SystemTray.WindowBehaviorChangeRequested += OnTrayWindowBehaviorChangeRequested;
        if (_winTray is not null)
        {
            _winTray.AutoStartChangeRequested += OnTrayAutoStartChangeRequested;
        }
        _services.GlobalHotkey.InsertHotkeyPressed += OnGlobalInsertHotkeyPressed;
        _services.ForegroundTracker.ExternalTargetChanged += OnExternalTargetChanged;
        _services.ClipboardMonitor.ClipboardChanged += OnClipboardChanged;
        _services.KeyboardHook.DirectTriggerDetected += OnDirectTriggerDetected;
        _services.KeyboardHook.TriggerBufferChanged += OnTriggerBufferChanged;

        _mainWindow.ApplyWindowBehavior(settings.WindowBehavior);
    }

    private void OnWindowBehaviorChanged(WindowBehavior behavior)
    {
        _mainWindow.ApplyWindowBehavior(behavior);
        _services.SystemTray.UpdateTooltip(behavior);
    }

    private void OnSettingsApplied(AppSettingsSnapshot snapshot)
    {
        _winTray?.UpdateAutoStartState(snapshot.AutoStartEnabled);
        _mainViewModel.RefreshCaptureStatusFromService();
    }

    private void OnTrayAutoStartChangeRequested(object? sender, bool enabled)
    {
        RunOnUiThread(() =>
        {
            var current = _services.Database.LoadSettingsSnapshot();
            var updated = current with { AutoStartEnabled = enabled };
            _services.Database.SaveSettingsSnapshot(updated);
            _mainViewModel.ApplySettingsSnapshot(updated);
        });
    }

    private void OnShowMainWindowRequested(object? sender, EventArgs e)
    {
        CaptureExternalTargetSynchronously();
        RunOnUiThread(() =>
        {
            HideCaretPopup();
            _mainWindow.ShowAndActivate();
        });
    }

    private void OnGlobalInsertHotkeyPressed(object? sender, EventArgs e)
    {
        // Synchronously capture the active external foreground window BEFORE MainWindow steals focus.
        CaptureExternalTargetSynchronously();
        RunOnUiThread(() =>
        {
            HideCaretPopup();
            _mainWindow.ShowAndActivate();
        });
    }

    private void OnExternalTargetChanged(object? sender, TargetWindowSnapshot snapshot)
    {
        // Guard against stale async WinEvent callbacks racing with synchronous hotkey foreground capture.
        _mainViewModel.TryClearHotkeyTargetOnExternalChange(snapshot);
    }

    private void CaptureExternalTargetSynchronously()
    {
        try
        {
            var captured = _services.ForegroundTracker.CaptureForegroundWindow();
            if (captured.HasRestorableHandle &&
                !_services.ForegroundTracker.IsOwnProcessWindow(captured.WindowHandle))
            {
                _mainViewModel.RecordHotkeyTarget(captured);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Hotkey", $"Synchronous foreground capture failed ({ex.GetType().Name}).");
        }
    }

    private void OnTrayQuitRequested(object? sender, EventArgs e) =>
        RunOnUiThread(RequestShutdown);

    private void OnTrayWindowBehaviorChangeRequested(object? sender, WindowBehavior behavior) =>
        RunOnUiThread(() => _mainViewModel.SetWindowBehavior(behavior));

    private void OnClipboardChanged(object? sender, ClipboardCapturedItem item)
    {
        try
        {
            lock (_mainViewModel.ClipboardWriteGate)
            {
                _services.Database.UpsertClipboardContent(item);
            }
            RunOnUiThread(() => _mainViewModel.ReloadLibrariesAndContents(_mainViewModel.SelectedLibrary?.Id));
        }
        catch (Exception ex)
        {
            _logger.Warn("Clipboard", $"Failed to persist clipboard item ({ex.GetType().Name}).");
        }
    }

    private void OnTriggerBufferChanged(object? sender, TriggerBufferChangedEventArgs e)
    {
        RunOnUiThread(() =>
        {
            if (_disposed) return;

            if (string.IsNullOrEmpty(e.Buffer) || e.PrefixMode is null)
            {
                HideCaretPopup();
                return;
            }

            if (e.ForegroundHwnd != nint.Zero && _services.ForegroundTracker.IsOwnProcessWindow(e.ForegroundHwnd))
            {
                HideCaretPopup();
                return;
            }

            var allContents = _services.Database.GetAllContents();
            var shown = _caretViewModel.UpdateFromTriggerBuffer(
                e.Buffer,
                allContents,
                _mainViewModel.MatchesCaretCandidate,
                _mainViewModel.FormatCaretCandidateSummary,
                MainViewModel.GetRecordModalityShortTag);

            if (!shown)
            {
                HideCaretPopup();
                return;
            }

            _caretTargetHwnd = e.ForegroundHwnd;
            var target = e.ForegroundHwnd != nint.Zero
                ? _services.ForegroundTracker.CaptureWindowInfo(e.ForegroundHwnd)
                : (_services.ForegroundTracker.CurrentTarget ?? _services.ForegroundTracker.CaptureForegroundWindow());
            var caretRect = _services.ForegroundTracker.TryGetCaretOrFocusRect(target);
            var workArea = target.MonitorWorkArea ?? _services.ForegroundTracker.TryGetMonitorWorkArea(target.WindowHandle);

            EnsureCaretWindow().ShowWithoutActivating(caretRect, workArea);
        });
    }

    private CaretAutocompleteWindow EnsureCaretWindow()
    {
        if (_caretWindow is not null) return _caretWindow;
        _caretWindow = new CaretAutocompleteWindow(_caretViewModel, _services.DwmHelper);
        _caretWindow.CandidateClicked += OnCaretCandidateClicked;
        return _caretWindow;
    }

    private void HideCaretPopup()
    {
        _caretViewModel.Close();
        _caretWindow?.HidePopup();
    }

    private async void OnCaretCandidateClicked(object? sender, CaretCandidateViewModel candidate)
    {
        var rawExpr = _caretViewModel.RawExpression;
        var prefix = string.IsNullOrEmpty(_caretViewModel.ModePrefix) ? "--" : _caretViewModel.ModePrefix;
        var targetHwnd = _caretTargetHwnd;

        HideCaretPopup();
        _services.KeyboardHook.ClearBuffer();

        if (string.IsNullOrEmpty(rawExpr)) return;

        try
        {
            // Build the final token sequence replacing only the trailing fragment with the user-confirmed candidate.
            var body = rawExpr.Length >= 2 ? rawExpr[2..] : string.Empty;
            var parts = body.Split(['+', ',']);
            var tokens = new List<RapidToken>();
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var p = parts[i].Trim();
                if (string.IsNullOrEmpty(p)) continue;
                tokens.Add(long.TryParse(p, out var id) ? RapidToken.FromId(id) : RapidToken.FromAlias(p));
            }
            tokens.Add(!string.IsNullOrWhiteSpace(candidate.Record.RapidAlias)
                ? RapidToken.FromAlias(candidate.Record.RapidAlias!)
                : RapidToken.FromId(candidate.Record.RapidId));

            var expression = new ParsedTriggerExpression(prefix, tokens, rawExpr.EnumerateRunes().Count());
            var target = targetHwnd != nint.Zero
                ? _services.ForegroundTracker.CaptureWindowInfo(targetHwnd)
                : (_services.ForegroundTracker.CurrentTarget ?? _services.ForegroundTracker.CaptureForegroundWindow());

            var result = await _services.PasteExecutor.ExecuteDirectInsertWithSpecsAsync(
                expression,
                target,
                (specs, snapshot) => PromptTemplateVariableSpecsOnUiThreadAsync(specs, snapshot));

            RunOnUiThread(() => _mainViewModel.HandleInsertResult(result, RapidExpressionParser.ParseTriggerMode(prefix)));
        }
        catch (Exception ex)
        {
            _logger.Error("CaretAutocomplete", "Caret candidate direct insert failed", ex);
            RunOnUiThread(() => _sound.PlayCancel());
        }
    }

    private async void OnDirectTriggerDetected(object? sender, DirectTriggerDetectedEventArgs e)
    {
        RunOnUiThread(HideCaretPopup);
        try
        {
            var target = e.ForegroundHwnd != nint.Zero
                ? _services.ForegroundTracker.CaptureWindowInfo(e.ForegroundHwnd)
                : (_services.ForegroundTracker.CurrentTarget ?? _services.ForegroundTracker.CaptureForegroundWindow());

            var result = await _services.PasteExecutor.ExecuteDirectInsertWithSpecsAsync(
                e.Expression,
                target,
                (specs, snapshot) => PromptTemplateVariableSpecsOnUiThreadAsync(specs, snapshot));

            RunOnUiThread(() => _mainViewModel.HandleInsertResult(result, e.Expression.Mode));
        }
        catch (Exception ex)
        {
            _logger.Error("DirectInsert", "Direct trigger execution failed", ex);
            RunOnUiThread(() => _sound.PlayCancel());
        }
    }

    private Task<IReadOnlyDictionary<string, string>?> PromptTemplateVariablesOnUiThreadAsync(
        IReadOnlyList<string> variables,
        TargetWindowSnapshot? targetSnapshot)
    {
        var specs = variables.Select(v => new TemplateVariableSpec(v, null, [])).ToList();
        return PromptTemplateVariableSpecsOnUiThreadAsync(specs, targetSnapshot);
    }

    private Task<IReadOnlyDictionary<string, string>?> PromptTemplateVariableSpecsOnUiThreadAsync(
        IReadOnlyList<TemplateVariableSpec> variableSpecs,
        TargetWindowSnapshot? targetSnapshot)
    {
        var tcs = new TaskCompletionSource<IReadOnlyDictionary<string, string>?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        RunOnUiThread(() =>
        {
            // Suspend global direct-insert trigger capture while the user types into TemplateVariablesWindow.
            using var captureSuspend = _services.KeyboardHook.SuspendCapture();
            try
            {
                var workArea = targetSnapshot?.MonitorWorkArea;
                if (workArea is null && targetSnapshot is { WindowHandle: not 0 })
                {
                    workArea = _services.ForegroundTracker.TryGetMonitorWorkArea(targetSnapshot.WindowHandle);
                }

                var vm = new TemplateVariablesViewModel(variableSpecs, _templateMemory, targetSnapshot?.WindowTitle);
                var window = new TemplateVariablesWindow(vm, workArea);
                _themeManager.ApplyToWindow(window, enableMica: false, roundedCorners: true);

                var confirmed = window.ShowDialog() == true ? window.ConfirmedValues : null;
                if (confirmed is not null)
                {
                    _templateMemory.Remember(confirmed);
                }
                tcs.TrySetResult(confirmed);
            }
            catch (Exception ex)
            {
                _logger.Error("Template", "Failed to show TemplateVariablesWindow", ex);
                tcs.TrySetResult(null);
            }
        });

        return tcs.Task;
    }

    private bool SafeReadAutoStart()
    {
        try
        {
            return _services.AutoStart.IsEnabled();
        }
        catch
        {
            return false;
        }
    }

    private static bool IsEnvTruthy(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return string.Equals(raw, "1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        if (dispatcher.CheckAccess()) action();
        else _ = dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _services.SystemTray.ShowMainWindowRequested -= OnShowMainWindowRequested;
        _services.SystemTray.QuitRequested -= OnTrayQuitRequested;
        _services.SystemTray.WindowBehaviorChangeRequested -= OnTrayWindowBehaviorChangeRequested;
        if (_winTray is not null)
        {
            _winTray.AutoStartChangeRequested -= OnTrayAutoStartChangeRequested;
        }
        _services.GlobalHotkey.InsertHotkeyPressed -= OnGlobalInsertHotkeyPressed;
        _services.ForegroundTracker.ExternalTargetChanged -= OnExternalTargetChanged;
        _services.ClipboardMonitor.ClipboardChanged -= OnClipboardChanged;
        _services.KeyboardHook.DirectTriggerDetected -= OnDirectTriggerDetected;
        _services.KeyboardHook.TriggerBufferChanged -= OnTriggerBufferChanged;

        if (_caretWindow is not null)
        {
            _caretWindow.CandidateClicked -= OnCaretCandidateClicked;
            try { _caretWindow.Close(); } catch { }
            _caretWindow = null;
        }

        try
        {
            _mainWindow.AllowFinalClose();
            if (_mainWindow.IsLoaded || _mainWindow.IsVisible)
            {
                _mainWindow.Close();
            }
        }
        catch
        {
            // Ignore shutdown close errors during test teardown.
        }

        _mainViewModel.Dispose();
        _sound.Dispose();
        _themeManager.Dispose();
        _services.Dispose();
    }
}
