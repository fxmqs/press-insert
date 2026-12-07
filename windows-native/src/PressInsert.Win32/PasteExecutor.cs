using System.Diagnostics;
using System.Runtime.InteropServices;
using PressInsert.Core.Contracts;
using PressInsert.Win32.Interop;

namespace PressInsert.Win32;

/// <summary>
/// End-to-end Win32 paste executor coordinating atomic session mutual exclusion, clipboard monitor pausing,
/// full-format clipboard snapshot/restore, focus verification and drift detection, backspace removal,
/// and <c>SendInput</c> paste delivery (with clipboard-only degradation if <c>SendInput</c> is blocked).
/// </summary>
public sealed class PasteExecutor : IPasteExecutor
{
    private static readonly ushort[] AllModifierVirtualKeys =
    [
        NativeMethods.VK_LCONTROL,
        NativeMethods.VK_RCONTROL,
        NativeMethods.VK_LMENU,
        NativeMethods.VK_RMENU,
        NativeMethods.VK_LSHIFT,
        NativeMethods.VK_RSHIFT,
        NativeMethods.VK_LWIN,
        NativeMethods.VK_RWIN,
    ];

    private readonly IPressInsertDatabase _database;
    private readonly ITemplateEngine _templateEngine;
    private readonly IInsertSequencePlanner _sequencePlanner;
    private readonly IClipboardEngine _clipboardEngine;
    private readonly IClipboardMonitorService _clipboardMonitor;
    private readonly IForegroundTracker _foregroundTracker;
    private readonly IKeyboardHookService? _keyboardHook;
    private readonly Func<string, string?>? _defaultOcrTextLookup;
    private readonly InsertTimingConfig _timing;

    private int _sessionLock;

    public const int MaxCursorBacksteps = PressInsertConstants.MaxCursorBacksteps;

    // Internal test seams so unit tests can exercise full multi-step/duplicate-token paste
    // pipelines without injecting synthetic keyboard events into the host desktop.
    internal Func<int, int, int, bool>? SendBackspacesHook { get; set; }
    internal Func<bool, bool>? SendPasteHook { get; set; }
    internal Func<bool>? SendAltTabHook { get; set; }
    internal Func<int, int, int, bool>? SendLeftArrowsHook { get; set; }

    public PasteExecutor(
        IPressInsertDatabase database,
        ITemplateEngine templateEngine,
        IInsertSequencePlanner sequencePlanner,
        IClipboardEngine clipboardEngine,
        IClipboardMonitorService clipboardMonitor,
        IForegroundTracker foregroundTracker,
        IKeyboardHookService? keyboardHook = null,
        InsertTimingConfig? timingConfig = null,
        Func<string, string?>? ocrTextLookup = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _templateEngine = templateEngine ?? throw new ArgumentNullException(nameof(templateEngine));
        _sequencePlanner = sequencePlanner ?? throw new ArgumentNullException(nameof(sequencePlanner));
        _clipboardEngine = clipboardEngine ?? throw new ArgumentNullException(nameof(clipboardEngine));
        _clipboardMonitor = clipboardMonitor ?? throw new ArgumentNullException(nameof(clipboardMonitor));
        _foregroundTracker = foregroundTracker ?? throw new ArgumentNullException(nameof(foregroundTracker));
        _keyboardHook = keyboardHook;
        _defaultOcrTextLookup = ocrTextLookup;
        // On real Windows desktops, SendInput is asynchronous: give target apps (WinForms/Electron/WPF)
        // enough breathing room to process Ctrl+V before overwriting/restoring the clipboard when using
        // the default production config, while strictly honoring custom overrides (e.g. fast unit tests).
        bool useDefaultTiming = timingConfig is null || ReferenceEquals(timingConfig, InsertTimingConfig.Default);
        _timing = useDefaultTiming
            ? InsertTimingConfig.Default with
            {
                TextPostPasteRestoreDelayMs = Math.Max(InsertTimingConfig.Default.TextPostPasteRestoreDelayMs, 140),
                FilePostPasteRestoreDelayMs = Math.Max(InsertTimingConfig.Default.FilePostPasteRestoreDelayMs, 220),
                InterPartTextDelayMs = Math.Max(InsertTimingConfig.Default.InterPartTextDelayMs, 140),
                InterPartFileDelayMs = Math.Max(InsertTimingConfig.Default.InterPartFileDelayMs, 220),
            }
            : timingConfig!;
    }

    public bool SendBackspaces(int count, int maxRetries = 3, int retryDelayMs = 5)
    {
        if (SendBackspacesHook is not null)
        {
            return SendBackspacesHook(count, maxRetries, retryDelayMs);
        }

        if (count <= 0)
        {
            return true;
        }

        int attempts = Math.Max(1, maxRetries);
        var inputs = new List<NativeMethods.INPUT>(AllModifierVirtualKeys.Length + (count * 2));

        // Release any physically held modifiers first so Backspace never turns into Ctrl+Backspace.
        foreach (ushort modVk in AllModifierVirtualKeys)
        {
            if ((NativeMethods.GetAsyncKeyState(modVk) & 0x8000) != 0)
            {
                inputs.Add(BuildKeyboardInput(modVk, keyUp: true));
            }
        }

        for (int i = 0; i < count; i++)
        {
            inputs.Add(BuildKeyboardInput(NativeMethods.VK_BACK, keyUp: false));
            inputs.Add(BuildKeyboardInput(NativeMethods.VK_BACK, keyUp: true));
        }

        return SendInputsWithRetry(inputs.ToArray(), attempts, retryDelayMs);
    }

    public bool SendPaste(bool useCtrlShiftV)
    {
        if (SendPasteHook is not null)
        {
            return SendPasteHook(useCtrlShiftV);
        }

        var inputs = new List<NativeMethods.INPUT>(12);

        // Release interfering modifiers that might still be physically held (e.g. Alt from global hotkey).
        ushort[] interfering = useCtrlShiftV
            ? [NativeMethods.VK_LMENU, NativeMethods.VK_RMENU, NativeMethods.VK_LWIN, NativeMethods.VK_RWIN]
            : [NativeMethods.VK_LMENU, NativeMethods.VK_RMENU, NativeMethods.VK_LSHIFT, NativeMethods.VK_RSHIFT, NativeMethods.VK_LWIN, NativeMethods.VK_RWIN];

        foreach (ushort modVk in interfering)
        {
            if ((NativeMethods.GetAsyncKeyState(modVk) & 0x8000) != 0)
            {
                inputs.Add(BuildKeyboardInput(modVk, keyUp: true));
            }
        }

        inputs.Add(BuildKeyboardInput(NativeMethods.VK_LCONTROL, keyUp: false));
        if (useCtrlShiftV)
        {
            inputs.Add(BuildKeyboardInput(NativeMethods.VK_LSHIFT, keyUp: false));
        }
        inputs.Add(BuildKeyboardInput(NativeMethods.VK_V, keyUp: false));
        inputs.Add(BuildKeyboardInput(NativeMethods.VK_V, keyUp: true));
        if (useCtrlShiftV)
        {
            inputs.Add(BuildKeyboardInput(NativeMethods.VK_LSHIFT, keyUp: true));
        }
        inputs.Add(BuildKeyboardInput(NativeMethods.VK_LCONTROL, keyUp: true));

        return SendInputsWithRetry(inputs.ToArray(), maxRetries: 2, retryDelayMs: 5);
    }

    public bool SendAltTab()
    {
        if (SendAltTabHook is not null)
        {
            return SendAltTabHook();
        }

        NativeMethods.INPUT[] inputs =
        [
            BuildKeyboardInput(NativeMethods.VK_LMENU, keyUp: false),
            BuildKeyboardInput(NativeMethods.VK_TAB, keyUp: false),
            BuildKeyboardInput(NativeMethods.VK_TAB, keyUp: true),
            BuildKeyboardInput(NativeMethods.VK_LMENU, keyUp: true),
        ];

        return SendInputsWithRetry(inputs, maxRetries: 1, retryDelayMs: 0);
    }

    public bool SendLeftArrows(int count) =>
        SendLeftArrows(count, _timing.BackspaceRetryMax, _timing.BackspaceRetryDelayMs);

    /// <summary>
    /// Sends <paramref name="count"/> extended <c>VK_LEFT</c> keystrokes (clamped to <see cref="MaxCursorBacksteps"/>)
    /// after releasing any held modifiers, used to position the caret for <c>{{cursor}}</c> template placeholders.
    /// </summary>
    public bool SendLeftArrows(int count, int maxRetries, int retryDelayMs = 5)
    {
        int clamped = Math.Clamp(count, 0, MaxCursorBacksteps);
        if (SendLeftArrowsHook is not null)
        {
            return SendLeftArrowsHook(clamped, maxRetries, retryDelayMs);
        }

        if (clamped <= 0)
        {
            return true;
        }

        int attempts = Math.Max(1, maxRetries);
        var inputs = new List<NativeMethods.INPUT>(AllModifierVirtualKeys.Length + (clamped * 2));

        // Release physically held modifiers so Left never turns into Ctrl+Left or Shift+Left.
        foreach (ushort modVk in AllModifierVirtualKeys)
        {
            if ((NativeMethods.GetAsyncKeyState(modVk) & 0x8000) != 0)
            {
                inputs.Add(BuildKeyboardInput(modVk, keyUp: true));
            }
        }

        for (int i = 0; i < clamped; i++)
        {
            inputs.Add(BuildKeyboardInput(NativeMethods.VK_LEFT, keyUp: false, extendedKey: true));
            inputs.Add(BuildKeyboardInput(NativeMethods.VK_LEFT, keyUp: true, extendedKey: true));
        }

        return SendInputsWithRetry(inputs.ToArray(), attempts, retryDelayMs);
    }

    public Task<InsertResult> ExecuteDirectInsertAsync(
        ParsedTriggerExpression trigger,
        TargetWindowSnapshot target,
        Func<IReadOnlyList<string>, TargetWindowSnapshot, Task<IReadOnlyDictionary<string, string>?>> promptTemplateVariables,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(promptTemplateVariables);

        return ExecuteDirectInsertCoreAsync(
            trigger,
            target,
            (matched, effectiveTarget) =>
            {
                IReadOnlyList<string> variables = _templateEngine.CollectVariables(trigger.Tokens, matched);
                return variables.Count > 0
                    ? () => promptTemplateVariables(variables, effectiveTarget)
                    : null;
            },
            cancellationToken);
    }

    public Task<InsertResult> ExecuteDirectInsertWithSpecsAsync(
        ParsedTriggerExpression trigger,
        TargetWindowSnapshot target,
        Func<IReadOnlyList<TemplateVariableSpec>, TargetWindowSnapshot, Task<IReadOnlyDictionary<string, string>?>> promptTemplateVariableSpecs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(promptTemplateVariableSpecs);

        return ExecuteDirectInsertCoreAsync(
            trigger,
            target,
            (matched, effectiveTarget) =>
            {
                IReadOnlyList<TemplateVariableSpec> specs = _templateEngine.CollectVariableSpecs(trigger.Tokens, matched);
                return specs.Count > 0
                    ? () => promptTemplateVariableSpecs(specs, effectiveTarget)
                    : null;
            },
            cancellationToken);
    }

    private async Task<InsertResult> ExecuteDirectInsertCoreAsync(
        ParsedTriggerExpression trigger,
        TargetWindowSnapshot target,
        Func<IReadOnlyList<ContentRecord>, TargetWindowSnapshot, Func<Task<IReadOnlyDictionary<string, string>?>>?> createPromptInvoker,
        CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _sessionLock, 1, 0) != 0)
        {
            return InsertResult.Fail(InsertErrorKind.SessionBusy, "Another insertion is already in progress.");
        }

        try
        {
            TargetWindowSnapshot effectiveTarget = ResolveEffectiveTarget(target, allowE2EOverride: false);
            if (!IsValidTarget(effectiveTarget))
            {
                return InsertResult.Fail(
                    InsertErrorKind.TargetUnavailable,
                    "Target application is unavailable. Focus the destination window and try again.");
            }

            IReadOnlyList<ContentRecord> matched = _database.GetContentsByTokens(trigger.Tokens);
            if (!AreAllTokensResolved(trigger.Tokens, matched))
            {
                // Upstream parity: silently erase the trigger text and play cancel sound without showing a notification.
                using IDisposable? hookSuspend = _keyboardHook?.SuspendCapture();
                if (_foregroundTracker.HasTargetFocus(effectiveTarget) || _foregroundTracker.RestoreFocus(effectiveTarget))
                {
                    _ = SendBackspaces(trigger.TriggerCharCount, _timing.BackspaceRetryMax, _timing.BackspaceRetryDelayMs);
                }

                return InsertResult.Fail(
                    InsertErrorKind.TokenNotFound,
                    "One or more Rapid tokens were not found.",
                    suppressNotification: true);
            }

            // Capture original clipboard plaintext BEFORE any mutation so {{clipboard}} resolves accurately.
            string? originalClipboardText = TryReadOriginalClipboardText();
            var builtInContext = new TemplateBuiltInContext(originalClipboardText, DateTimeOffset.Now);

            bool backspacesSent = false;
            IReadOnlyDictionary<string, string> templateValues = new Dictionary<string, string>();
            Func<Task<IReadOnlyDictionary<string, string>?>>? promptInvoker = createPromptInvoker(matched, effectiveTarget);

            if (promptInvoker is not null)
            {
                // Erase the trigger token while the destination window still has focus before prompting the user.
                using (IDisposable? hookSuspend = _keyboardHook?.SuspendCapture())
                {
                    if (_foregroundTracker.HasTargetFocus(effectiveTarget) || _foregroundTracker.RestoreFocus(effectiveTarget))
                    {
                        backspacesSent = SendBackspaces(
                            trigger.TriggerCharCount,
                            _timing.BackspaceRetryMax,
                            _timing.BackspaceRetryDelayMs);

                        if (backspacesSent)
                        {
                            // Let the target control finish consuming all queued backspaces before
                            // the template dialog steals foreground focus.
                            int postBackspaceDelayMs = Math.Clamp(25 + (trigger.TriggerCharCount * 3), 30, 120);
                            await Task.Delay(postBackspaceDelayMs, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                IReadOnlyDictionary<string, string>? prompted = await promptInvoker()
                    .ConfigureAwait(false);

                if (prompted is null)
                {
                    return InsertResult.Fail(
                        InsertErrorKind.TemplateCancelled,
                        "Template variable input was cancelled.",
                        suppressNotification: true);
                }

                templateValues = prompted;
            }

            AppSettingsSnapshot settings = _database.LoadSettingsSnapshot();
            string separator = settings.AutoAppendMultiTokenSpace ? settings.MultiTokenSeparator : string.Empty;
            string sentenceEnd = settings.MultiTokenSentenceEnd;

            IReadOnlyList<InsertPart> parts;
            try
            {
                parts = _sequencePlanner.BuildPartsFromContents(
                    trigger.Tokens,
                    matched,
                    templateValues,
                    effectiveTarget.IsTerminal,
                    trigger.Mode,
                    builtInContext,
                    _defaultOcrTextLookup,
                    out _);
            }
            catch (MissingTemplateVariablesException ex)
            {
                return InsertResult.Fail(InsertErrorKind.TemplateMissingVariables, ex.Message);
            }

            InsertExecutionPlan plan = _sequencePlanner.PlanSequence(parts, separator, sentenceEnd);
            if (plan.IsEmpty)
            {
                if (!backspacesSent)
                {
                    using IDisposable? hookSuspend = _keyboardHook?.SuspendCapture();
                    if (_foregroundTracker.HasTargetFocus(effectiveTarget) || _foregroundTracker.RestoreFocus(effectiveTarget))
                    {
                        _ = SendBackspaces(trigger.TriggerCharCount, _timing.BackspaceRetryMax, _timing.BackspaceRetryDelayMs);
                    }
                }

                return InsertResult.Fail(
                    InsertErrorKind.EmptyPayload,
                    BuildUnavailablePayloadMessage(plan.SkippedParts),
                    skippedParts: plan.SkippedParts);
            }

            int backspacesBeforePaste = backspacesSent ? 0 : trigger.TriggerCharCount;
            // Strictly trust plan.CursorBacksteps (planner intentionally zeroes it when the final step is a file).
            int cursorBacksteps = Math.Clamp(plan.CursorBacksteps, 0, MaxCursorBacksteps);
            return await ExecutePlanInternalAsync(plan, effectiveTarget, backspacesBeforePaste, cursorBacksteps, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _sessionLock, 0);
        }
    }

    public Task<InsertResult> ExecuteOrderedInsertAsync(
        IReadOnlyList<ContentRecord> orderedContents,
        TargetWindowSnapshot target,
        IReadOnlyDictionary<string, string>? templateValues = null,
        string separator = " ",
        string sentenceEnd = "",
        CancellationToken cancellationToken = default) =>
        ExecuteOrderedInsertAsync(
            orderedContents,
            target,
            TriggerMode.Standard,
            templateValues,
            separator,
            sentenceEnd,
            ocrTextLookup: null,
            cancellationToken);

    public async Task<InsertResult> ExecuteOrderedInsertAsync(
        IReadOnlyList<ContentRecord> orderedContents,
        TargetWindowSnapshot target,
        TriggerMode mode,
        IReadOnlyDictionary<string, string>? templateValues = null,
        string separator = " ",
        string sentenceEnd = "",
        Func<string, string?>? ocrTextLookup = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedContents);
        ArgumentNullException.ThrowIfNull(target);

        if (orderedContents.Count == 0)
        {
            return InsertResult.Fail(InsertErrorKind.EmptyPayload, "No content items selected for insertion.");
        }

        if (Interlocked.CompareExchange(ref _sessionLock, 1, 0) != 0)
        {
            return InsertResult.Fail(InsertErrorKind.SessionBusy, "Another insertion is already in progress.");
        }

        try
        {
            TargetWindowSnapshot effectiveTarget = ResolveEffectiveTarget(target, allowE2EOverride: true);
            if (!IsValidTarget(effectiveTarget))
            {
                return InsertResult.Fail(
                    InsertErrorKind.TargetUnavailable,
                    "Target application is unavailable. Focus the destination application, then return to PressInsert and try again.");
            }

            string? originalClipboardText = TryReadOriginalClipboardText();
            var builtInContext = new TemplateBuiltInContext(originalClipboardText, DateTimeOffset.Now);

            IReadOnlyDictionary<string, string> values = templateValues ?? new Dictionary<string, string>();
            IReadOnlyList<InsertPart> parts;
            try
            {
                parts = _sequencePlanner.BuildPartsFromOrderedContents(
                    orderedContents,
                    values,
                    effectiveTarget.IsTerminal,
                    mode,
                    builtInContext,
                    ocrTextLookup ?? _defaultOcrTextLookup,
                    out _);
            }
            catch (MissingTemplateVariablesException ex)
            {
                return InsertResult.Fail(InsertErrorKind.TemplateMissingVariables, ex.Message);
            }

            InsertExecutionPlan plan = _sequencePlanner.PlanSequence(parts, separator, sentenceEnd);
            if (plan.IsEmpty)
            {
                return InsertResult.Fail(
                    InsertErrorKind.EmptyPayload,
                    BuildUnavailablePayloadMessage(plan.SkippedParts),
                    skippedParts: plan.SkippedParts);
            }

            // Strictly trust plan.CursorBacksteps (planner intentionally zeroes it when the final step is a file).
            int cursorBacksteps = Math.Clamp(plan.CursorBacksteps, 0, MaxCursorBacksteps);
            return await ExecutePlanInternalAsync(plan, effectiveTarget, backspacesBeforePaste: 0, cursorBacksteps, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _sessionLock, 0);
        }
    }

    private string? TryReadOriginalClipboardText()
    {
        try
        {
            return _clipboardEngine.GetText();
        }
        catch
        {
            return null;
        }
    }

    private async Task<InsertResult> ExecutePlanInternalAsync(
        InsertExecutionPlan plan,
        TargetWindowSnapshot target,
        int backspacesBeforePaste,
        int cursorBacksteps,
        CancellationToken cancellationToken)
    {
        using IDisposable monitorPause = _clipboardMonitor.PauseMonitoring();
        using IDisposable? hookSuspend = _keyboardHook?.SuspendCapture();

        IClipboardSnapshot snapshot;
        try
        {
            snapshot = _clipboardEngine.CaptureSnapshot();
        }
        catch (Exception ex)
        {
            return InsertResult.Fail(
                InsertErrorKind.ClipboardSnapshotFailed,
                $"Could not snapshot the current clipboard; insertion aborted to protect clipboard contents ({ex.Message}).");
        }

        bool clipboardModified = false;
        bool restoreClipboard = true;
        bool clipboardRestored = false;
        try
        {
            int focusTimeout = plan.HasFilePart
                ? _timing.FileFocusConfirmTimeoutMs
                : _timing.TextFocusConfirmTimeoutMs;
            int focusPoll = plan.HasFilePart
                ? _timing.FileFocusPollIntervalMs
                : _timing.TextFocusPollIntervalMs;

            bool wasAlreadyFocused = _foregroundTracker.HasTargetFocus(target);
            bool focused = wasAlreadyFocused || await EnsureTargetFocusAsync(target, focusTimeout, focusPoll, allowAltTabFallback: true, cancellationToken)
                .ConfigureAwait(false);

            if (!focused)
            {
                return InsertResult.Fail(
                    InsertErrorKind.TargetUnavailable,
                    "Could not focus the target application. Insert was cancelled to avoid pasting into the wrong app.",
                    skippedParts: plan.SkippedParts.Count > 0 ? plan.SkippedParts : null);
            }

            if (!wasAlreadyFocused)
            {
                // Allow the newly focused target window to finish processing WM_ACTIVATE / WM_SETFOCUS
                // before sending backspaces or Ctrl+V.
                await Task.Delay(35, cancellationToken).ConfigureAwait(false);
            }

            if (backspacesBeforePaste > 0)
            {
                if (!SendBackspaces(backspacesBeforePaste, _timing.BackspaceRetryMax, _timing.BackspaceRetryDelayMs))
                {
                    return InsertResult.Fail(
                        InsertErrorKind.PasteSimulationFailed,
                        "Failed to erase the direct-insert trigger expression from the target window.");
                }

                // Scale wait with backspace count so target controls finish processing all deletions before Ctrl+V.
                int postBackspaceDelayMs = Math.Clamp(25 + (backspacesBeforePaste * 3), 30, 120);
                await Task.Delay(postBackspaceDelayMs, cancellationToken).ConfigureAwait(false);
            }

            bool lastStepWasFile = false;
            for (int i = 0; i < plan.Steps.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                InsertStep step = plan.Steps[i];

                // Focus drift guard before every paste step.
                if (!_foregroundTracker.HasTargetFocus(target))
                {
                    bool recovered = await EnsureTargetFocusAsync(
                        target,
                        _timing.PerPartFocusRestoreTimeoutMs,
                        _timing.PerPartFocusRestorePollMs,
                        allowAltTabFallback: false,
                        cancellationToken).ConfigureAwait(false);

                    if (!recovered)
                    {
                        return FinalizeAbortWithRestore(
                            InsertResult.Fail(
                                InsertErrorKind.FocusDrift,
                                "Target window lost focus during insertion; remaining parts were aborted.",
                                skippedParts: plan.SkippedParts.Count > 0 ? plan.SkippedParts : null),
                            snapshot,
                            clipboardModified,
                            restoreClipboard,
                            ref clipboardRestored);
                    }
                }

                if (step.Part.IsFile)
                {
                    lastStepWasFile = true;
                    uint seqBefore = _clipboardEngine.GetSequenceNumber();
                    bool wrote = _clipboardEngine.SetFileList([step.Part.Value]);
                    if (wrote || _clipboardEngine.GetSequenceNumber() != seqBefore)
                    {
                        clipboardModified = true;
                    }

                    if (!wrote)
                    {
                        return FinalizeAbortWithRestore(
                            InsertResult.Fail(
                                InsertErrorKind.ClipboardWriteFailed,
                                $"Failed to write file payload '{step.Part.Value}' to Windows clipboard."),
                            snapshot,
                            clipboardModified,
                            restoreClipboard,
                            ref clipboardRestored);
                    }

                    bool ready = await WaitUntilAsync(
                        () => _clipboardEngine.IsFileListReady(),
                        _timing.FileClipboardReadyTimeoutMs,
                        _timing.FileClipboardPollIntervalMs,
                        cancellationToken).ConfigureAwait(false);

                    if (!ready)
                    {
                        return FinalizeAbortWithRestore(
                            InsertResult.Fail(
                                InsertErrorKind.ClipboardWriteFailed,
                                "Timed out waiting for file clipboard format (CF_HDROP) readiness."),
                            snapshot,
                            clipboardModified,
                            restoreClipboard,
                            ref clipboardRestored);
                    }

                    // Re-verify focus right before emitting Ctrl+V.
                    if (!_foregroundTracker.HasTargetFocus(target))
                    {
                        return FinalizeAbortWithRestore(
                            InsertResult.Fail(
                                InsertErrorKind.FocusDrift,
                                "Target window lost focus immediately before file paste."),
                            snapshot,
                            clipboardModified,
                            restoreClipboard,
                            ref clipboardRestored);
                    }

                    if (!SendPaste(useCtrlShiftV: false))
                    {
                        // Degrade cleanly: keep the file payload on the clipboard so the user can paste manually.
                        restoreClipboard = false;
                        return InsertResult.Fail(
                            InsertErrorKind.PasteSimulationFailed,
                            "Paste simulation was blocked; file payload was kept on the clipboard for manual Ctrl+V.",
                            degradedToClipboard: true,
                            skippedParts: plan.SkippedParts.Count > 0 ? plan.SkippedParts : null);
                    }
                }
                else
                {
                    lastStepWasFile = false;
                    uint seqBefore = _clipboardEngine.GetSequenceNumber();
                    bool wrote = _clipboardEngine.SetText(step.Part.Value);
                    if (wrote || _clipboardEngine.GetSequenceNumber() != seqBefore)
                    {
                        clipboardModified = true;
                    }

                    if (!wrote)
                    {
                        return FinalizeAbortWithRestore(
                            InsertResult.Fail(
                                InsertErrorKind.ClipboardWriteFailed,
                                "Failed to write text payload to Windows clipboard."),
                            snapshot,
                            clipboardModified,
                            restoreClipboard,
                            ref clipboardRestored);
                    }

                    bool ready = await WaitUntilAsync(
                        () => _clipboardEngine.IsTextReady(step.Part.Value),
                        _timing.TextClipboardReadyTimeoutMs,
                        _timing.TextClipboardPollIntervalMs,
                        cancellationToken).ConfigureAwait(false);

                    if (!ready)
                    {
                        return FinalizeAbortWithRestore(
                            InsertResult.Fail(
                                InsertErrorKind.ClipboardWriteFailed,
                                "Timed out waiting for text clipboard readiness."),
                            snapshot,
                            clipboardModified,
                            restoreClipboard,
                            ref clipboardRestored);
                    }

                    if (!_foregroundTracker.HasTargetFocus(target))
                    {
                        return FinalizeAbortWithRestore(
                            InsertResult.Fail(
                                InsertErrorKind.FocusDrift,
                                "Target window lost focus immediately before text paste."),
                            snapshot,
                            clipboardModified,
                            restoreClipboard,
                            ref clipboardRestored);
                    }

                    if (!SendPaste(useCtrlShiftV: target.IsTerminal))
                    {
                        restoreClipboard = false;
                        return InsertResult.Fail(
                            InsertErrorKind.PasteSimulationFailed,
                            "Paste simulation was blocked; text payload was kept on the clipboard for manual Ctrl+V.",
                            degradedToClipboard: true,
                            skippedParts: plan.SkippedParts.Count > 0 ? plan.SkippedParts : null);
                    }
                }

                if (i + 1 < plan.Steps.Count)
                {
                    int interDelay = step.Part.IsFile ? _timing.InterPartFileDelayMs : _timing.InterPartTextDelayMs;
                    await Task.Delay(interDelay, cancellationToken).ConfigureAwait(false);
                }
            }

            int restoreDelay = lastStepWasFile || plan.HasFilePart
                ? _timing.FilePostPasteRestoreDelayMs
                : _timing.TextPostPasteRestoreDelayMs;
            await Task.Delay(restoreDelay, cancellationToken).ConfigureAwait(false);

            // Reposition caret for {{cursor}} placeholders AFTER target consumes Ctrl+V, while keyboard hook is suspended.
            // Never send VK_LEFT after a trailing file attachment step.
            if (!lastStepWasFile && cursorBacksteps > 0 && _foregroundTracker.HasTargetFocus(target))
            {
                int clampedSteps = Math.Clamp(cursorBacksteps, 0, MaxCursorBacksteps);
                if (clampedSteps > 0)
                {
                    _ = SendLeftArrows(clampedSteps, _timing.BackspaceRetryMax, _timing.BackspaceRetryDelayMs);
                    if (SendLeftArrowsHook is null)
                    {
                        int settleMs = Math.Clamp(15 + (clampedSteps * 2), 20, 80);
                        await Task.Delay(settleMs, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            // Restore clipboard BEFORE returning success so restore failures are never silently masked.
            if (clipboardModified && restoreClipboard)
            {
                try
                {
                    _clipboardEngine.RestoreSnapshot(snapshot);
                    clipboardRestored = true;
                }
                catch (Exception ex)
                {
                    clipboardRestored = true; // Do not retry the failed restore again in finally.
                    return InsertResult.Fail(
                        InsertErrorKind.ClipboardWriteFailed,
                        $"Content was pasted, but restoring the previous clipboard failed: {ex.Message}",
                        skippedParts: plan.SkippedParts.Count > 0 ? plan.SkippedParts : null);
                }
            }

            string successMsg = plan.SkippedParts.Count > 0
                ? $"Inserted {plan.Steps.Count} step(s); skipped {plan.SkippedParts.Count} unavailable file(s)."
                : "Content inserted successfully";

            return InsertResult.Ok(
                successMsg,
                skippedParts: plan.SkippedParts.Count > 0 ? plan.SkippedParts : null);
        }
        finally
        {
            // Fallback cleanup for cancellation/unexpected exceptions after clipboard mutation.
            if (clipboardModified && restoreClipboard && !clipboardRestored)
            {
                try
                {
                    _clipboardEngine.RestoreSnapshot(snapshot);
                }
                catch
                {
                    // Exception is already propagating.
                }
            }

            snapshot.Dispose();
        }
    }

    private InsertResult FinalizeAbortWithRestore(
        InsertResult abortResult,
        IClipboardSnapshot snapshot,
        bool clipboardModified,
        bool restoreClipboard,
        ref bool clipboardRestored)
    {
        if (!clipboardModified || !restoreClipboard || clipboardRestored)
        {
            return abortResult;
        }

        clipboardRestored = true;
        try
        {
            _clipboardEngine.RestoreSnapshot(snapshot);
            return abortResult;
        }
        catch (Exception ex)
        {
            return abortResult with
            {
                Message = $"{abortResult.Message} Additionally, restoring the previous clipboard failed: {ex.Message}",
            };
        }
    }

    private async Task<bool> EnsureTargetFocusAsync(
        TargetWindowSnapshot target,
        int timeoutMs,
        int pollIntervalMs,
        bool allowAltTabFallback,
        CancellationToken cancellationToken)
    {
        if (_foregroundTracker.HasTargetFocus(target))
        {
            return true;
        }

        _ = _foregroundTracker.RestoreFocus(target);
        if (_foregroundTracker.HasTargetFocus(target))
        {
            return true;
        }

        var sw = Stopwatch.StartNew();
        bool altTabTried = false;
        int halfTimeout = Math.Max(1, timeoutMs / 2);

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_foregroundTracker.HasTargetFocus(target))
            {
                return true;
            }

            if (allowAltTabFallback && !altTabTried && sw.ElapsedMilliseconds >= halfTimeout)
            {
                altTabTried = true;
                _ = SendAltTab();
                await Task.Delay(Math.Max(20, pollIntervalMs), cancellationToken).ConfigureAwait(false);
                _ = _foregroundTracker.RestoreFocus(target);
                continue;
            }

            _ = _foregroundTracker.RestoreFocus(target);
            if (_foregroundTracker.HasTargetFocus(target))
            {
                return true;
            }

            await Task.Delay(Math.Max(10, pollIntervalMs), cancellationToken).ConfigureAwait(false);
        }

        return _foregroundTracker.HasTargetFocus(target);
    }

    private TargetWindowSnapshot ResolveEffectiveTarget(TargetWindowSnapshot supplied, bool allowE2EOverride)
    {
        if (allowE2EOverride && _foregroundTracker is ForegroundTracker tracker)
        {
            TargetWindowSnapshot? e2eTarget = tracker.TryReadE2ETargetOverride();
            if (e2eTarget is not null)
            {
                return e2eTarget;
            }
        }

        if (supplied.HasRestorableHandle)
        {
            return supplied;
        }

        return _foregroundTracker.CurrentTarget ?? supplied;
    }

    private bool IsValidTarget(TargetWindowSnapshot target) =>
        target.HasRestorableHandle && !_foregroundTracker.IsOwnProcessWindow(target.WindowHandle);

    private static bool AreAllTokensResolved(IReadOnlyList<RapidToken> tokens, IReadOnlyList<ContentRecord> matched)
    {
        if (tokens.Count == 0 || matched.Count == 0)
        {
            return false;
        }

        // Database lookup deduplicates by ID/Alias, so repeated tokens (e.g. intro_a+intro_a)
        // validly return fewer records than tokens.Count; check every requested token individually.
        foreach (RapidToken token in tokens)
        {
            bool found = token.Kind == RapidTokenKind.Id
                ? matched.Any(c => c.RapidId == token.Id)
                : matched.Any(c => !string.IsNullOrWhiteSpace(c.RapidAlias) &&
                    string.Equals(c.RapidAlias, token.Alias, StringComparison.OrdinalIgnoreCase));
            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildUnavailablePayloadMessage(IReadOnlyList<SkippedInsertPart> skipped) =>
        skipped.Count > 0
            ? $"Unavailable file payload skipped ({skipped.Count} file(s) missing or empty)."
            : "No insertable payload available.";

    private static async Task<bool> WaitUntilAsync(
        Func<bool> predicate,
        int timeoutMs,
        int pollIntervalMs,
        CancellationToken cancellationToken)
    {
        if (predicate())
        {
            return true;
        }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(Math.Max(5, pollIntervalMs), cancellationToken).ConfigureAwait(false);
            if (predicate())
            {
                return true;
            }
        }

        return predicate();
    }

    private static bool SendInputsWithRetry(NativeMethods.INPUT[] allInputs, int maxRetries, int retryDelayMs)
    {
        if (allInputs.Length == 0)
        {
            return true;
        }

        int cbSize = Marshal.SizeOf<NativeMethods.INPUT>();
        int offset = 0;

        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            int remaining = allInputs.Length - offset;
            if (remaining <= 0)
            {
                return true;
            }

            NativeMethods.INPUT[] slice = offset == 0 ? allInputs : allInputs[offset..];
            uint sent = NativeMethods.SendInput((uint)slice.Length, slice, cbSize);
            offset += (int)sent;

            if (offset >= allInputs.Length)
            {
                return true;
            }

            if (attempt + 1 < maxRetries && retryDelayMs > 0)
            {
                Thread.Sleep(retryDelayMs);
            }
        }

        return offset >= allInputs.Length;
    }

    private static NativeMethods.INPUT BuildKeyboardInput(ushort vk, bool keyUp, bool extendedKey = false) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        U = new NativeMethods.InputUnion
        {
            ki = new NativeMethods.KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)NativeMethods.MapVirtualKeyW(vk, 0),
                dwFlags = (keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0) | (extendedKey ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0),
                time = 0,
                dwExtraInfo = 0,
            },
        },
    };
}
