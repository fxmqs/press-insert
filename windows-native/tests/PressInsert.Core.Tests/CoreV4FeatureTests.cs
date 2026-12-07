using PressInsert.Core.Contracts;
using PressInsert.Core.Data;
using PressInsert.Core.Insertion;
using PressInsert.Core.Media;
using PressInsert.Core.Ocr;
using PressInsert.Core.Parsing;
using PressInsert.Core.Search;
using PressInsert.Core.Templates;
using Xunit;

namespace PressInsert.Core.Tests;

public sealed class CoreV4FeatureTests
{
    private readonly TemplateEngine _templateEngine = new();
    private readonly RapidExpressionParser _parser = new();

    // -----------------------------------------------------------------------
    // 1. TemplateEngine v4: single-pass anti-escape, {{cursor}}, built-ins, defaults/choices
    // -----------------------------------------------------------------------

    [Fact]
    public void TemplateEngine_AdversarialValuesWithDollarAmpersandAndNestedTokens_AreNeverReExpandedOrCorrupted()
    {
        var template = "请按 {{tone=犀利直接}} 风格审查（{{lang=中文|英文}}）：\n{{clipboard}}\n重点：{{cursor}}结束！🚀";
        var clipboardText = "Cost $& $$ $1 {{tone=HACK}} {{date}} {{cursor}}";
        var ctx = new TemplateBuiltInContext(
            OriginalClipboardText: clipboardText,
            Now: new DateTimeOffset(2026, 12, 7, 20, 15, 30, TimeSpan.FromHours(8)));

        var specs = _templateEngine.ExtractVariableSpecs(template);
        Assert.Equal(2, specs.Count);
        Assert.Equal("tone", specs[0].Name);
        Assert.Equal("犀利直接", specs[0].DefaultValue);
        Assert.Empty(specs[0].Choices);
        Assert.Equal("lang", specs[1].Name);
        Assert.Equal("中文", specs[1].DefaultValue);
        Assert.Equal(["中文", "英文"], specs[1].Choices);

        var values = new Dictionary<string, string>
        {
            ["tone"] = "$& $$ {{lang}} {{cursor}}",
            ["lang"] = "英文",
        };

        var output = _templateEngine.RenderWithOutput(template, values, ctx);

        var expected = "请按 $& $$ {{lang}} {{cursor}} 风格审查（英文）：\nCost $& $$ $1 {{tone=HACK}} {{date}} {{cursor}}\n重点：结束！🚀";
        Assert.Equal(expected, output.RenderedText);
        Assert.True(output.HasCursorMarker);
        // Trailing text after real {{cursor}} is "结束！🚀" -> 4 text elements (surrogate pair counts as 1 cursor step).
        Assert.Equal(4, output.CursorBacksteps);
    }

    [Fact]
    public void TemplateEngine_BuiltIns_ZeroPopupAndDeterministicContext()
    {
        var template = "D={{date}} T={{time}} DT={{datetime}} F={{date:yyyy/MM/dd}} ID={{uuid}} C={{clipboard}} [{{cursor}}]{{cursor}}!";
        Assert.Empty(_templateEngine.ExtractVariables(template));
        Assert.Empty(_templateEngine.ExtractVariableSpecs(template));

        var fixedNow = new DateTimeOffset(2026, 12, 7, 9, 5, 42, TimeSpan.FromHours(8));
        var ctx = new TemplateBuiltInContext("clip-body", fixedNow);

        var output = _templateEngine.RenderWithOutput(template, new Dictionary<string, string>(), ctx);

        Assert.Contains("D=2026-12-07", output.RenderedText);
        Assert.Contains("T=09:05:42", output.RenderedText);
        Assert.Contains("DT=2026-12-07 09:05:42", output.RenderedText);
        Assert.Contains("F=2026/12/07", output.RenderedText);
        Assert.Contains("C=clip-body", output.RenderedText);
        Assert.EndsWith("[]!", output.RenderedText);
        Assert.DoesNotContain("{{", output.RenderedText);
        // Trailing text after first {{cursor}} is "]!" -> 2 backsteps (second {{cursor}} stripped).
        Assert.Equal(2, output.CursorBacksteps);

        // Verify valid UUID emitted.
        var idStart = output.RenderedText.IndexOf("ID=", StringComparison.Ordinal) + 3;
        var uuidText = output.RenderedText.Substring(idStart, 36);
        Assert.True(Guid.TryParse(uuidText, out _));
    }

    [Fact]
    public void TemplateEngine_DefaultsAndChoices_FallbackWhenNotProvided_AndPrefillMergesSessionMemory()
    {
        var template = "Tone={{tone=专业}} Lang={{lang=中文|英文|日文}}";
        var output = _templateEngine.RenderWithOutput(template, new Dictionary<string, string>());
        Assert.Equal("Tone=专业 Lang=中文", output.RenderedText);
        Assert.Equal(0, output.CursorBacksteps);

        var specs = _templateEngine.ExtractVariableSpecs(template);
        _templateEngine.RememberValues(new Dictionary<string, string> { ["tone"] = "幽默" });
        var prefill = _templateEngine.GetPrefilledValues(specs);
        Assert.Equal("幽默", prefill["tone"]);
        Assert.Equal("中文", prefill["lang"]);
    }

    [Fact]
    public void TemplateEngine_UserVariablesWithColonsInDefaultsOrChoices_AreParsedAndRenderedWithoutBreakingBuiltInFormats()
    {
        var template = "Link={{url=https://example.com:8443/docs}} Slot={{slot=09:00|14:00}} Note={{note=提示: 详情}} At={{time:HH:mm}}";
        var specs = _templateEngine.ExtractVariableSpecs(template);

        Assert.Equal(3, specs.Count);
        Assert.Equal("url", specs[0].Name);
        Assert.Equal("https://example.com:8443/docs", specs[0].DefaultValue);
        Assert.Empty(specs[0].Choices);

        Assert.Equal("slot", specs[1].Name);
        Assert.Equal("09:00", specs[1].DefaultValue);
        Assert.Equal(["09:00", "14:00"], specs[1].Choices);

        Assert.Equal("note", specs[2].Name);
        Assert.Equal("提示: 详情", specs[2].DefaultValue);
        Assert.Empty(specs[2].Choices);

        var ctx = new TemplateBuiltInContext(Now: new DateTimeOffset(2026, 12, 7, 15, 45, 0, TimeSpan.FromHours(8)));
        var output = _templateEngine.RenderWithOutput(template, new Dictionary<string, string>(), ctx);
        Assert.Equal("Link=https://example.com:8443/docs Slot=09:00 Note=提示: 详情 At=15:45", output.RenderedText);

        var overridden = _templateEngine.RenderWithOutput(
            template,
            new Dictionary<string, string> { ["slot"] = "14:00" },
            ctx);
        Assert.Equal("Link=https://example.com:8443/docs Slot=14:00 Note=提示: 详情 At=15:45", overridden.RenderedText);
    }

    [Fact]
    public void OcrIndexStore_CleansUpTempFileWhenMoveFails()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pi-ocr-tmp-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var imgPath = Path.Combine(tempDir, "shot.png");
            File.WriteAllBytes(imgPath, [1, 2, 3]);

            // Create a directory at the cache file path so File.Move fails deterministically on Windows.
            var blockedCachePath = Path.Combine(tempDir, PressInsertConstants.OcrCacheFileName);
            Directory.CreateDirectory(blockedCachePath);

            var store = new OcrIndexStore(blockedCachePath);
            Assert.True(store.SetText(imgPath, "hello"));

            var residualTemps = Directory.GetFiles(tempDir, "*.tmp");
            Assert.Empty(residualTemps);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -----------------------------------------------------------------------
    // 2. RapidExpressionParser & InsertSequencePlanner strict validation + PlainText/OCR
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("--a++b")]
    [InlineData("--+a")]
    [InlineData("--a+")]
    [InlineData("--")]
    [InlineData("*-a,")]
    [InlineData("=-bad@token")]
    public void ValidateExpression_RejectsIllegalEmptySegmentsAndSyntaxErrorsWithoutSilentSkip(string expr)
    {
        var cardA = MakeTextCard(1, 10, "a", "Alpha");
        var validation = _parser.ValidateExpression(expr, [cardA]);

        Assert.False(validation.IsValid);
        Assert.True(validation.HasErrors);
        Assert.NotEmpty(validation.SyntaxErrors);
    }

    [Fact]
    public void ValidateExpression_ReportsUnknownAliasesAndPreservesDuplicatesInOrder()
    {
        var cardA = MakeTextCard(1, 10, "intro_a", "Intro");
        var cardB = MakeTextCard(2, 20, "review", "Review");

        var unknown = _parser.ValidateExpression("--intro_a+ghost_alias+999", [cardA, cardB]);
        Assert.False(unknown.IsValid);
        Assert.Empty(unknown.SyntaxErrors);
        Assert.Equal(["ghost_alias", "999"], unknown.UnknownAliases);

        var dup = _parser.ValidateExpression("*-intro_a+review+intro_a", [cardA, cardB]);
        Assert.True(dup.IsValid);
        Assert.Equal(TriggerMode.Multimodal, dup.Mode);
        Assert.Equal(3, dup.ResolvedContents.Count);
        Assert.Equal([cardA.Id, cardB.Id, cardA.Id], dup.ResolvedContents.Select(c => c.Id).ToList());
    }

    [Fact]
    public void TryExtractActiveTriggerPrefix_DetectsLivePrefixAndStopsOnWhitespace()
    {
        Assert.True(_parser.TryExtractActiveTriggerPrefix("hi --fb", out var mode1, out var q1));
        Assert.Equal(TriggerMode.Standard, mode1);
        Assert.Equal("fb", q1);

        Assert.True(_parser.TryExtractActiveTriggerPrefix("=-", out var mode2, out var q2));
        Assert.Equal(TriggerMode.PlainText, mode2);
        Assert.Equal(string.Empty, q2);

        Assert.True(_parser.TryExtractActiveTriggerPrefix("*-a+b", out var mode3, out var q3));
        Assert.Equal(TriggerMode.Multimodal, mode3);
        Assert.Equal("a+b", q3);

        Assert.False(_parser.TryExtractActiveTriggerPrefix("--a b", out _, out _));
        Assert.False(_parser.TryExtractActiveTriggerPrefix("plain text", out _, out _));
    }

    [Fact]
    public void InsertSequencePlanner_PlainTextAndTerminalDegradeFilesWithOcr_AndPropagateCursorBacksteps()
    {
        var planner = new InsertSequencePlanner(_templateEngine);
        var textCard = MakeTextCard(1, 10, "tpl", "Hello {{cursor}}world");
        var imgCard = new ContentRecord(2, 20, 1, ContentType.File, null, @"C:\shots\launch_cover.png", null, [], null, false, 1, 1, 1, null, null, null, "pic_f");

        var partsPlain = planner.BuildPartsFromOrderedContents(
            [textCard, imgCard],
            new Dictionary<string, string>(),
            targetIsTerminal: false,
            mode: TriggerMode.PlainText,
            builtInContext: null,
            ocrTextLookup: _ => "2026 Q4 发布会主视觉",
            out _);

        Assert.Equal(2, partsPlain.Count);
        Assert.All(partsPlain, p => Assert.Equal(InsertPartKind.Text, p.Kind));
        Assert.Equal("launch_cover.png\n2026 Q4 发布会主视觉", partsPlain[1].Value);

        var planPlain = planner.PlanSequence(partsPlain, separator: " ", sentenceEnd: "。");
        Assert.False(planPlain.HasFilePart);
        Assert.Single(planPlain.Steps);
        Assert.Equal("Hello world launch_cover.png\n2026 Q4 发布会主视觉。", planPlain.Steps[0].Part.Value);
        // Trailing after {{cursor}}: "world" (5) + " " (1) + "launch_cover.png\n2026 Q4 发布会主视觉" (30) + "。" (1) = 37
        var expectedBacksteps = TemplateEngine.CountCursorSteps("world launch_cover.png\n2026 Q4 发布会主视觉。");
        Assert.Equal(expectedBacksteps, planPlain.CursorBacksteps);

        // Terminal mode sanitizes OCR newlines to single line.
        var partsTerm = planner.BuildPartsFromOrderedContents(
            [imgCard],
            new Dictionary<string, string>(),
            targetIsTerminal: true,
            mode: TriggerMode.Multimodal,
            builtInContext: null,
            ocrTextLookup: _ => "Line1\nLine2",
            out _);
        Assert.Single(partsTerm);
        Assert.Equal(InsertPartKind.Text, partsTerm[0].Kind);
        Assert.Equal("launch_cover.png | Line1 Line2", partsTerm[0].Value);
    }

    // -----------------------------------------------------------------------
    // 3. PinyinMatcher & ContentOrdering OCR + Pinyin integration
    // -----------------------------------------------------------------------

    [Fact]
    public void PinyinMatcher_CoversGb2312Level1_Polyphones_AndMixedQueries()
    {
        Assert.True(PinyinMatcher.IndexedHanziCount >= 3755);

        Assert.Equal("fbkcb", PinyinMatcher.GetInitials("发布开场白"));
        Assert.True(PinyinMatcher.Matches("发布开场白", "fb"));
        Assert.True(PinyinMatcher.Matches("发布开场白", "kcb"));
        Assert.True(PinyinMatcher.Matches("发布开场白", "FBKCB"));
        Assert.True(PinyinMatcher.Matches("2026 Q4 发布会主视觉", "q4fbh"));
        Assert.True(PinyinMatcher.Matches("2026 Q4 发布会主视觉", "zsj"));
        // Polyphone: 重 (c/z) + 渲 (Level-2 override x)
        Assert.True(PinyinMatcher.Matches("重新渲染", "cx"));
        Assert.True(PinyinMatcher.Matches("重新渲染", "zx"));
        Assert.True(PinyinMatcher.Matches("重新渲染", "xr"));
        Assert.False(PinyinMatcher.Matches("发布开场白", "xyz"));
    }

    [Fact]
    public void ContentOrdering_FilterAndSort_MatchesPinyinAndSidecarOcrText()
    {
        var lib = new LibraryRecord(1, "默认", LibraryType.Custom, 0, 1, 1);
        var libs = new Dictionary<long, LibraryRecord> { [1] = lib };
        var textCard = MakeTextCard(1, 10, "intro_a", "你好，这是本期产品发布说明");
        var imgCard = new ContentRecord(2, 20, 1, ContentType.File, null, @"C:\shots\cover.png", null, [], null, false, 1, 1, 1, null, null, null, "pic_f");

        var byPinyin = ContentOrdering.FilterAndSort(
            [textCard, imgCard],
            libs,
            new SearchFilterOptions(Query: "fbsm", Scope: SearchScope.Global),
            SortMode.Manual,
            SortDirection.Asc,
            ocrTextLookup: _ => null,
            enablePinyinMatch: true);
        Assert.Single(byPinyin);
        Assert.Equal(textCard.Id, byPinyin[0].Id);

        var byOcrPinyin = ContentOrdering.FilterAndSort(
            [textCard, imgCard],
            libs,
            new SearchFilterOptions(Query: "zsj", Scope: SearchScope.Global),
            SortMode.Manual,
            SortDirection.Asc,
            ocrTextLookup: c => c.Id == imgCard.Id ? "2026 Q4 发布会主视觉" : null,
            enablePinyinMatch: true);
        Assert.Single(byOcrPinyin);
        Assert.Equal(imgCard.Id, byOcrPinyin[0].Id);
    }

    // -----------------------------------------------------------------------
    // 4. ColorSwatchDetector
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("#C23B22", "#C23B22", 194, 59, 34, 255)]
    [InlineData("#f0a", "#FF00AA", 255, 0, 170, 255)]
    [InlineData("#0f8c", "#00FF88CC", 0, 255, 136, 204)]
    [InlineData("#C23B2280", "#C23B2280", 194, 59, 34, 128)]
    [InlineData("rgb(194, 59, 34)", "#C23B22", 194, 59, 34, 255)]
    [InlineData("rgba(255, 0, 0, 0.5)", "#FF000080", 255, 0, 0, 128)]
    [InlineData("rgba(0, 128, 255, 50%)", "#0080FF80", 0, 128, 255, 128)]
    public void ColorSwatchDetector_ParsesValidHexAndRgbFormats(
        string input,
        string expectedHex,
        byte r,
        byte g,
        byte b,
        byte a)
    {
        Assert.True(ColorSwatchDetector.TryDetect(input, out var swatch));
        Assert.Equal(expectedHex, swatch.NormalizedHex);
        Assert.Equal(r, swatch.R);
        Assert.Equal(g, swatch.G);
        Assert.Equal(b, swatch.B);
        Assert.Equal(a, swatch.A);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#12")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("rgb(256, 0, 0)")]
    [InlineData("rgba(10, 20, 30)")]
    [InlineData("rgba(10, 20, 30, 1.5)")]
    [InlineData("Brand color is #C23B22")]
    [InlineData("#C23B22\n#FFFFFF")]
    public void ColorSwatchDetector_RejectsInvalidAndNonPureColorStrings(string input)
    {
        Assert.False(ColorSwatchDetector.TryDetect(input, out _));
    }

    // -----------------------------------------------------------------------
    // 5. OcrIndexStore sidecar persistence & invalidation
    // -----------------------------------------------------------------------

    [Fact]
    public void OcrIndexStore_PersistsToSidecarJson_AndInvalidatesOnLengthOrTimestampChange()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pi-ocr-store-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dataPaths = new DataPaths(appDataOverride: tempDir);
            Assert.EndsWith(PressInsertConstants.OcrCacheFileName, dataPaths.OcrCachePath, StringComparison.OrdinalIgnoreCase);

            var imgPath = Path.Combine(tempDir, "shot.png");
            File.WriteAllBytes(imgPath, [1, 2, 3, 4]);

            var store1 = new OcrIndexStore(dataPaths.OcrCachePath);
            Assert.True(store1.SetText(imgPath, "  2026 Q4 发布会主视觉  "));
            Assert.True(File.Exists(dataPaths.OcrCachePath));
            Assert.False(File.Exists(dataPaths.DatabasePath)); // Zero pi.db touch!

            // Reload from disk in fresh instance -> cache hit!
            var store2 = new OcrIndexStore(dataPaths.OcrCachePath);
            Assert.True(store2.TryGetValidText(imgPath, out var cached));
            Assert.Equal("2026 Q4 发布会主视觉", cached);

            // Modify file length -> automatic invalidation!
            File.WriteAllBytes(imgPath, [1, 2, 3, 4, 5, 6]);
            Assert.False(store2.TryGetValidText(imgPath, out _));

            // Re-cache, then change only LastWriteTimeUtc -> automatic invalidation!
            Assert.True(store2.SetText(imgPath, "Updated OCR"));
            Assert.True(store2.TryGetValidText(imgPath, out var updated));
            Assert.Equal("Updated OCR", updated);

            File.SetLastWriteTimeUtc(imgPath, File.GetLastWriteTimeUtc(imgPath).AddSeconds(5));
            Assert.False(store2.TryGetValidText(imgPath, out _));

            // Corrupted sidecar JSON never crashes load.
            File.WriteAllText(dataPaths.OcrCachePath, "{not-valid-json");
            var store3 = new OcrIndexStore(dataPaths.OcrCachePath);
            Assert.Empty(store3.GetAllEntries());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -----------------------------------------------------------------------
    // 6. PasteStackState unbounded FIFO, preserves TriggerMode, stops on Exhausted
    // -----------------------------------------------------------------------

    [Fact]
    public void PasteStackState_UnboundedFifo_PreservesTriggerMode_AndStopsStrictlyOnExhausted()
    {
        var stack = new PasteStackState();
        var events = new List<PasteStackSnapshot>();
        stack.StateChanged += (_, snap) => events.Add(snap);

        Assert.Equal(PasteStackPhase.Empty, stack.GetSnapshot().Phase);
        Assert.False(stack.TryPopNext(out _));

        // Load 6 entries (> 3 slots) with mixed TriggerModes.
        var entries = new[]
        {
            new PasteStackEntry(1, MakeTextCard(1, 1, "a", "Item 1"), TriggerMode.Multimodal),
            new PasteStackEntry(2, MakeTextCard(2, 2, "b", "Item 2"), TriggerMode.PlainText),
            new PasteStackEntry(3, MakeTextCard(3, 3, "c", "Item 3"), TriggerMode.Standard),
            new PasteStackEntry(4, MakeTextCard(4, 4, "d", "Item 4"), TriggerMode.PlainText),
            new PasteStackEntry(5, MakeTextCard(5, 5, "e", "Item 5"), TriggerMode.Multimodal),
            new PasteStackEntry(6, MakeTextCard(6, 6, "f", "Item 6"), TriggerMode.Standard),
        };

        var loaded = stack.Load(entries);
        Assert.Equal(PasteStackPhase.Armed, loaded.Phase);
        Assert.Equal(6, loaded.TotalCount);
        Assert.Equal(6, loaded.RemainingCount);
        Assert.Equal(0, loaded.PastedCount);

        for (var i = 0; i < entries.Length; i++)
        {
            Assert.True(stack.TryPeekNext(out var peeked));
            Assert.Equal(entries[i].ContentId, peeked.ContentId);

            Assert.True(stack.TryPopNext(out var popped, out var snap));
            Assert.Equal(entries[i].ContentId, popped.ContentId);
            Assert.Equal(entries[i].Mode, popped.Mode);
            Assert.Equal(i + 1, snap.PastedCount);
            Assert.Equal(entries.Length - (i + 1), snap.RemainingCount);

            if (i < entries.Length - 1)
            {
                Assert.Equal(PasteStackPhase.Armed, snap.Phase);
            }
            else
            {
                Assert.Equal(PasteStackPhase.Exhausted, snap.Phase);
            }
        }

        // Strictly stops on Exhausted — NEVER wraps around or loops!
        Assert.False(stack.TryPeekNext(out _));
        Assert.False(stack.TryPopNext(out _, out var exhaustedSnap));
        Assert.Equal(PasteStackPhase.Exhausted, exhaustedSnap.Phase);
        Assert.Equal(0, exhaustedSnap.RemainingCount);
        Assert.Equal(6, exhaustedSnap.TotalCount);

        // Reset rewinds cleanly to Armed.
        var reset = stack.Reset();
        Assert.Equal(PasteStackPhase.Armed, reset.Phase);
        Assert.Equal(6, reset.RemainingCount);
        Assert.Equal(0, reset.PastedCount);

        // RemoveAt & Clear transitions.
        var afterRemove = stack.RemoveAt(0);
        Assert.Equal(5, afterRemove.TotalCount);
        var cleared = stack.Clear();
        Assert.Equal(PasteStackPhase.Empty, cleared.Phase);
        Assert.Equal(0, cleared.TotalCount);
        Assert.NotEmpty(events);
    }

    private static ContentRecord MakeTextCard(long id, long rapidId, string alias, string text) =>
        new(id, rapidId, 1, ContentType.Text, text, null, null, [], null, false, id, 1, 1, null, null, null, alias);
}
