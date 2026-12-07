using System.Text.Json.Serialization;

namespace PressInsert.Core.Contracts;

/// <summary>
/// Upstream-aligned limits, storage keys, directory names, and defaults.
/// </summary>
public static class PressInsertConstants
{
    public const string AppIdentifier = "com.press-insert.desktop";
    public const string DatabaseFileName = "pi.db";
    public const string OcrCacheFileName = "pi-ocr-cache.json";
    public const string DefaultClipboardLibraryName = "Clipboard History";

    public const string BackupsDirName = "backups";
    public const string ClipboardMediaFilesDirName = "clipboard_media_files";
    public const string ImportedMediaFilesDirName = "imported_media_files";
    public const string PageThumbnailsDirName = "page_thumbnails";
    public const string VideoThumbnailsDirName = "video_thumbnails";

    public const string ExportFormat = "press-insert";
    public const int ExportVersion = 2;
    public const string ExportManifestFileName = "press-insert.json";
    public const string ExportMediaDirName = "media";

    public const string ClipboardTestSentinel = "__pi_test__";

    public const int MaxLibraryContentItems = 1000;
    public const int FreeCustomLibraryLimit = 2;
    public const int MaxLibraryNameLength = 100;
    public const int MaxTextLength = 256 * 1024;
    public const int MaxNoteLength = 5 * 1024;
    public const int MaxTagsPerContent = 8;
    public const int MaxTagLength = 64;
    public const int MaxRapidAliasLength = 64;
    public const long MaxRapidId = 9_007_199_254_740_991L;
    public const long MaxFileDataBytes = 1024L * 1024L * 1024L;
    public const long MaxThumbnailFileBytes = 4L * 1024L * 1024L;

    public const int MaxTriggerBufferBytes = 128;
    public const int MaxQuickInsertTokenLength = 64;
    public const int MaxTemplateVariableNameLength = 32;
    public const int MaxTemplateValuesCount = 50;
    public const int MaxTemplateValueLength = 100_000;
    public const int MaxCursorBacksteps = 512;
    public const int PendingTemplateJobTtlSeconds = 300;
    public const int QuickInsertNotFoundDebounceMs = 1000;

    public const int MaxDatabaseBackups = 5;
    public const int DatabaseBackupIntervalSeconds = 24 * 60 * 60;

    public const string SettingWindowBehavior = "window_behavior";
    public const string SettingWindowGeometry = "window_geometry";
    public const string SettingMultiTokenSeparator = "pi_multi_token_separator";
    public const string SettingMultiTokenSentenceEnd = "pi_multi_token_sentence_end";
    public const string SettingAutoAppendMultiTokenSpace = "pi_auto_append_multi_token_space";
    public const string SettingTheme = "pi_theme";
    public const string SettingLocale = "pi_locale";
    public const string SettingSoundEnabled = "pi_sound_enabled";
    public const string SettingContentTooltipEnabled = "pi_content_tooltip_enabled";
    public const string SettingQuickSettingsBarVisible = "pi_quick_settings_bar_visible";
    public const string SettingContentSortMode = "pi_content_sort_mode";
    public const string SettingContentSortDirection = "pi_content_sort_direction";
    public const string SettingStartMinimized = "pi_start_minimized";
    public const string SettingClipboardMonitoringEnabled = "pi_clipboard_monitoring_enabled";
    public const string SettingPrivacyShieldEnabled = "pi_privacy_shield_enabled";
    public const string SettingCaretAutocompleteEnabled = "pi_caret_autocomplete_enabled";
    public const string SettingOcrIndexingEnabled = "pi_ocr_indexing_enabled";
    public const string SettingIgnoredTriggerProcesses = "pi_ignored_trigger_processes";
    public const string SettingIgnoredClipboardProcesses = "pi_ignored_clipboard_processes";

    public static readonly IReadOnlyList<string> TriggerPrefixes = ["*-", "--", "=-"];
    public static readonly IReadOnlyList<string> SupportedLocales = ["zh-CN", "zh-TW", "en", "ja", "ko"];

    public static readonly IReadOnlyList<string> DefaultPasswordManagerProcesses =
    [
        "1Password.exe",
        "Bitwarden.exe",
        "KeePass.exe",
        "KeePassXC.exe",
        "Enpass.exe",
        "Dashlane.exe",
        "LastPass.exe",
    ];

    public static readonly IReadOnlyList<string> WindowsClipboardPrivacyFormats =
    [
        "ExcludeClipboardContentFromMonitorProcessing",
        "CanIncludeInClipboardHistory",
        "Clipboard Viewer Ignore",
    ];

    public static readonly IReadOnlyList<string> WindowsTerminalExeNames =
    [
        "WindowsTerminal.exe",
        "kitty.exe",
        "alacritty.exe",
        "ConEmu.exe",
        "ConEmu64.exe",
        "wezterm-gui.exe",
        "hyper.exe",
    ];
}

// ---------------------------------------------------------------------------
// Core domain enums
// ---------------------------------------------------------------------------

public enum LibraryType
{
    Clipboard,
    Custom,
}

public enum ContentType
{
    Text,
    Url,
    File,
}

public enum FileSubtype
{
    Image,
    Video,
    Audio,
    Generic,
}

public enum WindowBehavior
{
    Normal,
    Minimize,
    AlwaysOnTop,
}

public enum ThemeMode
{
    Light,
    Dark,
    System,
}

public enum SortMode
{
    Manual,
    ContentType,
    RapidId,
    Note,
    RapidAlias,
}

public enum SortDirection
{
    Asc,
    Desc,
}

public enum SearchScope
{
    Current,
    Global,
}

public enum RapidTokenKind
{
    Id,
    Alias,
}

public enum InsertPartKind
{
    Text,
    FilePath,
}

public enum InsertErrorKind
{
    None,
    TokenNotFound,
    TargetUnavailable,
    FocusDrift,
    ClipboardSnapshotFailed,
    ClipboardWriteFailed,
    PasteSimulationFailed,
    TemplateMissingVariables,
    TemplateCancelled,
    SessionBusy,
    EmptyPayload,
    Unknown,
}

public enum FocusTargetKind
{
    None,
    WeakProcess,
    WindowHandle,
    FocusHandle,
}

public enum ClipboardCapturedKind
{
    Text,
    Url,
    ImageBytes,
    FilePath,
}

public enum ArchiveImportMode
{
    Incremental,
    Overwrite,
}

public enum MissingMediaPolicy
{
    Strict,
    BestEffort,
}

public enum TriggerMode
{
    Multimodal,
    Standard,
    PlainText,
}

public enum ClipboardCaptureStatus
{
    Unknown,
    Listening,
    Paused,
    Faulted,
}

public enum ClipboardPrivacyStatus
{
    Unknown,
    Ready,
    Blocked,
}

public enum PasteStackPhase
{
    Empty,
    Armed,
    Exhausted,
}

// ---------------------------------------------------------------------------
// Persisted records & CRUD inputs
// ---------------------------------------------------------------------------

public sealed record LibraryRecord(
    long Id,
    string Name,
    LibraryType LibraryType,
    long Position,
    long CreatedAt,
    long UpdatedAt);

public sealed record ContentRecord(
    long Id,
    long RapidId,
    long LibraryId,
    ContentType ContentType,
    string? TextValue,
    string? FilePath,
    string? NoteText,
    IReadOnlyList<string> Tags,
    string? ContentFingerprint,
    bool IsStarred,
    long Position,
    long CreatedAt,
    long UpdatedAt,
    string? UrlValue,
    string? ThumbnailPath,
    string? ThumbnailFingerprint,
    string? RapidAlias);

public sealed record CreateLibraryRequest(
    string Name,
    LibraryType LibraryType = LibraryType.Custom);

public sealed record CreateContentRequest(
    long LibraryId,
    ContentType ContentType,
    string? TextValue = null,
    string? FilePath = null,
    string? NoteText = null,
    IReadOnlyList<string>? Tags = null,
    string? UrlValue = null,
    string? ThumbnailPath = null,
    string? ThumbnailFingerprint = null,
    string? RapidAlias = null,
    bool IsStarred = false);

public sealed record UpdateContentRequest(
    long Id,
    string? TextValue = null,
    string? FilePath = null,
    string? NoteText = null,
    string? UrlValue = null,
    string? ThumbnailPath = null,
    string? ThumbnailFingerprint = null);

public sealed record ContentPositionUpdate(
    long ContentId,
    long Position);

public sealed record SearchFilterOptions(
    string Query = "",
    SearchScope Scope = SearchScope.Current,
    long? SelectedLibraryId = null,
    IReadOnlyList<ContentType>? ContentTypes = null,
    IReadOnlyList<string>? SelectedTags = null,
    bool MatchRapidId = true,
    bool MatchRapidAlias = true,
    bool MatchNote = true);

// ---------------------------------------------------------------------------
// Geometry & window targeting
// ---------------------------------------------------------------------------

public sealed record WindowGeometry(
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height);

public sealed record ScreenRect(
    int X,
    int Y,
    int Width,
    int Height);

public sealed record TargetWindowSnapshot(
    nint WindowHandle,
    nint FocusHandle,
    uint ProcessId,
    string? ProcessName,
    string? WindowTitle,
    bool IsTerminal,
    FocusTargetKind TargetKind,
    ScreenRect? CaretOrFocusRect = null,
    ScreenRect? MonitorWorkArea = null)
{
    public bool HasRestorableHandle => WindowHandle != 0;
}

// ---------------------------------------------------------------------------
// Rapid trigger, template & insertion pipeline DTOs
// ---------------------------------------------------------------------------

public sealed record RapidToken(
    RapidTokenKind Kind,
    long? Id,
    string? Alias)
{
    public static RapidToken FromId(long id) => new(RapidTokenKind.Id, id, null);

    public static RapidToken FromAlias(string alias) =>
        new(RapidTokenKind.Alias, null, alias.Trim().ToLowerInvariant());

    public string DisplayText => Kind == RapidTokenKind.Id ? Id!.Value.ToString() : Alias!;
}

public sealed record ParsedTriggerExpression(
    string Prefix,
    IReadOnlyList<RapidToken> Tokens,
    int TriggerCharCount)
{
    public TriggerMode Mode => Prefix switch
    {
        "*-" => TriggerMode.Multimodal,
        "=-" => TriggerMode.PlainText,
        _ => TriggerMode.Standard,
    };
}

public sealed record InsertPart(
    InsertPartKind Kind,
    string Value)
{
    public bool IsFile => Kind == InsertPartKind.FilePath;

    public int? CursorBacksteps { get; init; }

    public static InsertPart FromText(string text, int? cursorBacksteps = null) =>
        new(InsertPartKind.Text, text) { CursorBacksteps = cursorBacksteps };

    public static InsertPart FromFilePath(string filePath) => new(InsertPartKind.FilePath, filePath);
}

public sealed record InsertStep(
    InsertPart Part,
    int OriginalIndex);

public sealed record SkippedInsertPart(
    int OriginalIndex,
    string FilePath,
    string Reason);

public sealed record InsertExecutionPlan(
    IReadOnlyList<InsertStep> Steps,
    IReadOnlyList<SkippedInsertPart> SkippedParts,
    bool HasFilePart)
{
    public int CursorBacksteps { get; init; }

    public bool IsEmpty => Steps.Count == 0;
}

public sealed record InsertResult(
    bool Success,
    InsertErrorKind ErrorKind,
    string Message,
    bool SuppressNotification = false,
    bool DegradedToClipboard = false,
    IReadOnlyList<SkippedInsertPart>? SkippedParts = null)
{
    public static InsertResult Ok(
        string message = "Content inserted successfully",
        IReadOnlyList<SkippedInsertPart>? skippedParts = null) =>
        new(true, InsertErrorKind.None, message, false, false, skippedParts);

    public static InsertResult Fail(
        InsertErrorKind kind,
        string message,
        bool suppressNotification = false,
        bool degradedToClipboard = false,
        IReadOnlyList<SkippedInsertPart>? skippedParts = null) =>
        new(false, kind, message, suppressNotification, degradedToClipboard, skippedParts);
}

public sealed record PendingTemplateJob(
    string RequestId,
    IReadOnlyList<RapidToken> Tokens,
    IReadOnlyList<ContentRecord> Contents,
    IReadOnlyList<string> Variables,
    TargetWindowSnapshot TargetWindow,
    string Separator,
    string SentenceEnd,
    DateTimeOffset CreatedAt)
{
    public bool IsExpired(TimeSpan ttl, DateTimeOffset now) => now - CreatedAt > ttl;
}

public sealed class DirectTriggerDetectedEventArgs(
    ParsedTriggerExpression expression,
    nint foregroundHwnd) : EventArgs
{
    public ParsedTriggerExpression Expression { get; } = expression;
    public nint ForegroundHwnd { get; } = foregroundHwnd;
}

public sealed class MissingTemplateVariablesException(IReadOnlyList<string> missingVariables)
    : Exception($"Missing template values for: {string.Join(", ", missingVariables)}")
{
    public IReadOnlyList<string> MissingVariables { get; } = missingVariables;
}

public sealed class ClipboardPrivacyBlockedEventArgs(
    string reason,
    string? sourceProcess,
    DateTimeOffset timestamp) : EventArgs
{
    public string Reason { get; } = reason;
    public string? SourceProcess { get; } = sourceProcess;
    public DateTimeOffset Timestamp { get; } = timestamp;
}

public sealed class TriggerBufferChangedEventArgs(
    string buffer,
    TriggerMode? prefixMode,
    nint foregroundHwnd) : EventArgs
{
    public string Buffer { get; } = buffer;
    public TriggerMode? PrefixMode { get; } = prefixMode;
    public nint ForegroundHwnd { get; } = foregroundHwnd;
}

public sealed record TemplateBuiltInContext(
    string? OriginalClipboardText = null,
    DateTimeOffset? Now = null);

public sealed record TemplateRenderOutput(
    string RenderedText,
    int CursorBacksteps)
{
    public bool HasCursor => CursorBacksteps >= 0 && HasCursorMarker;
    public bool HasCursorMarker { get; init; }
}

public sealed record TemplateVariableSpec(
    string Name,
    string? DefaultValue,
    IReadOnlyList<string> Choices)
{
    public bool HasChoices => Choices.Count > 0;
}

public sealed record OrderedInsertPlanValidation(
    bool IsValid,
    TriggerMode Mode,
    IReadOnlyList<RapidToken> Tokens,
    IReadOnlyList<ContentRecord> ResolvedContents,
    IReadOnlyList<string> SyntaxErrors,
    IReadOnlyList<string> UnknownAliases)
{
    public bool HasErrors => SyntaxErrors.Count > 0 || UnknownAliases.Count > 0;
}

public sealed record DetectedColorSwatch(
    string RawText,
    string NormalizedHex,
    byte R,
    byte G,
    byte B,
    byte A);

public sealed record OcrCacheEntry(
    string FilePath,
    long FileLength,
    long LastWriteUtcTicks,
    string ExtractedText,
    long IndexedAtUtcTicks);

public sealed record PasteStackEntry(
    long ContentId,
    ContentRecord Content,
    TriggerMode Mode = TriggerMode.Standard);

public sealed record PasteStackSnapshot(
    PasteStackPhase Phase,
    IReadOnlyList<PasteStackEntry> Entries,
    int NextIndex,
    int TotalCount,
    int RemainingCount,
    int PastedCount);

// ---------------------------------------------------------------------------
// Clipboard, archive, recovery & settings DTOs
// ---------------------------------------------------------------------------

public sealed record ClipboardCapturedItem(
    ClipboardCapturedKind Kind,
    string? TextValue = null,
    string? UrlValue = null,
    byte[]? BinaryData = null,
    string? Extension = null,
    string? FilePath = null,
    string? ContentFingerprint = null);

public sealed record ArchiveExportResult(
    string FilePath,
    int LibraryCount,
    int ContentCount,
    int FileCount,
    int SkippedFileCount,
    IReadOnlyList<string> Warnings);

public sealed record ArchiveFormatDetectionResult(
    bool IsSupported,
    string DetectedFormat,
    int? Version,
    int LibraryCount,
    int ContentCount,
    int FileCount,
    string Message);

public sealed record ArchiveImportResult(
    string DetectedFormat,
    int? Version,
    ArchiveImportMode Mode,
    int LibrariesProcessed,
    int ContentsAdded,
    int ContentsUpdated,
    int ContentsSkipped,
    IReadOnlyList<string> Warnings);

public sealed record LostFileMatch(
    long ContentId,
    bool IsThumbnail,
    string OldPath,
    string FoundPath,
    string Fingerprint);

public sealed record AppSettingsSnapshot(
    ThemeMode Theme = ThemeMode.System,
    string Locale = "zh-CN",
    WindowBehavior WindowBehavior = WindowBehavior.Normal,
    WindowGeometry? WindowGeometry = null,
    bool AutoAppendMultiTokenSpace = true,
    string MultiTokenSeparator = " ",
    string MultiTokenSentenceEnd = "",
    bool SoundEnabled = true,
    bool ContentItemTooltipEnabled = false,
    bool QuickSettingsBarVisible = true,
    SortMode ContentSortMode = SortMode.Manual,
    SortDirection ContentSortDirection = SortDirection.Asc,
    bool AutoStartEnabled = false,
    bool StartMinimized = false,
    bool ClipboardMonitoringEnabled = true);

/// <summary>
/// Upstream timing thresholds (in milliseconds) matching src-tauri/src/shortcut/types/core.rs.
/// </summary>
public sealed record InsertTimingConfig(
    int TextClipboardReadyTimeoutMs = 120,
    int TextClipboardPollIntervalMs = 20,
    int TextFocusConfirmTimeoutMs = 520,
    int TextFocusPollIntervalMs = 35,
    int TextPostPasteRestoreDelayMs = 60,
    int InterPartTextDelayMs = 80,
    int FileClipboardReadyTimeoutMs = 420,
    int FileClipboardPollIntervalMs = 40,
    int FileFocusConfirmTimeoutMs = 1250,
    int FileFocusPollIntervalMs = 60,
    int FileFocusStabilityTimeoutMs = 260,
    int FilePostPasteRestoreDelayMs = 120,
    int InterPartFileDelayMs = 140,
    int MultiTokenAotHideWaitMs = 150,
    int MultiTokenFocusStabilizeWaitMs = 100,
    int MultiTokenTransitionWaitMs = 100,
    int PerPartFocusRestoreTimeoutMs = 300,
    int PerPartFocusRestorePollMs = 25,
    int TriggerBufferIdleResetSeconds = 8,
    int BackspaceRetryMax = 3,
    int BackspaceRetryDelayMs = 5)
{
    public static InsertTimingConfig Default { get; } = new();
}
