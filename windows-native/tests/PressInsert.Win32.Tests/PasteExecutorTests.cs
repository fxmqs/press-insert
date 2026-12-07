using PressInsert.Core.Contracts;
using PressInsert.Core.Insertion;
using PressInsert.Core.Templates;
using Xunit;

namespace PressInsert.Win32.Tests;

public sealed class PasteExecutorTests
{
    [Fact]
    public async Task ExecuteOrderedInsertAsync_AbortsWithoutMutatingClipboardWhenSnapshotFails()
    {
        var clipboard = new FakeClipboardEngine { ThrowOnSnapshot = true };
        var tracker = new FakeForegroundTracker { HasFocus = true };
        var executor = CreateExecutor(clipboard, tracker);

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "hello")],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.ClipboardSnapshotFailed, result.ErrorKind);
        Assert.Empty(clipboard.WrittenTexts);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_RejectsOwnProcessOrEmptyTarget()
    {
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { IsOwnWindow = true };
        var executor = CreateExecutor(clipboard, tracker);

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "hello")],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.TargetUnavailable, result.ErrorKind);
        Assert.Empty(clipboard.WrittenTexts);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_ReturnsEmptyPayloadAndPreservesClipboardWhenAllFilesMissing()
    {
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { HasFocus = true };
        var executor = CreateExecutor(clipboard, tracker);

        var missingFile = new ContentRecord(
            Id: 10,
            RapidId: 10,
            LibraryId: 2,
            ContentType: ContentType.File,
            TextValue: null,
            FilePath: @"C:\non-existent-path\missing-file-12345.bin",
            NoteText: null,
            Tags: [],
            ContentFingerprint: null,
            IsStarred: false,
            Position: 0,
            CreatedAt: 0,
            UpdatedAt: 0,
            UrlValue: null,
            ThumbnailPath: null,
            ThumbnailFingerprint: null,
            RapidAlias: "missing");

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [missingFile],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.EmptyPayload, result.ErrorKind);
        Assert.NotNull(result.SkippedParts);
        Assert.Single(result.SkippedParts!);
        Assert.Equal(0, clipboard.SnapshotCount);
    }

    [Fact]
    public async Task ExecuteDirectInsertAsync_UnresolvedTokenReturnsSuppressedTokenNotFound()
    {
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { HasFocus = false };
        var executor = CreateExecutor(clipboard, tracker);

        var trigger = new ParsedTriggerExpression("*-", [RapidToken.FromId(999)], 5);
        InsertResult result = await executor.ExecuteDirectInsertAsync(
            trigger,
            CreateExternalTarget(),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string>?>(null));

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.TokenNotFound, result.ErrorKind);
        Assert.True(result.SuppressNotification);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_DoesNotRestoreClipboardWhenFocusConfirmFails()
    {
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { HasFocus = false };
        var timing = InsertTimingConfig.Default with
        {
            TextFocusConfirmTimeoutMs = 30,
            TextFocusPollIntervalMs = 10,
        };
        var executor = CreateExecutor(clipboard, tracker, timing);
        executor.SendAltTabHook = () => true;

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "hello")],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.TargetUnavailable, result.ErrorKind);
        Assert.Equal(1, clipboard.SnapshotCount);
        Assert.Empty(clipboard.WrittenTexts);
        // Clipboard was never mutated, so RestoreSnapshot must NOT run EmptyClipboard.
        Assert.Equal(0, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteDirectInsertAsync_DoesNotRestoreClipboardWhenSendBackspacesFails()
    {
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { HasFocus = true };
        var db = new FakeDatabase { MatchingContents = [CreateTextContent(1, "hello", alias: "intro_a")] };
        var executor = new PasteExecutor(
            db,
            new FakeTemplateEngine(),
            new FakeSequencePlanner(),
            clipboard,
            new FakeClipboardMonitor(),
            tracker)
        {
            SendBackspacesHook = (_, _, _) => false,
        };

        var trigger = new ParsedTriggerExpression("--", [RapidToken.FromAlias("intro_a")], 9);
        InsertResult result = await executor.ExecuteDirectInsertAsync(
            trigger,
            CreateExternalTarget(),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string>?>(null));

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.PasteSimulationFailed, result.ErrorKind);
        Assert.Equal(1, clipboard.SnapshotCount);
        Assert.Empty(clipboard.WrittenTexts);
        Assert.Equal(0, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_DoesNotRestoreClipboardOnFocusDriftBeforeFirstWrite()
    {
        var clipboard = new FakeClipboardEngine();
        // Focus succeeds initially, then drops BEFORE first clipboard write -> abort without touching clipboard.
        var tracker = new FakeForegroundTracker { HasFocusSequence = [true, false, false, false, false, false] };
        var timing = InsertTimingConfig.Default with
        {
            PerPartFocusRestoreTimeoutMs = 30,
            PerPartFocusRestorePollMs = 10,
        };
        var executor = CreateExecutor(clipboard, tracker, timing);

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "hello")],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.FocusDrift, result.ErrorKind);
        Assert.Equal(1, clipboard.SnapshotCount);
        Assert.Equal(0, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_RestoresClipboardOnFocusDriftAfterClipboardWrite()
    {
        var clipboard = new FakeClipboardEngine();
        // Initial focus OK (1), pre-step focus OK (2), SetText runs, pre-paste focus check fails (3) -> MUST restore!
        var tracker = new FakeForegroundTracker { HasFocusSequence = [true, true, false] };
        var executor = CreateExecutor(clipboard, tracker);

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "hello")],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.FocusDrift, result.ErrorKind);
        Assert.Single(clipboard.WrittenTexts);
        Assert.Equal(1, clipboard.SnapshotCount);
        Assert.Equal(1, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_SurfacesFailureWhenClipboardRestoreThrows()
    {
        var clipboard = new FakeClipboardEngine { ThrowOnRestore = true };
        var tracker = new FakeForegroundTracker { HasFocus = true };
        var timing = InsertTimingConfig.Default with { TextPostPasteRestoreDelayMs = 5 };
        var executor = CreateExecutor(clipboard, tracker, timing);
        executor.SendPasteHook = _ => true;

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "hello")],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.ClipboardWriteFailed, result.ErrorKind);
        Assert.Contains("restore", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_DoesNotRestoreClipboardWhenSetTextFailsWithoutMutatingSequence()
    {
        var clipboard = new FakeClipboardEngine { FailSetText = true };
        var tracker = new FakeForegroundTracker { HasFocus = true };
        var executor = CreateExecutor(clipboard, tracker);

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "hello")],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.ClipboardWriteFailed, result.ErrorKind);
        Assert.Equal(1, clipboard.SnapshotCount);
        // SetText failed before mutating clipboard (sequence unchanged), so RestoreSnapshot must NOT run.
        Assert.Equal(0, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_AppendsRestoreErrorOnFocusDriftAbortWhenRestoreThrows()
    {
        var clipboard = new FakeClipboardEngine { ThrowOnRestore = true };
        // Focus OK initially (1) and pre-step (2), SetText succeeds, pre-paste check drifts (3) -> abort + restore throws.
        var tracker = new FakeForegroundTracker { HasFocusSequence = [true, true, false] };
        var executor = CreateExecutor(clipboard, tracker);

        InsertResult result = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "hello")],
            CreateExternalTarget());

        Assert.False(result.Success);
        Assert.Equal(InsertErrorKind.FocusDrift, result.ErrorKind);
        Assert.Contains("restoring the previous clipboard failed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteDirectInsertAsync_DuplicateTokensResolveAndInsertTwice()
    {
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { HasFocus = true };
        // Mirrors PressInsertDatabase.GetContentsByTokens: returns 1 deduplicated ContentRecord for intro_a+intro_a.
        var db = new FakeDatabase
        {
            MatchingContents = [CreateTextContent(1, "Alpha", alias: "intro_a")],
        };
        var timing = InsertTimingConfig.Default with { TextPostPasteRestoreDelayMs = 5 };

        int backspacesSent = 0;
        int pasteCalls = 0;
        var executor = new PasteExecutor(
            db,
            new FakeTemplateEngine(),
            new TokenExpandingFakePlanner(),
            clipboard,
            new FakeClipboardMonitor(),
            tracker,
            keyboardHook: null,
            timingConfig: timing)
        {
            SendBackspacesHook = (count, _, _) =>
            {
                backspacesSent += count;
                return true;
            },
            SendPasteHook = _ =>
            {
                pasteCalls++;
                return true;
            },
        };

        var trigger = new ParsedTriggerExpression(
            "--",
            [RapidToken.FromAlias("intro_a"), RapidToken.FromAlias("intro_a")],
            TriggerCharCount: 17);

        InsertResult result = await executor.ExecuteDirectInsertAsync(
            trigger,
            CreateExternalTarget(),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string>?>(null));

        Assert.True(result.Success, result.Message);
        Assert.Equal(17, backspacesSent);
        Assert.Equal(1, pasteCalls);
        Assert.Single(clipboard.WrittenTexts);
        Assert.Equal("Alpha Alpha", clipboard.WrittenTexts[0]);
        Assert.Equal(1, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteDirectInsertAsync_ConcurrentCallReturnsSessionBusy()
    {
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { HasFocus = true };
        var db = new FakeDatabase
        {
            MatchingContents = [CreateTextContent(7, "Hello {{name}}")],
        };
        var templateEngine = new FakeTemplateEngine { Variables = ["name"] };
        var executor = new PasteExecutor(
            db,
            templateEngine,
            new FakeSequencePlanner(),
            clipboard,
            new FakeClipboardMonitor(),
            tracker);

        using var promptEntered = new ManualResetEventSlim(false);
        var releasePrompt = new TaskCompletionSource<IReadOnlyDictionary<string, string>?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var trigger = new ParsedTriggerExpression("*-", [RapidToken.FromId(7)], 0);
        Task<InsertResult> first = executor.ExecuteDirectInsertAsync(
            trigger,
            CreateExternalTarget(),
            (_, _) =>
            {
                promptEntered.Set();
                return releasePrompt.Task;
            });

        Assert.True(promptEntered.Wait(TimeSpan.FromSeconds(2)));

        InsertResult second = await executor.ExecuteOrderedInsertAsync(
            [CreateTextContent(1, "other")],
            CreateExternalTarget());

        Assert.False(second.Success);
        Assert.Equal(InsertErrorKind.SessionBusy, second.ErrorKind);

        releasePrompt.SetResult(null); // Cancel template cleanly so first exits without sending real Ctrl+V
        InsertResult firstResult = await first;
        Assert.Equal(InsertErrorKind.TemplateCancelled, firstResult.ErrorKind);
    }

    [Fact]
    public async Task ExecuteDirectInsertAsync_TemplatePromptWaitsAfterBackspacesAndDoesNotResendBackspacesBeforePaste()
    {
        var db = new FakeDatabase
        {
            MatchingContents = [CreateTextContent(4, "Hello {{user}}!", alias: "tpl_greet")],
        };
        var template = new FakeTemplateEngine { Variables = ["user"] };
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { HasFocus = true };
        var timing = InsertTimingConfig.Default with
        {
            TextPostPasteRestoreDelayMs = 0,
            TextClipboardReadyTimeoutMs = 50,
            TextClipboardPollIntervalMs = 5,
        };
        var executor = new PasteExecutor(
            db,
            template,
            new FakeSequencePlanner(),
            clipboard,
            new FakeClipboardMonitor(),
            tracker,
            keyboardHook: null,
            timingConfig: timing);

        var backspaceCounts = new List<int>();
        long backspaceSentAtMs = 0;
        long promptOpenedAtMs = 0;
        int pasteCalls = 0;

        executor.SendBackspacesHook = (count, _, _) =>
        {
            backspaceCounts.Add(count);
            backspaceSentAtMs = Environment.TickCount64;
            return true;
        };
        executor.SendPasteHook = _ =>
        {
            pasteCalls++;
            return true;
        };

        var trigger = new ParsedTriggerExpression("--", [RapidToken.FromAlias("tpl_greet")], 11);
        InsertResult result = await executor.ExecuteDirectInsertAsync(
            trigger,
            CreateExternalTarget(),
            (_, _) =>
            {
                promptOpenedAtMs = Environment.TickCount64;
                return Task.FromResult<IReadOnlyDictionary<string, string>?>(
                    new Dictionary<string, string> { ["user"] = "Alice" });
            });

        Assert.True(result.Success, result.Message);
        Assert.Equal([11], backspaceCounts);
        Assert.True(promptOpenedAtMs - backspaceSentAtMs >= 20, "Prompt must wait for queued backspaces before stealing focus.");
        Assert.Equal(1, pasteCalls);
        Assert.Equal(1, clipboard.RestoreCount);
    }

    [Fact]
    public async Task ExecuteDirectInsertAsync_ResolvesBuiltInClipboardAndSendsLeftArrowsForCursorPlaceholder()
    {
        var realTemplateEngine = new TemplateEngine();
        var realPlanner = new InsertSequencePlanner(realTemplateEngine);
        var db = new FakeDatabase
        {
            MatchingContents = [CreateTextContent(7, "Review({{clipboard}} -> {{cursor}})", alias: "rev")],
        };
        var clipboard = new FakeClipboardEngine();
        clipboard.SetText("ORIGINAL_CLIP");
        clipboard.WrittenTexts.Clear();

        var tracker = new FakeForegroundTracker { HasFocus = true };
        var timing = InsertTimingConfig.Default with
        {
            TextPostPasteRestoreDelayMs = 0,
            TextClipboardReadyTimeoutMs = 50,
            TextClipboardPollIntervalMs = 5,
        };
        var executor = new PasteExecutor(
            db,
            realTemplateEngine,
            realPlanner,
            clipboard,
            new FakeClipboardMonitor(),
            tracker,
            keyboardHook: null,
            timingConfig: timing);

        var leftArrowCounts = new List<int>();
        bool promptCalled = false;
        executor.SendBackspacesHook = (_, _, _) => true;
        executor.SendPasteHook = _ => true;
        executor.SendLeftArrowsHook = (count, _, _) =>
        {
            leftArrowCounts.Add(count);
            return true;
        };

        var trigger = new ParsedTriggerExpression("--", [RapidToken.FromAlias("rev")], 5);
        InsertResult result = await executor.ExecuteDirectInsertAsync(
            trigger,
            CreateExternalTarget(),
            (_, _) =>
            {
                promptCalled = true;
                return Task.FromResult<IReadOnlyDictionary<string, string>?>(new Dictionary<string, string>());
            });

        Assert.True(result.Success, result.Message);
        Assert.False(promptCalled); // Built-in {{clipboard}} and {{cursor}} must not prompt.
        Assert.Single(clipboard.WrittenTexts);
        Assert.Equal("Review(ORIGINAL_CLIP -> )", clipboard.WrittenTexts[0]);
        Assert.Equal([1], leftArrowCounts);
        Assert.Equal(1, clipboard.RestoreCount);

        // Safety clamp verification for excessive backsteps.
        leftArrowCounts.Clear();
        Assert.True(executor.SendLeftArrows(PressInsertConstants.MaxCursorBacksteps + 500));
        Assert.Equal([PressInsertConstants.MaxCursorBacksteps], leftArrowCounts);
    }

    [Fact]
    public async Task ExecuteOrderedInsertAsync_PlainTextModeAndTerminalDegradeFileWithOcrText()
    {
        string tempImage = Path.Combine(Path.GetTempPath(), $"pi-ocr-degrade-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(tempImage, [0x89, 0x50, 0x4E, 0x47]);

        try
        {
            var realTemplateEngine = new TemplateEngine();
            var realPlanner = new InsertSequencePlanner(realTemplateEngine);
            var clipboard = new FakeClipboardEngine();
            var tracker = new FakeForegroundTracker { HasFocus = true };
            var timing = InsertTimingConfig.Default with
            {
                TextPostPasteRestoreDelayMs = 0,
                TextClipboardReadyTimeoutMs = 50,
                TextClipboardPollIntervalMs = 5,
            };
            var executor = new PasteExecutor(
                new FakeDatabase(),
                realTemplateEngine,
                realPlanner,
                clipboard,
                new FakeClipboardMonitor(),
                tracker,
                keyboardHook: null,
                timingConfig: timing,
                ocrTextLookup: path => string.Equals(path, tempImage, StringComparison.OrdinalIgnoreCase)
                    ? "Invoice #2026"
                    : null);

            var pasteCtrlShiftVFlags = new List<bool>();
            executor.SendPasteHook = ctrlShiftV =>
            {
                pasteCtrlShiftVFlags.Add(ctrlShiftV);
                return true;
            };

            var fileRecord = new ContentRecord(
                Id: 20,
                RapidId: 20,
                LibraryId: 2,
                ContentType: ContentType.File,
                TextValue: null,
                FilePath: tempImage,
                NoteText: null,
                Tags: [],
                ContentFingerprint: null,
                IsStarred: false,
                Position: 0,
                CreatedAt: 0,
                UpdatedAt: 0,
                UrlValue: null,
                ThumbnailPath: null,
                ThumbnailFingerprint: null,
                RapidAlias: "img20");

            // 1. PlainText mode (=-) on regular window degrades file to filename + OCR text without CF_HDROP.
            InsertResult plainResult = await executor.ExecuteOrderedInsertAsync(
                [fileRecord],
                CreateExternalTarget(),
                TriggerMode.PlainText);

            Assert.True(plainResult.Success, plainResult.Message);
            Assert.Single(clipboard.WrittenTexts);
            Assert.Contains(Path.GetFileName(tempImage), clipboard.WrittenTexts[0]);
            Assert.Contains("Invoice #2026", clipboard.WrittenTexts[0]);
            Assert.Equal([false], pasteCtrlShiftVFlags);

            // 2. Terminal target in Standard mode also degrades file to text+OCR and pastes via Ctrl+Shift+V.
            clipboard.WrittenTexts.Clear();
            pasteCtrlShiftVFlags.Clear();
            TargetWindowSnapshot terminalTarget = CreateExternalTarget() with
            {
                ProcessName = "WindowsTerminal.exe",
                IsTerminal = true,
            };

            InsertResult termResult = await executor.ExecuteOrderedInsertAsync(
                [fileRecord],
                terminalTarget,
                TriggerMode.Standard);

            Assert.True(termResult.Success, termResult.Message);
            Assert.Single(clipboard.WrittenTexts);
            Assert.Contains(Path.GetFileName(tempImage), clipboard.WrittenTexts[0]);
            Assert.Contains("Invoice #2026", clipboard.WrittenTexts[0]);
            Assert.Equal([true], pasteCtrlShiftVFlags);
        }
        finally
        {
            if (File.Exists(tempImage)) File.Delete(tempImage);
        }
    }

    [Fact]
    public async Task ExecuteDirectInsertAsync_TextWithCursorFollowedByFileStep_SendsZeroLeftArrows()
    {
        string tempInvoice = Path.Combine(Path.GetTempPath(), $"pi-cursor-file-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(tempInvoice, [0x89, 0x50, 0x4E, 0x47]);

        try
        {
            var realTemplateEngine = new TemplateEngine();
            var realPlanner = new InsertSequencePlanner(realTemplateEngine);
            var textWithCursor = CreateTextContent(31, "Prefix {{cursor}} suffix", alias: "tpl_cursor");
            var fileRecord = new ContentRecord(
                Id: 32,
                RapidId: 32,
                LibraryId: 2,
                ContentType: ContentType.File,
                TextValue: null,
                FilePath: tempInvoice,
                NoteText: null,
                Tags: [],
                ContentFingerprint: null,
                IsStarred: false,
                Position: 1,
                CreatedAt: 0,
                UpdatedAt: 0,
                UrlValue: null,
                ThumbnailPath: null,
                ThumbnailFingerprint: null,
                RapidAlias: "invoice");

            var db = new FakeDatabase { MatchingContents = [textWithCursor, fileRecord] };
            var clipboard = new FakeClipboardEngine();
            var tracker = new FakeForegroundTracker { HasFocus = true };
            var timing = InsertTimingConfig.Default with
            {
                TextPostPasteRestoreDelayMs = 0,
                FilePostPasteRestoreDelayMs = 0,
                InterPartTextDelayMs = 0,
                InterPartFileDelayMs = 0,
                TextClipboardReadyTimeoutMs = 50,
                FileClipboardReadyTimeoutMs = 50,
            };

            var executor = new PasteExecutor(
                db,
                realTemplateEngine,
                realPlanner,
                clipboard,
                new FakeClipboardMonitor(),
                tracker,
                keyboardHook: null,
                timingConfig: timing);

            int leftArrowCalls = 0;
            int pasteCalls = 0;
            executor.SendBackspacesHook = (_, _, _) => true;
            executor.SendPasteHook = _ =>
            {
                pasteCalls++;
                return true;
            };
            executor.SendLeftArrowsHook = (_, _, _) =>
            {
                leftArrowCalls++;
                return true;
            };

            var trigger = new ParsedTriggerExpression(
                "*-",
                [RapidToken.FromAlias("tpl_cursor"), RapidToken.FromAlias("invoice")],
                20);

            InsertResult result = await executor.ExecuteDirectInsertAsync(
                trigger,
                CreateExternalTarget(),
                (_, _) => Task.FromResult<IReadOnlyDictionary<string, string>?>(new Dictionary<string, string>()));

            Assert.True(result.Success, result.Message);
            Assert.Equal(2, pasteCalls);
            Assert.Equal(0, leftArrowCalls);
            Assert.Single(clipboard.WrittenTexts);
            Assert.Equal("Prefix  suffix", clipboard.WrittenTexts[0]);
            Assert.Equal(1, clipboard.RestoreCount);
        }
        finally
        {
            if (File.Exists(tempInvoice)) File.Delete(tempInvoice);
        }
    }

    [Fact]
    public async Task ExecuteDirectInsertWithSpecsAsync_ForwardsDefaultsAndChoicesSpecsToPrompt()
    {
        var realTemplateEngine = new TemplateEngine();
        var realPlanner = new InsertSequencePlanner(realTemplateEngine);
        var db = new FakeDatabase
        {
            MatchingContents = [CreateTextContent(41, "Tone={{tone=Direct}}, Lang={{lang=ZH|EN|JP}}", alias: "tpl_spec")],
        };
        var clipboard = new FakeClipboardEngine();
        var tracker = new FakeForegroundTracker { HasFocus = true };
        var timing = InsertTimingConfig.Default with
        {
            TextPostPasteRestoreDelayMs = 0,
            TextClipboardReadyTimeoutMs = 50,
            TextClipboardPollIntervalMs = 5,
        };
        var executor = new PasteExecutor(
            db,
            realTemplateEngine,
            realPlanner,
            clipboard,
            new FakeClipboardMonitor(),
            tracker,
            keyboardHook: null,
            timingConfig: timing);

        executor.SendBackspacesHook = (_, _, _) => true;
        executor.SendPasteHook = _ => true;

        IReadOnlyList<TemplateVariableSpec>? receivedSpecs = null;
        var trigger = new ParsedTriggerExpression("--", [RapidToken.FromAlias("tpl_spec")], 10);

        // Invoke through IPasteExecutor interface to prove interface dispatch bypasses the DIM fallback.
        IPasteExecutor interfaceExecutor = executor;
        InsertResult result = await interfaceExecutor.ExecuteDirectInsertWithSpecsAsync(
            trigger,
            CreateExternalTarget(),
            (specs, _) =>
            {
                receivedSpecs = specs;
                return Task.FromResult<IReadOnlyDictionary<string, string>?>(new Dictionary<string, string>
                {
                    ["tone"] = specs[0].DefaultValue ?? string.Empty,
                    ["lang"] = specs[1].Choices[1],
                });
            });

        Assert.True(result.Success, result.Message);
        Assert.NotNull(receivedSpecs);
        Assert.Equal(2, receivedSpecs!.Count);
        Assert.Equal("tone", receivedSpecs[0].Name);
        Assert.Equal("Direct", receivedSpecs[0].DefaultValue);
        Assert.Empty(receivedSpecs[0].Choices);

        Assert.Equal("lang", receivedSpecs[1].Name);
        Assert.Equal("ZH", receivedSpecs[1].DefaultValue);
        Assert.Equal(["ZH", "EN", "JP"], receivedSpecs[1].Choices);

        Assert.Single(clipboard.WrittenTexts);
        Assert.Equal("Tone=Direct, Lang=EN", clipboard.WrittenTexts[0]);
        Assert.Equal(1, clipboard.RestoreCount);
    }

    private static PasteExecutor CreateExecutor(
        FakeClipboardEngine clipboard,
        FakeForegroundTracker tracker,
        InsertTimingConfig? timing = null) =>
        new(
            new FakeDatabase(),
            new FakeTemplateEngine(),
            new FakeSequencePlanner(),
            clipboard,
            new FakeClipboardMonitor(),
            tracker,
            keyboardHook: null,
            timingConfig: timing);

    private static TargetWindowSnapshot CreateExternalTarget() => new(
        WindowHandle: new nint(0x5555),
        FocusHandle: new nint(0x5556),
        ProcessId: 999999,
        ProcessName: "notepad.exe",
        WindowTitle: "Test Target",
        IsTerminal: false,
        TargetKind: FocusTargetKind.FocusHandle);

    private static ContentRecord CreateTextContent(long id, string text, string? alias = null) => new(
        Id: id,
        RapidId: id,
        LibraryId: 2,
        ContentType: ContentType.Text,
        TextValue: text,
        FilePath: null,
        NoteText: null,
        Tags: [],
        ContentFingerprint: null,
        IsStarred: false,
        Position: 0,
        CreatedAt: 0,
        UpdatedAt: 0,
        UrlValue: null,
        ThumbnailPath: null,
        ThumbnailFingerprint: null,
        RapidAlias: alias);

    private sealed class FakeSnapshot : IClipboardSnapshot
    {
        public bool IsEmpty => false;
        public void Dispose() { }
    }

    private sealed class FakeClipboardEngine : IClipboardEngine
    {
        public bool ThrowOnSnapshot { get; set; }
        public bool ThrowOnRestore { get; set; }
        public bool FailSetText { get; set; }
        public int SnapshotCount { get; private set; }
        public int RestoreCount { get; private set; }
        public List<string> WrittenTexts { get; } = [];
        private string? _text;
        private uint _sequence = 1;

        public IClipboardSnapshot CaptureSnapshot()
        {
            if (ThrowOnSnapshot) throw new InvalidOperationException("Clipboard locked");
            SnapshotCount++;
            return new FakeSnapshot();
        }

        public void RestoreSnapshot(IClipboardSnapshot snapshot)
        {
            RestoreCount++;
            _sequence++;
            if (ThrowOnRestore) throw new InvalidOperationException("Restore failed");
        }

        public bool SetText(string text)
        {
            if (FailSetText)
            {
                return false;
            }
            _text = text;
            _sequence++;
            WrittenTexts.Add(text);
            return true;
        }

        public string? GetText() => _text;
        public bool SetFileList(IReadOnlyList<string> filePaths)
        {
            _sequence++;
            return true;
        }
        public bool IsTextReady(string expectedText) => _text == expectedText;
        public bool IsFileListReady() => true;
        public ClipboardCapturedItem? ReadCurrentItem() => null;
        public uint GetSequenceNumber() => _sequence;
    }

    private sealed class FakeClipboardMonitor : IClipboardMonitorService
    {
        public bool IsRunning => false;
        public event EventHandler<ClipboardCapturedItem>? ClipboardChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public IDisposable PauseMonitoring() => new NoOpDisposable();
        public void Dispose() { }
    }

    private sealed class FakeForegroundTracker : IForegroundTracker
    {
        public bool HasFocus { get; set; }
        public bool IsOwnWindow { get; set; }
        public bool[]? HasFocusSequence { get; set; }
        private int _focusIdx;

        public TargetWindowSnapshot? CurrentTarget => null;
        public event EventHandler<TargetWindowSnapshot>? ExternalTargetChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public TargetWindowSnapshot CaptureForegroundWindow() => CreateExternalTarget();
        public TargetWindowSnapshot CaptureWindowInfo(nint hwnd) => CreateExternalTarget();

        public bool HasTargetFocus(TargetWindowSnapshot target)
        {
            if (HasFocusSequence is { Length: > 0 })
            {
                int idx = Math.Min(_focusIdx++, HasFocusSequence.Length - 1);
                return HasFocusSequence[idx];
            }
            return HasFocus;
        }

        public bool RestoreFocus(TargetWindowSnapshot target) => false;
        public bool IsOwnProcessWindow(nint hwnd) => IsOwnWindow;
        public bool IsTerminalProcess(string? processName) => false;
        public ScreenRect? TryGetCaretOrFocusRect(TargetWindowSnapshot target) => null;
        public ScreenRect? TryGetMonitorWorkArea(nint hwnd) => null;
        public void Dispose() { }
    }

    private sealed class FakeTemplateEngine : ITemplateEngine
    {
        public IReadOnlyList<string> Variables { get; set; } = [];
        public IReadOnlyList<string> ExtractVariables(string text) => Variables;
        public IReadOnlyList<string> CollectVariables(IReadOnlyList<RapidToken> tokens, IReadOnlyList<ContentRecord> contents) => Variables;
        public string SanitizeValue(string value, bool targetIsTerminal) => value;
        public IReadOnlyDictionary<string, string> SanitizeValues(IReadOnlyDictionary<string, string> values, bool targetIsTerminal) => values;
        public string RenderText(string text, IReadOnlyDictionary<string, string> values) => text;
        public bool TryRenderText(string text, IReadOnlyDictionary<string, string> values, out string rendered, out IReadOnlyList<string> missingVariables)
        {
            rendered = text;
            missingVariables = [];
            return true;
        }
    }

    private sealed class FakeSequencePlanner : IInsertSequencePlanner
    {
        public IReadOnlyList<InsertPart> BuildPartsFromContents(
            IReadOnlyList<RapidToken> tokens,
            IReadOnlyList<ContentRecord> contents,
            IReadOnlyDictionary<string, string> templateValues,
            bool targetIsTerminal) =>
            contents.Select(c => c.ContentType == ContentType.File
                ? InsertPart.FromFilePath(c.FilePath ?? string.Empty)
                : InsertPart.FromText(c.TextValue ?? c.UrlValue ?? string.Empty)).ToArray();

        public InsertExecutionPlan PlanSequence(
            IReadOnlyList<InsertPart> parts,
            string separator = " ",
            string sentenceEnd = "",
            Func<string, bool>? fileExistsCheck = null)
        {
            Func<string, bool> exists = fileExistsCheck ?? File.Exists;
            var steps = new List<InsertStep>();
            var skipped = new List<SkippedInsertPart>();
            bool hasFile = false;

            for (int i = 0; i < parts.Count; i++)
            {
                InsertPart p = parts[i];
                if (p.IsFile)
                {
                    if (!exists(p.Value))
                    {
                        skipped.Add(new SkippedInsertPart(i, p.Value, "File does not exist"));
                        continue;
                    }
                    hasFile = true;
                }
                steps.Add(new InsertStep(p, i));
            }

            return new InsertExecutionPlan(steps, skipped, hasFile);
        }

        public string JoinTextParts(IReadOnlyList<string> textParts, string separator = " ", string sentenceEnd = "") =>
            string.Join(separator, textParts) + sentenceEnd;
    }

    private sealed class TokenExpandingFakePlanner : IInsertSequencePlanner
    {
        public IReadOnlyList<InsertPart> BuildPartsFromContents(
            IReadOnlyList<RapidToken> tokens,
            IReadOnlyList<ContentRecord> contents,
            IReadOnlyDictionary<string, string> templateValues,
            bool targetIsTerminal)
        {
            var parts = new List<InsertPart>(tokens.Count);
            foreach (RapidToken token in tokens)
            {
                ContentRecord? match = token.Kind == RapidTokenKind.Id
                    ? contents.FirstOrDefault(c => c.RapidId == token.Id)
                    : contents.FirstOrDefault(c => string.Equals(c.RapidAlias, token.Alias, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    parts.Add(InsertPart.FromText(match.TextValue ?? string.Empty));
                }
            }
            return parts;
        }

        public InsertExecutionPlan PlanSequence(
            IReadOnlyList<InsertPart> parts,
            string separator = " ",
            string sentenceEnd = "",
            Func<string, bool>? fileExistsCheck = null)
        {
            string merged = JoinTextParts(parts.Select(p => p.Value).ToArray(), separator, sentenceEnd);
            return new InsertExecutionPlan([new InsertStep(InsertPart.FromText(merged), 0)], [], HasFilePart: false);
        }

        public string JoinTextParts(IReadOnlyList<string> textParts, string separator = " ", string sentenceEnd = "") =>
            string.Join(separator, textParts) + sentenceEnd;
    }

    private sealed class FakeDatabase : IPressInsertDatabase
    {
        public string DatabasePath => string.Empty;
        public string AppDataDirectory => string.Empty;
        public void Initialize() { }
        public string? CreateBackupIfNeeded() => null;
        public IReadOnlyList<LibraryRecord> GetLibraries() => [];
        public LibraryRecord? GetLibrary(long id) => null;
        public LibraryRecord GetOrCreateClipboardLibrary() => throw new NotImplementedException();
        public LibraryRecord CreateLibrary(CreateLibraryRequest request) => throw new NotImplementedException();
        public LibraryRecord RenameLibrary(long id, string newName) => throw new NotImplementedException();
        public void UpdateLibraryPosition(long id, long newPosition) { }
        public void DeleteLibrary(long id) { }
        public int ClearLibraryContents(long libraryId) => 0;
        public IReadOnlyList<ContentRecord> GetContents(long libraryId) => [];
        public IReadOnlyList<ContentRecord> GetAllContents() => [];
        public ContentRecord? GetContent(long id) => null;
        public IReadOnlyList<ContentRecord> MatchingContents { get; set; } = [];
        public IReadOnlyList<ContentRecord> GetContentsByTokens(IReadOnlyList<RapidToken> tokens) => MatchingContents;
        public ContentRecord CreateContent(CreateContentRequest request) => throw new NotImplementedException();
        public ContentRecord UpdateContent(UpdateContentRequest request) => throw new NotImplementedException();
        public ContentRecord UpdateContentTags(long id, IReadOnlyList<string> tags) => throw new NotImplementedException();
        public ContentRecord UpdateContentStarred(long id, bool isStarred) => throw new NotImplementedException();
        public ContentRecord UpdateContentRapidId(long id, long newRapidId) => throw new NotImplementedException();
        public ContentRecord UpdateContentRapidAlias(long id, string? newRapidAlias) => throw new NotImplementedException();
        public ContentRecord UpdateContentThumbnail(long id, string? thumbnailPath, string? thumbnailFingerprint = null) => throw new NotImplementedException();
        public void UpdateContentPositions(long libraryId, IReadOnlyList<ContentPositionUpdate> updates) { }
        public ContentRecord TransferContentToLibrary(long contentId, long targetLibraryId) => throw new NotImplementedException();
        public void DeleteContent(long id) { }
        public ContentRecord UpsertClipboardContent(ClipboardCapturedItem item) => throw new NotImplementedException();
        public IReadOnlyList<ContentRecord> SearchContents(SearchFilterOptions options, SortMode sortMode = SortMode.Manual, SortDirection sortDirection = SortDirection.Asc) => [];
        public string? GetSetting(string key) => null;
        public void SetSetting(string key, string value) { }
        public AppSettingsSnapshot LoadSettingsSnapshot() => new();
        public void SaveSettingsSnapshot(AppSettingsSnapshot snapshot) { }
        public void Dispose() { }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
