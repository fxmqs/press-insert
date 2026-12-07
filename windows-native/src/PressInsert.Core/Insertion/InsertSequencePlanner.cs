using PressInsert.Core.Contracts;
using PressInsert.Core.Parsing;
using PressInsert.Core.Templates;

namespace PressInsert.Core.Insertion;

/// <summary>
/// Pure sequence planner that resolves Rapid tokens to <see cref="InsertPart"/>s,
/// preserves duplicate order, merges consecutive text/URL parts with configured separator
/// and sentence-end suffix, supports <see cref="TriggerMode.PlainText"/> (<c>=-</c>) / terminal
/// file-to-text+OCR degradation, tracks exact <c>{{cursor}}</c> backsteps, skips unavailable file
/// parts without aborting, and keeps file steps separate.
/// </summary>
public sealed class InsertSequencePlanner : IInsertSequencePlanner
{
    private readonly ITemplateEngine _templateEngine;
    private readonly RapidExpressionParser _expressionParser = new();

    public InsertSequencePlanner(ITemplateEngine templateEngine)
    {
        _templateEngine = templateEngine ?? throw new ArgumentNullException(nameof(templateEngine));
    }

    public OrderedInsertPlanValidation ValidateAndResolveExpression(
        string expression,
        IReadOnlyList<ContentRecord> contents,
        TriggerMode defaultMode = TriggerMode.Standard) =>
        _expressionParser.ValidateExpression(expression, contents, defaultMode);

    public IReadOnlyList<InsertPart> BuildPartsFromContents(
        IReadOnlyList<RapidToken> tokens,
        IReadOnlyList<ContentRecord> contents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal) =>
        BuildPartsFromContentsInternal(
            tokens,
            contents,
            templateValues,
            targetIsTerminal,
            mode: TriggerMode.Standard,
            builtInContext: null,
            ocrTextLookup: null,
            degradeFilesInTerminal: false,
            out _);

    public IReadOnlyList<InsertPart> BuildPartsFromContents(
        IReadOnlyList<RapidToken> tokens,
        IReadOnlyList<ContentRecord> contents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal,
        TriggerMode mode,
        TemplateBuiltInContext? builtInContext,
        Func<string, string?>? ocrTextLookup,
        out int cursorBacksteps) =>
        BuildPartsFromContentsInternal(
            tokens,
            contents,
            templateValues,
            targetIsTerminal,
            mode,
            builtInContext,
            ocrTextLookup,
            degradeFilesInTerminal: true,
            out cursorBacksteps);

    /// <summary>
    /// Builds insert parts directly from an ordered list of selected contents (Quick Insert / card insert).
    /// </summary>
    public IReadOnlyList<InsertPart> BuildPartsFromOrderedContents(
        IReadOnlyList<ContentRecord> orderedContents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal) =>
        BuildPartsFromOrderedContentsInternal(
            orderedContents,
            templateValues,
            targetIsTerminal,
            mode: TriggerMode.Standard,
            builtInContext: null,
            ocrTextLookup: null,
            degradeFilesInTerminal: false,
            out _);

    public IReadOnlyList<InsertPart> BuildPartsFromOrderedContents(
        IReadOnlyList<ContentRecord> orderedContents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal,
        TriggerMode mode,
        TemplateBuiltInContext? builtInContext,
        Func<string, string?>? ocrTextLookup,
        out int cursorBacksteps) =>
        BuildPartsFromOrderedContentsInternal(
            orderedContents,
            templateValues,
            targetIsTerminal,
            mode,
            builtInContext,
            ocrTextLookup,
            degradeFilesInTerminal: true,
            out cursorBacksteps);

    public InsertExecutionPlan PlanSequence(
        IReadOnlyList<InsertPart> parts,
        string separator = " ",
        string sentenceEnd = "",
        Func<string, bool>? fileExistsCheck = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var exists = fileExistsCheck ?? File.Exists;
        var effectiveSeparator = separator ?? string.Empty;
        var effectiveSentenceEnd = sentenceEnd ?? string.Empty;

        var steps = new List<InsertStep>();
        var skipped = new List<SkippedInsertPart>();
        var textRun = new List<(string Text, int? CursorBacksteps)>();
        var textRunStartIndex = -1;
        var stepBacksteps = new List<int?>();

        void FlushTextRun()
        {
            if (textRun.Count == 0)
            {
                return;
            }

            var merged = JoinTextParts(textRun.Select(x => x.Text).ToList(), effectiveSeparator, string.Empty);
            if (merged.Length > 0)
            {
                // Compute backsteps relative to the end of this merged text step if any part contained {{cursor}}.
                int? runBacksteps = null;
                var sepSteps = TemplateEngine.CountCursorSteps(effectiveSeparator);
                for (var idx = 0; idx < textRun.Count; idx++)
                {
                    if (textRun[idx].CursorBacksteps.HasValue)
                    {
                        var backsteps = textRun[idx].CursorBacksteps!.Value;
                        for (var trailing = idx + 1; trailing < textRun.Count; trailing++)
                        {
                            backsteps += sepSteps + TemplateEngine.CountCursorSteps(textRun[trailing].Text);
                        }

                        runBacksteps = backsteps;
                        break;
                    }
                }

                steps.Add(new InsertStep(InsertPart.FromText(merged), textRunStartIndex));
                stepBacksteps.Add(runBacksteps);
            }

            textRun.Clear();
            textRunStartIndex = -1;
        }

        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.Kind == InsertPartKind.Text)
            {
                if (string.IsNullOrEmpty(part.Value) && !part.CursorBacksteps.HasValue)
                {
                    continue;
                }

                if (textRun.Count == 0)
                {
                    textRunStartIndex = i;
                }

                textRun.Add((part.Value, part.CursorBacksteps));
                continue;
            }

            FlushTextRun();

            var filePath = part.Value?.Trim() ?? string.Empty;
            if (filePath.Length == 0)
            {
                skipped.Add(new SkippedInsertPart(i, string.Empty, "File path is empty"));
                continue;
            }

            if (!exists(filePath))
            {
                skipped.Add(new SkippedInsertPart(i, filePath, $"File not found: {filePath}"));
                continue;
            }

            steps.Add(new InsertStep(InsertPart.FromFilePath(filePath), i));
            stepBacksteps.Add(null);
        }

        FlushTextRun();

        // Append sentence-end suffix once to the final text step (if non-empty) and adjust backsteps.
        if (!string.IsNullOrEmpty(effectiveSentenceEnd))
        {
            var sentenceEndSteps = TemplateEngine.CountCursorSteps(effectiveSentenceEnd);
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                if (!steps[i].Part.IsFile)
                {
                    var current = steps[i];
                    steps[i] = current with { Part = InsertPart.FromText(current.Part.Value + effectiveSentenceEnd) };
                    if (stepBacksteps[i].HasValue)
                    {
                        stepBacksteps[i] = stepBacksteps[i]!.Value + sentenceEndSteps;
                    }

                    break;
                }
            }
        }

        // Cursor backsteps apply cleanly when the final step itself carries a {{cursor}} marker.
        var finalCursorBacksteps = 0;
        if (steps.Count > 0 && !steps[^1].Part.IsFile && stepBacksteps[^1].HasValue)
        {
            finalCursorBacksteps = stepBacksteps[^1]!.Value;
        }

        var hasFilePart = steps.Any(step => step.Part.IsFile);
        return new InsertExecutionPlan(steps, skipped, hasFilePart)
        {
            CursorBacksteps = finalCursorBacksteps,
        };
    }

    public string JoinTextParts(IReadOnlyList<string> textParts, string separator = " ", string sentenceEnd = "")
    {
        ArgumentNullException.ThrowIfNull(textParts);
        if (textParts.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(separator ?? string.Empty, textParts) + (sentenceEnd ?? string.Empty);
    }

    public static string FormatDegradedFileText(
        ContentRecord content,
        Func<string, string?>? ocrTextLookup,
        bool targetIsTerminal)
    {
        var rawPath = content.FilePath?.Trim() ?? string.Empty;
        var fileName = string.IsNullOrEmpty(rawPath)
            ? "[file]"
            : Path.GetFileName(rawPath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = rawPath;
        }

        var ocrText = !string.IsNullOrEmpty(rawPath) && ocrTextLookup is not null
            ? (ocrTextLookup(rawPath) ?? string.Empty).Trim()
            : string.Empty;

        if (ocrText.Length == 0)
        {
            return fileName;
        }

        if (targetIsTerminal)
        {
            var singleLineOcr = ocrText
                .Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal)
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\t", " ", StringComparison.Ordinal);
            return $"{fileName} | {singleLineOcr}";
        }

        return $"{fileName}\n{ocrText}";
    }

    private IReadOnlyList<InsertPart> BuildPartsFromContentsInternal(
        IReadOnlyList<RapidToken> tokens,
        IReadOnlyList<ContentRecord> contents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal,
        TriggerMode mode,
        TemplateBuiltInContext? builtInContext,
        Func<string, string?>? ocrTextLookup,
        bool degradeFilesInTerminal,
        out int cursorBacksteps)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(contents);
        ArgumentNullException.ThrowIfNull(templateValues);

        var sanitized = _templateEngine.SanitizeValues(templateValues, targetIsTerminal);
        var effectiveContext = SanitizeBuiltInContext(builtInContext, targetIsTerminal);
        var parts = new List<InsertPart>(tokens.Count);
        cursorBacksteps = 0;

        foreach (var token in tokens)
        {
            var content = TemplateEngine.FindContentMatchingToken(contents, token);
            if (content is null)
            {
                throw new KeyNotFoundException($"Content for token '{token.DisplayText}' was not found.");
            }

            AppendContentPart(
                parts,
                content,
                sanitized,
                effectiveContext,
                mode,
                targetIsTerminal,
                degradeFilesInTerminal,
                ocrTextLookup,
                ref cursorBacksteps);
        }

        return parts;
    }

    private IReadOnlyList<InsertPart> BuildPartsFromOrderedContentsInternal(
        IReadOnlyList<ContentRecord> orderedContents,
        IReadOnlyDictionary<string, string> templateValues,
        bool targetIsTerminal,
        TriggerMode mode,
        TemplateBuiltInContext? builtInContext,
        Func<string, string?>? ocrTextLookup,
        bool degradeFilesInTerminal,
        out int cursorBacksteps)
    {
        ArgumentNullException.ThrowIfNull(orderedContents);
        ArgumentNullException.ThrowIfNull(templateValues);

        var sanitized = _templateEngine.SanitizeValues(templateValues, targetIsTerminal);
        var effectiveContext = SanitizeBuiltInContext(builtInContext, targetIsTerminal);
        var parts = new List<InsertPart>(orderedContents.Count);
        cursorBacksteps = 0;

        foreach (var content in orderedContents)
        {
            AppendContentPart(
                parts,
                content,
                sanitized,
                effectiveContext,
                mode,
                targetIsTerminal,
                degradeFilesInTerminal,
                ocrTextLookup,
                ref cursorBacksteps);
        }

        return parts;
    }

    private TemplateBuiltInContext? SanitizeBuiltInContext(
        TemplateBuiltInContext? context,
        bool targetIsTerminal)
    {
        if (context is null)
        {
            return null;
        }

        var sanitizedClipboard = context.OriginalClipboardText is null
            ? null
            : _templateEngine.SanitizeValue(context.OriginalClipboardText, targetIsTerminal);
        return context with { OriginalClipboardText = sanitizedClipboard };
    }

    private void AppendContentPart(
        List<InsertPart> parts,
        ContentRecord content,
        IReadOnlyDictionary<string, string> sanitizedValues,
        TemplateBuiltInContext? builtInContext,
        TriggerMode mode,
        bool targetIsTerminal,
        bool degradeFilesInTerminal,
        Func<string, string?>? ocrTextLookup,
        ref int lastCursorBacksteps)
    {
        var renderable = TemplateEngine.GetRenderableText(content);
        if (renderable is not null)
        {
            if (renderable.Length > 0)
            {
                var renderedOutput = _templateEngine.RenderWithOutput(renderable, sanitizedValues, builtInContext);
                int? partBacksteps = renderedOutput.HasCursorMarker ? renderedOutput.CursorBacksteps : null;
                if (renderedOutput.HasCursorMarker)
                {
                    lastCursorBacksteps = renderedOutput.CursorBacksteps;
                }

                if (renderedOutput.RenderedText.Length > 0 || partBacksteps.HasValue)
                {
                    parts.Add(InsertPart.FromText(renderedOutput.RenderedText, partBacksteps));
                }
            }

            return;
        }

        if (content.ContentType == ContentType.File)
        {
            var shouldDegradeToPlainText = mode == TriggerMode.PlainText || (degradeFilesInTerminal && targetIsTerminal);
            if (shouldDegradeToPlainText)
            {
                var degraded = FormatDegradedFileText(content, ocrTextLookup, targetIsTerminal);
                if (degraded.Length > 0)
                {
                    parts.Add(InsertPart.FromText(degraded));
                }
            }
            else
            {
                parts.Add(InsertPart.FromFilePath(content.FilePath?.Trim() ?? string.Empty));
            }
        }
    }
}
