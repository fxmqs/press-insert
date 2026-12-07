namespace PressInsert.Core.Contracts;

/// <summary>
/// Opaque full-format native clipboard snapshot captured prior to synthetic paste
/// and restored after the target application consumes the paste event.
/// </summary>
public interface IClipboardSnapshot : IDisposable
{
    bool IsEmpty { get; }
}

/// <summary>
/// SQLite persistence layer compatible with upstream <c>pi.db</c>.
/// </summary>
public interface IPressInsertDatabase : IDisposable
{
    string DatabasePath { get; }
    string AppDataDirectory { get; }

    void Initialize();
    string? CreateBackupIfNeeded();

    // Libraries
    IReadOnlyList<LibraryRecord> GetLibraries();
    LibraryRecord? GetLibrary(long id);
    LibraryRecord GetOrCreateClipboardLibrary();
    LibraryRecord CreateLibrary(CreateLibraryRequest request);
    LibraryRecord RenameLibrary(long id, string newName);
    void UpdateLibraryPosition(long id, long newPosition);
    void DeleteLibrary(long id);
    int ClearLibraryContents(long libraryId);

    // Contents
    IReadOnlyList<ContentRecord> GetContents(long libraryId);
    IReadOnlyList<ContentRecord> GetAllContents();
    ContentRecord? GetContent(long id);
    IReadOnlyList<ContentRecord> GetContentsByTokens(IReadOnlyList<RapidToken> tokens);
    ContentRecord CreateContent(CreateContentRequest request);
    ContentRecord UpdateContent(UpdateContentRequest request);
    ContentRecord UpdateContentTags(long id, IReadOnlyList<string> tags);
    ContentRecord UpdateContentStarred(long id, bool isStarred);
    ContentRecord UpdateContentRapidId(long id, long newRapidId);
    ContentRecord UpdateContentRapidAlias(long id, string? newRapidAlias);
    ContentRecord UpdateContentThumbnail(long id, string? thumbnailPath, string? thumbnailFingerprint = null);
    void UpdateContentPositions(long libraryId, IReadOnlyList<ContentPositionUpdate> updates);
    ContentRecord TransferContentToLibrary(long contentId, long targetLibraryId);
    void DeleteContent(long id);
    ContentRecord UpsertClipboardContent(ClipboardCapturedItem item);

    // Search & sorting
    IReadOnlyList<ContentRecord> SearchContents(
        SearchFilterOptions options,
        SortMode sortMode = SortMode.Manual,
        SortDirection sortDirection = SortDirection.Asc);

    // Settings
    string? GetSetting(string key);
    void SetSetting(string key, string value);
    AppSettingsSnapshot LoadSettingsSnapshot();
    void SaveSettingsSnapshot(AppSettingsSnapshot snapshot);
}

/// <summary>
/// Parses direct-insert trigger buffers (<c>*-</c>, <c>--</c>, <c>=-</c>) and Rapid expressions.
/// </summary>
public interface IRapidExpressionParser
{
    ParsedTriggerExpression? ExtractDirectTrigger(string buffer);
    IReadOnlyList<RapidToken>? ParseExpression(string expression);
    bool IsValidRapidAlias(string? alias, out string? errorMessage);
    string AppendBufferCharWithLimit(
        string buffer,
        char ch,
        int maxUtf8Bytes = PressInsertConstants.MaxTriggerBufferBytes);

    bool TryExtractActiveTriggerPrefix(string buffer, out TriggerMode prefixMode, out string queryText)
    {
        prefixMode = TriggerMode.Standard;
        queryText = string.Empty;
        return false;
    }

    OrderedInsertPlanValidation ValidateExpression(
        string expression,
        IReadOnlyList<ContentRecord> contents,
        TriggerMode defaultMode = TriggerMode.Standard)
    {
        var tokens = ParseExpression(expression);
        if (tokens is null || tokens.Count == 0)
        {
            return new OrderedInsertPlanValidation(
                false,
                defaultMode,
                [],
                [],
                ["Invalid expression syntax"],
                []);
        }

        return new OrderedInsertPlanValidation(true, defaultMode, tokens, [], [], []);
    }
}

/// <summary>
/// Extracts, sanitizes, and renders <c>{{variable_name}}</c> text templates.
/// </summary>
public interface ITemplateEngine
{
    IReadOnlyList<string> ExtractVariables(string text);
    IReadOnlyList<string> CollectVariables(IReadOnlyList<RapidToken> tokens, IReadOnlyList<ContentRecord> contents);
    string SanitizeValue(string value, bool targetIsTerminal);
    IReadOnlyDictionary<string, string> SanitizeValues(
        IReadOnlyDictionary<string, string> values,
        bool targetIsTerminal);
    string RenderText(string text, IReadOnlyDictionary<string, string> values);
    bool TryRenderText(
        string text,
        IReadOnlyDictionary<string, string> values,
        out string rendered,
        out IReadOnlyList<string> missingVariables);

    IReadOnlyList<TemplateVariableSpec> ExtractVariableSpecs(string text) =>
        ExtractVariables(text)
            .Select(name => new TemplateVariableSpec(name, null, []))
            .ToList();

    IReadOnlyList<TemplateVariableSpec> CollectVariableSpecs(
        IReadOnlyList<RapidToken> tokens,
        IReadOnlyList<ContentRecord> contents) =>
        CollectVariables(tokens, contents)
            .Select(name => new TemplateVariableSpec(name, null, []))
            .ToList();

    TemplateRenderOutput RenderWithOutput(
        string text,
        IReadOnlyDictionary<string, string> values,
        TemplateBuiltInContext? context = null) =>
        new(RenderText(text, values), 0);

    bool TryRenderWithOutput(
        string text,
        IReadOnlyDictionary<string, string> values,
        TemplateBuiltInContext? context,
        out TemplateRenderOutput output,
        out IReadOnlyList<string> missingVariables)
    {
        if (TryRenderText(text, values, out var rendered, out missingVariables))
        {
            output = new TemplateRenderOutput(rendered, 0);
            return true;
        }

        output = new TemplateRenderOutput(string.Empty, 0);
        return false;
    }
}

/// <summary>
/// Pure sequence planner that merges adjacent text parts and skips missing files.
/// </summary>
public interface IInsertSequencePlanner
{
    IReadOnlyList<InsertPart> BuildPartsFromContents(
        IReadOnlyList<RapidToken> tokens,
        IReadOnlyList<ContentRecord> contents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal);

    InsertExecutionPlan PlanSequence(
        IReadOnlyList<InsertPart> parts,
        string separator = " ",
        string sentenceEnd = "",
        Func<string, bool>? fileExistsCheck = null);

    string JoinTextParts(IReadOnlyList<string> textParts, string separator = " ", string sentenceEnd = "");

    IReadOnlyList<InsertPart> BuildPartsFromContents(
        IReadOnlyList<RapidToken> tokens,
        IReadOnlyList<ContentRecord> contents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal,
        TriggerMode mode,
        TemplateBuiltInContext? builtInContext,
        Func<string, string?>? ocrTextLookup,
        out int cursorBacksteps)
    {
        cursorBacksteps = 0;
        return BuildPartsFromContents(tokens, contents, templateValues, targetIsTerminal);
    }

    IReadOnlyList<InsertPart> BuildPartsFromOrderedContents(
        IReadOnlyList<ContentRecord> orderedContents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal,
        TriggerMode mode,
        TemplateBuiltInContext? builtInContext,
        Func<string, string?>? ocrTextLookup,
        out int cursorBacksteps)
    {
        cursorBacksteps = 0;
        var tokens = orderedContents.Select(c => RapidToken.FromId(c.RapidId)).ToList();
        return BuildPartsFromContents(tokens, orderedContents, templateValues, targetIsTerminal);
    }

    OrderedInsertPlanValidation ValidateAndResolveExpression(
        string expression,
        IReadOnlyList<ContentRecord> contents,
        TriggerMode defaultMode = TriggerMode.Standard) =>
        new(false, defaultMode, [], [], ["Not implemented"], []);
}

/// <summary>
/// PressInsert ZIP v2 custom library export/import service.
/// </summary>
public interface IArchiveService
{
    Task<ArchiveExportResult> ExportCustomLibrariesAsync(
        string destinationZipPath,
        MissingMediaPolicy missingMediaPolicy = MissingMediaPolicy.BestEffort,
        CancellationToken cancellationToken = default);

    Task<ArchiveFormatDetectionResult> DetectImportFormatAsync(
        string zipPath,
        CancellationToken cancellationToken = default);

    Task<ArchiveImportResult> ImportCustomLibrariesAsync(
        string zipPath,
        ArchiveImportMode mode,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Scans user and app media directories by SHA-256 fingerprint to recover moved/renamed files.
/// </summary>
public interface IFindLostFilesService
{
    Task<IReadOnlyList<LostFileMatch>> ScanAndRecoverAsync(
        IEnumerable<string>? extraSearchRoots = null,
        bool applyUpdates = true,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Native Win32/OLE clipboard engine supporting multi-format snapshot/restore and CF_HDROP writes.
/// </summary>
public interface IClipboardEngine
{
    IClipboardSnapshot CaptureSnapshot();
    void RestoreSnapshot(IClipboardSnapshot snapshot);
    bool SetText(string text);
    string? GetText();
    bool SetFileList(IReadOnlyList<string> filePaths);
    bool IsTextReady(string expectedText);
    bool IsFileListReady();
    ClipboardCapturedItem? ReadCurrentItem();
    uint GetSequenceNumber();
}

/// <summary>
/// Background adaptive clipboard monitor with RAII pause support during synthetic paste.
/// </summary>
public interface IClipboardMonitorService : IDisposable
{
    bool IsRunning { get; }
    ClipboardCaptureStatus CaptureStatus => IsRunning ? ClipboardCaptureStatus.Listening : ClipboardCaptureStatus.Paused;
    bool IsPrivacyShieldEnabled { get => true; set { } }
    event EventHandler<ClipboardCapturedItem>? ClipboardChanged;
    event EventHandler<ClipboardPrivacyBlockedEventArgs>? SensitiveClipboardBlocked { add { } remove { } }

    void Start();
    void Stop();
    IDisposable PauseMonitoring();
}

/// <summary>
/// Offline image OCR text extraction service (implemented via Windows native WinRT OCR).
/// </summary>
public interface IOcrService
{
    bool IsSupported => true;
    Task<string?> ExtractTextAsync(string imagePath, CancellationToken ct = default);
}

/// <summary>
/// Tracks the latest external foreground window, resolves caret/focus bounds, and restores focus.
/// </summary>
public interface IForegroundTracker : IDisposable
{
    TargetWindowSnapshot? CurrentTarget { get; }
    event EventHandler<TargetWindowSnapshot>? ExternalTargetChanged;

    void Start();
    void Stop();
    TargetWindowSnapshot CaptureForegroundWindow();
    TargetWindowSnapshot CaptureWindowInfo(nint hwnd);
    bool HasTargetFocus(TargetWindowSnapshot target);
    bool RestoreFocus(TargetWindowSnapshot target);
    bool IsOwnProcessWindow(nint hwnd);
    bool IsTerminalProcess(string? processName);
    ScreenRect? TryGetCaretOrFocusRect(TargetWindowSnapshot target);
    ScreenRect? TryGetMonitorWorkArea(nint hwnd);
}

/// <summary>
/// Low-level <c>WH_KEYBOARD_LL</c> hook listener for Direct Insert triggers (<c>*-</c>, <c>--</c>, <c>=-</c>).
/// </summary>
public interface IKeyboardHookService : IDisposable
{
    bool IsInstalled { get; }
    bool AllowInjectedEvents { get; set; }
    IReadOnlyCollection<string> IgnoredProcesses { get => Array.Empty<string>(); set { } }
    event EventHandler<DirectTriggerDetectedEventArgs>? DirectTriggerDetected;
    event EventHandler<TriggerBufferChangedEventArgs>? TriggerBufferChanged { add { } remove { } }

    void Start();
    void Stop();
    void ClearBuffer();
    IDisposable SuspendCapture();
}

/// <summary>
/// Global hotkey registration (<c>Insert</c> and <c>Ctrl+Alt+I</c>) to summon the main window.
/// </summary>
public interface IGlobalHotkeyService : IDisposable
{
    event EventHandler? InsertHotkeyPressed;

    bool RegisterDefaults();
    void UnregisterAll();
}

/// <summary>
/// End-to-end Win32 paste executor coordinating focus verification, clipboard snapshot/restore,
/// backspace removal, and <c>SendInput</c> paste delivery.
/// </summary>
public interface IPasteExecutor
{
    bool SendBackspaces(int count, int maxRetries = 3, int retryDelayMs = 5);
    bool SendLeftArrows(int count) => false;
    bool SendPaste(bool useCtrlShiftV);
    bool SendAltTab();

    Task<InsertResult> ExecuteDirectInsertAsync(
        ParsedTriggerExpression trigger,
        TargetWindowSnapshot target,
        Func<IReadOnlyList<string>, TargetWindowSnapshot, Task<IReadOnlyDictionary<string, string>?>> promptTemplateVariables,
        CancellationToken cancellationToken = default);

    Task<InsertResult> ExecuteDirectInsertWithSpecsAsync(
        ParsedTriggerExpression trigger,
        TargetWindowSnapshot target,
        Func<IReadOnlyList<TemplateVariableSpec>, TargetWindowSnapshot, Task<IReadOnlyDictionary<string, string>?>> promptTemplateVariableSpecs,
        CancellationToken cancellationToken = default) =>
        ExecuteDirectInsertAsync(
            trigger,
            target,
            (variableNames, snapshot) => promptTemplateVariableSpecs(
                variableNames.Select(name => new TemplateVariableSpec(name, null, [])).ToList(),
                snapshot),
            cancellationToken);

    Task<InsertResult> ExecuteOrderedInsertAsync(
        IReadOnlyList<ContentRecord> orderedContents,
        TargetWindowSnapshot target,
        IReadOnlyDictionary<string, string>? templateValues = null,
        string separator = " ",
        string sentenceEnd = "",
        CancellationToken cancellationToken = default);

    Task<InsertResult> ExecuteOrderedInsertAsync(
        IReadOnlyList<ContentRecord> orderedContents,
        TargetWindowSnapshot target,
        TriggerMode mode,
        IReadOnlyDictionary<string, string>? templateValues = null,
        string separator = " ",
        string sentenceEnd = "",
        Func<string, string?>? ocrTextLookup = null,
        CancellationToken cancellationToken = default) =>
        ExecuteOrderedInsertAsync(orderedContents, target, templateValues, separator, sentenceEnd, cancellationToken);
}

/// <summary>
/// Native Windows notification-area (<c>Shell_NotifyIconW</c>) tray icon and context menu service.
/// </summary>
public interface ISystemTrayService : IDisposable
{
    event EventHandler? ShowMainWindowRequested;
    event EventHandler? QuitRequested;
    event EventHandler<WindowBehavior>? WindowBehaviorChangeRequested;

    void Initialize(string? iconPath = null);
    void UpdateTooltip(WindowBehavior mode);
    void ShowBalloonNotification(string title, string message);
}

/// <summary>
/// Manages per-user Windows login auto-start via <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>.
/// </summary>
public interface IAutoStartService
{
    bool IsEnabled();
    void SetEnabled(bool enabled, string? executablePath = null);
}

/// <summary>
/// DWM and Win32 window-chrome helper (Windows 11 Mica/rounded corners with graceful Win10/Server fallback).
/// </summary>
public interface IDwmHelper
{
    bool IsWindows11OrLater { get; }

    void ApplyWindowChrome(nint hwnd, bool isDarkTheme, bool enableMica = true, bool roundedCorners = true);
    void ApplyImmersiveDarkMode(nint hwnd, bool isDarkTheme);
    void MakeNoActivateToolWindow(nint hwnd);
}
