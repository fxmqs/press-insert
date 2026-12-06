using System.IO;
using PressInsert.App.Bootstrap;
using PressInsert.App.Services;
using PressInsert.Core.Contracts;
using PressInsert.Core.Data;
using PressInsert.Core.ImportExport;
using PressInsert.Core.Insertion;
using PressInsert.Core.Parsing;
using PressInsert.Core.Templates;

namespace PressInsert.App.Tests;

public sealed record RecordedOrderedInsert(
    IReadOnlyList<ContentRecord> Contents,
    TargetWindowSnapshot Target,
    IReadOnlyDictionary<string, string>? TemplateValues,
    string Separator,
    string SentenceEnd,
    InsertExecutionPlan Plan);

public sealed record RecordedDirectInsert(
    ParsedTriggerExpression Trigger,
    TargetWindowSnapshot Target,
    IReadOnlyDictionary<string, string>? TemplateValues,
    InsertExecutionPlan Plan);

/// <summary>
/// Full real <c>PressInsert.Core</c> stack (SQLite <c>pi.db</c>, parser, template engine, planner, archive)
/// paired with observable Win32 test doubles for deterministic STA WPF UI/E2E testing.
/// </summary>
public sealed class TestAppServices : IAppServices
{
    public TestAppServices()
    {
        TempRoot = Path.Combine(Path.GetTempPath(), "pi-app-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempRoot);
        LogsDir = Path.Combine(TempRoot, "logs");

        Logger = new AppLogger(LogsDir);
        Database = new PressInsertDatabase(TempRoot);
        Database.Initialize();
        ExpressionParser = new RapidExpressionParser();
        TemplateEngine = new TemplateEngine();
        InsertPlanner = new InsertSequencePlanner(TemplateEngine);
        ArchiveService = new PressInsertArchiveService(Database);
        FindLostFilesService = new FindLostFilesService(Database);

        ClipboardEngineSpy = new FakeClipboardEngine();
        ClipboardMonitorSpy = new FakeClipboardMonitorService();
        ForegroundTrackerSpy = new FakeForegroundTracker();
        KeyboardHookSpy = new SpyKeyboardHookService();
        GlobalHotkeySpy = new FakeGlobalHotkeyService();
        PasteExecutorSpy = new RecordingPasteExecutor(Database, TemplateEngine, InsertPlanner);
        SystemTraySpy = new FakeSystemTrayService();
        AutoStartSpy = new FakeAutoStartService();
        DwmHelperSpy = new FakeDwmHelper();
    }

    public string TempRoot { get; }
    public string LogsDir { get; }
    public AppLogger Logger { get; }

    public IPressInsertDatabase Database { get; }
    public IRapidExpressionParser ExpressionParser { get; }
    public ITemplateEngine TemplateEngine { get; }
    public IInsertSequencePlanner InsertPlanner { get; }
    public IArchiveService ArchiveService { get; }
    public IFindLostFilesService FindLostFilesService { get; }

    public FakeClipboardEngine ClipboardEngineSpy { get; }
    public FakeClipboardMonitorService ClipboardMonitorSpy { get; }
    public FakeForegroundTracker ForegroundTrackerSpy { get; }
    public SpyKeyboardHookService KeyboardHookSpy { get; }
    public FakeGlobalHotkeyService GlobalHotkeySpy { get; }
    public RecordingPasteExecutor PasteExecutorSpy { get; }
    public FakeSystemTrayService SystemTraySpy { get; }
    public FakeAutoStartService AutoStartSpy { get; }
    public FakeDwmHelper DwmHelperSpy { get; }

    public IClipboardEngine ClipboardEngine => ClipboardEngineSpy;
    public IClipboardMonitorService ClipboardMonitor => ClipboardMonitorSpy;
    public IForegroundTracker ForegroundTracker => ForegroundTrackerSpy;
    public IKeyboardHookService KeyboardHook => KeyboardHookSpy;
    public IGlobalHotkeyService GlobalHotkey => GlobalHotkeySpy;
    public IPasteExecutor PasteExecutor => PasteExecutorSpy;
    public ISystemTrayService SystemTray => SystemTraySpy;
    public IAutoStartService AutoStart => AutoStartSpy;
    public IDwmHelper DwmHelper => DwmHelperSpy;
    public bool IsProductionWired => true;

    public void Dispose()
    {
        SystemTray.Dispose();
        GlobalHotkey.Dispose();
        KeyboardHook.Dispose();
        ClipboardMonitor.Dispose();
        ForegroundTracker.Dispose();
        Database.Dispose();
        Logger.Dispose();

        try
        {
            if (Directory.Exists(TempRoot))
            {
                Directory.Delete(TempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test directory.
        }
    }
}

public sealed class FakeClipboardSnapshot : IClipboardSnapshot
{
    public bool IsEmpty => false;
    public void Dispose() { }
}

public sealed class FakeClipboardEngine : IClipboardEngine
{
    public string? LastText { get; private set; }
    public IReadOnlyList<string>? LastFileList { get; private set; }
    public ClipboardCapturedItem? NextCapturedItem { get; set; }
    public bool FailWrites { get; set; }

    public IClipboardSnapshot CaptureSnapshot() => new FakeClipboardSnapshot();
    public void RestoreSnapshot(IClipboardSnapshot snapshot) { }
    public bool SetText(string text)
    {
        if (FailWrites) return false;
        LastText = text;
        LastFileList = null;
        return true;
    }
    public string? GetText() => LastText;
    public bool SetFileList(IReadOnlyList<string> filePaths)
    {
        if (FailWrites) return false;
        LastFileList = filePaths.ToList();
        LastText = null;
        return true;
    }
    public bool IsTextReady(string expectedText) => LastText == expectedText;
    public bool IsFileListReady() => LastFileList is { Count: > 0 };
    public ClipboardCapturedItem? ReadCurrentItem() => NextCapturedItem;
    public uint GetSequenceNumber() => 1;
}

public sealed class FakeClipboardMonitorService : IClipboardMonitorService
{
    public bool IsRunning { get; private set; }
    public int PauseCount { get; private set; }
    public int TotalPauseAcquires { get; private set; }
    public event EventHandler<ClipboardCapturedItem>? ClipboardChanged;

    public void Start() => IsRunning = true;
    public void Stop() => IsRunning = false;
    public IDisposable PauseMonitoring()
    {
        PauseCount++;
        TotalPauseAcquires++;
        return new ActionDisposable(() => PauseCount--);
    }

    public void RaiseClipboardChanged(ClipboardCapturedItem item) => ClipboardChanged?.Invoke(this, item);
    public void Dispose() => Stop();
}

public sealed class FakeForegroundTracker : IForegroundTracker
{
    public TargetWindowSnapshot? CurrentTarget { get; set; } = new(
        WindowHandle: new nint(0x1001),
        FocusHandle: new nint(0x1002),
        ProcessId: 4242,
        ProcessName: "notepad.exe",
        WindowTitle: "Target A",
        IsTerminal: false,
        TargetKind: FocusTargetKind.FocusHandle,
        MonitorWorkArea: new ScreenRect(0, 0, 1920, 1040));

    public event EventHandler<TargetWindowSnapshot>? ExternalTargetChanged;

    public Func<TargetWindowSnapshot>? CaptureForegroundOverride { get; set; }

    public void Start() { }
    public void Stop() { }
    public TargetWindowSnapshot CaptureForegroundWindow() =>
        CaptureForegroundOverride?.Invoke() ?? CurrentTarget ?? new(0, 0, 0, null, null, false, FocusTargetKind.None);
    public TargetWindowSnapshot CaptureWindowInfo(nint hwnd) => CurrentTarget is not null ? CurrentTarget with { WindowHandle = hwnd } : CaptureForegroundWindow();
    public bool HasTargetFocus(TargetWindowSnapshot target) => true;
    public bool RestoreFocus(TargetWindowSnapshot target) => true;
    public bool IsOwnProcessWindow(nint hwnd) => false;
    public bool IsTerminalProcess(string? processName) => false;
    public ScreenRect? TryGetCaretOrFocusRect(TargetWindowSnapshot target) => null;
    public ScreenRect? TryGetMonitorWorkArea(nint hwnd) => CurrentTarget?.MonitorWorkArea ?? new ScreenRect(0, 0, 1920, 1040);

    public void RaiseExternalTargetChanged(TargetWindowSnapshot snapshot)
    {
        CurrentTarget = snapshot;
        ExternalTargetChanged?.Invoke(this, snapshot);
    }

    public void Dispose() { }
}

public sealed class SpyKeyboardHookService : IKeyboardHookService
{
    private int _activeSuspendCount;

    public bool IsInstalled { get; private set; }
    public bool AllowInjectedEvents { get; set; }
    public int ActiveSuspendCount => Volatile.Read(ref _activeSuspendCount);
    public int TotalSuspendAcquires { get; private set; }
    public int TotalSuspendReleases { get; private set; }

    public event EventHandler<DirectTriggerDetectedEventArgs>? DirectTriggerDetected;

    public void Start() => IsInstalled = true;
    public void Stop() => IsInstalled = false;
    public void ClearBuffer() { }

    public IDisposable SuspendCapture()
    {
        Interlocked.Increment(ref _activeSuspendCount);
        TotalSuspendAcquires++;
        return new ActionDisposable(() =>
        {
            Interlocked.Decrement(ref _activeSuspendCount);
            TotalSuspendReleases++;
        });
    }

    public void RaiseDirectTrigger(ParsedTriggerExpression expression, nint hwnd) =>
        DirectTriggerDetected?.Invoke(this, new DirectTriggerDetectedEventArgs(expression, hwnd));

    public void Dispose() => Stop();
}

public sealed class FakeGlobalHotkeyService : IGlobalHotkeyService
{
    public bool Registered { get; private set; }
    public event EventHandler? InsertHotkeyPressed;

    public bool RegisterDefaults() { Registered = true; return true; }
    public void UnregisterAll() => Registered = false;
    public void RaiseInsertHotkey() => InsertHotkeyPressed?.Invoke(this, EventArgs.Empty);
    public void Dispose() => UnregisterAll();
}

public sealed class RecordingPasteExecutor(
    IPressInsertDatabase database,
    ITemplateEngine templateEngine,
    IInsertSequencePlanner planner) : IPasteExecutor
{
    public List<RecordedOrderedInsert> OrderedInserts { get; } = [];
    public List<RecordedDirectInsert> DirectInserts { get; } = [];
    public TaskCompletionSource<InsertResult>? NextDirectCompletion { get; set; }

    public bool SendBackspaces(int count, int maxRetries = 3, int retryDelayMs = 5) => true;
    public bool SendPaste(bool useCtrlShiftV) => true;
    public bool SendAltTab() => true;

    public async Task<InsertResult> ExecuteDirectInsertAsync(
        ParsedTriggerExpression trigger,
        TargetWindowSnapshot target,
        Func<IReadOnlyList<string>, TargetWindowSnapshot, Task<IReadOnlyDictionary<string, string>?>> promptTemplateVariables,
        CancellationToken cancellationToken = default)
    {
        var contents = database.GetContentsByTokens(trigger.Tokens);
        if (contents.Count != trigger.Tokens.Count)
        {
            var notFound = InsertResult.Fail(InsertErrorKind.TokenNotFound, "Token not found", suppressNotification: true);
            NextDirectCompletion?.TrySetResult(notFound);
            return notFound;
        }

        var vars = templateEngine.CollectVariables(trigger.Tokens, contents);
        IReadOnlyDictionary<string, string>? values = null;
        if (vars.Count > 0)
        {
            values = await promptTemplateVariables(vars, target);
            if (values is null)
            {
                var cancelled = InsertResult.Fail(InsertErrorKind.TemplateCancelled, "Cancelled", suppressNotification: true);
                NextDirectCompletion?.TrySetResult(cancelled);
                return cancelled;
            }
        }

        var settings = database.LoadSettingsSnapshot();
        var sep = settings.AutoAppendMultiTokenSpace ? settings.MultiTokenSeparator : string.Empty;
        var end = settings.AutoAppendMultiTokenSpace ? settings.MultiTokenSentenceEnd : string.Empty;
        var parts = planner.BuildPartsFromContents(
            trigger.Tokens,
            contents,
            values ?? new Dictionary<string, string>(),
            target.IsTerminal);
        var plan = planner.PlanSequence(parts, sep, end);

        DirectInserts.Add(new RecordedDirectInsert(trigger, target, values, plan));
        var ok = InsertResult.Ok();
        NextDirectCompletion?.TrySetResult(ok);
        return ok;
    }

    public Task<InsertResult> ExecuteOrderedInsertAsync(
        IReadOnlyList<ContentRecord> orderedContents,
        TargetWindowSnapshot target,
        IReadOnlyDictionary<string, string>? templateValues = null,
        string separator = " ",
        string sentenceEnd = "",
        CancellationToken cancellationToken = default)
    {
        var tokens = orderedContents.Select(c => RapidToken.FromId(c.RapidId)).ToList();
        var parts = planner.BuildPartsFromContents(
            tokens,
            orderedContents,
            templateValues ?? new Dictionary<string, string>(),
            target.IsTerminal);
        var plan = planner.PlanSequence(parts, separator, sentenceEnd);

        OrderedInserts.Add(new RecordedOrderedInsert(orderedContents, target, templateValues, separator, sentenceEnd, plan));
        return Task.FromResult(InsertResult.Ok());
    }
}

public sealed class FakeSystemTrayService : ISystemTrayService
{
    public WindowBehavior LastTooltipMode { get; private set; }
    public event EventHandler? ShowMainWindowRequested { add { } remove { } }
    public event EventHandler? QuitRequested { add { } remove { } }
    public event EventHandler<WindowBehavior>? WindowBehaviorChangeRequested { add { } remove { } }

    public void Initialize(string? iconPath = null) { }
    public void UpdateTooltip(WindowBehavior mode) => LastTooltipMode = mode;
    public void ShowBalloonNotification(string title, string message) { }
    public void Dispose() { }
}

public sealed class FakeAutoStartService : IAutoStartService
{
    private bool _enabled;
    public bool IsEnabled() => _enabled;
    public void SetEnabled(bool enabled, string? executablePath = null) => _enabled = enabled;
}

public sealed class FakeDwmHelper : IDwmHelper
{
    public bool IsWindows11OrLater => true;
    public List<(nint Hwnd, bool IsDark)> ChromeCalls { get; } = [];
    public List<(nint Hwnd, bool IsDark)> DarkModeCalls { get; } = [];

    public void ApplyWindowChrome(nint hwnd, bool isDarkTheme, bool enableMica = true, bool roundedCorners = true) =>
        ChromeCalls.Add((hwnd, isDarkTheme));
    public void ApplyImmersiveDarkMode(nint hwnd, bool isDarkTheme) =>
        DarkModeCalls.Add((hwnd, isDarkTheme));
    public void MakeNoActivateToolWindow(nint hwnd) { }
}

internal sealed class ActionDisposable(Action onDispose) : IDisposable
{
    private int _disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            onDispose();
        }
    }
}
