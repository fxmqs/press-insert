using System.Text;
using PressInsert.Core.Contracts;
using PressInsert.Core.Templates;

namespace PressInsert.Core.Parsing;

/// <summary>
/// Upstream-compatible parser for Direct Insert trigger buffers (<c>*-</c>, <c>--</c>, <c>=-</c>)
/// and Rapid ID / Rapid Alias expressions joined by <c>+</c> or <c>,</c>, extended with strict
/// validation (no silent skipping of empty segments or unknown aliases) and live prefix extraction.
/// </summary>
public sealed class RapidExpressionParser : IRapidExpressionParser
{
    private static readonly char[] TokenSeparators = ['+', ','];

    public static TriggerMode ParseTriggerMode(string? prefix) =>
        prefix switch
        {
            "*-" => TriggerMode.Multimodal,
            "=-" => TriggerMode.PlainText,
            _ => TriggerMode.Standard,
        };

    public static string ToTriggerPrefix(TriggerMode mode) =>
        mode switch
        {
            TriggerMode.Multimodal => "*-",
            TriggerMode.PlainText => "=-",
            _ => "--",
        };

    public static bool TryExtractPrefixFromExpression(
        string? rawExpression,
        out TriggerMode mode,
        out string body)
    {
        body = string.Empty;
        mode = TriggerMode.Standard;
        if (string.IsNullOrWhiteSpace(rawExpression))
        {
            return false;
        }

        var trimmed = rawExpression.Trim();
        foreach (var prefix in PressInsertConstants.TriggerPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                mode = ParseTriggerMode(prefix);
                body = trimmed[prefix.Length..];
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Detects an active, in-progress trigger prefix (<c>*-</c>, <c>--</c>, or <c>=-</c>) inside a live
    /// keyboard buffer so UI overlays (such as the caret-anchored autocomplete popup) can render
    /// live suggestions even while the user has typed only <c>--</c> or <c>--fb</c>.
    /// </summary>
    public bool TryExtractActiveTriggerPrefix(string buffer, out TriggerMode prefixMode, out string queryText)
    {
        prefixMode = TriggerMode.Standard;
        queryText = string.Empty;

        if (string.IsNullOrEmpty(buffer))
        {
            return false;
        }

        string? bestPrefix = null;
        var bestIndex = -1;

        foreach (var prefix in PressInsertConstants.TriggerPrefixes)
        {
            var idx = buffer.LastIndexOf(prefix, StringComparison.Ordinal);
            if (idx > bestIndex)
            {
                bestIndex = idx;
                bestPrefix = prefix;
            }
        }

        if (bestIndex < 0 || bestPrefix is null)
        {
            return false;
        }

        var tail = buffer[(bestIndex + bestPrefix.Length)..];
        // Whitespace terminates an inline autocomplete query in external editors.
        if (tail.Any(char.IsWhiteSpace))
        {
            return false;
        }

        prefixMode = ParseTriggerMode(bestPrefix);
        queryText = tail;
        return true;
    }

    public ParsedTriggerExpression? ExtractDirectTrigger(string buffer)
    {
        if (string.IsNullOrEmpty(buffer))
        {
            return null;
        }

        string? bestPrefix = null;
        var bestIndex = -1;

        foreach (var prefix in PressInsertConstants.TriggerPrefixes)
        {
            var idx = buffer.LastIndexOf(prefix, StringComparison.Ordinal);
            if (idx > bestIndex)
            {
                bestIndex = idx;
                bestPrefix = prefix;
            }
        }

        if (bestIndex < 0 || bestPrefix is null)
        {
            return null;
        }

        var token = buffer[bestIndex..];
        if (token.Length <= bestPrefix.Length)
        {
            return null;
        }

        var expression = token[bestPrefix.Length..];
        var parsedTokens = ParseExpression(expression);
        if (parsedTokens is null || parsedTokens.Count == 0)
        {
            return null;
        }

        var charCount = CountUnicodeScalars(token);
        return new ParsedTriggerExpression(bestPrefix, parsedTokens, charCount);
    }

    public IReadOnlyList<RapidToken>? ParseExpression(string expression)
    {
        if (string.IsNullOrEmpty(expression))
        {
            return null;
        }

        var segments = expression.Split(TokenSeparators);
        var tokens = new List<RapidToken>(segments.Length);

        foreach (var rawSegment in segments)
        {
            var trimmed = rawSegment.Trim();
            if (trimmed.Length == 0)
            {
                return null;
            }

            if (IsAllAsciiDigits(trimmed))
            {
                if (!long.TryParse(trimmed, out var id) || id <= 0 || id > PressInsertConstants.MaxRapidId)
                {
                    return null;
                }

                tokens.Add(RapidToken.FromId(id));
                continue;
            }

            if (!IsValidRapidAliasSegment(trimmed))
            {
                return null;
            }

            tokens.Add(RapidToken.FromAlias(trimmed));
        }

        return tokens;
    }

    /// <summary>
    /// Strictly validates a chord/direct expression (with or without leading <c>*-</c>/<c>--</c>/<c>=-</c> prefix)
    /// against <paramref name="contents"/>. Never silently skips empty segments (<c>--a++b</c>, <c>--+a</c>,
    /// <c>--a+</c>), invalid tokens, or unknown aliases/IDs, while preserving duplicate order (<c>--a+a</c>).
    /// </summary>
    public OrderedInsertPlanValidation ValidateExpression(
        string expression,
        IReadOnlyList<ContentRecord> contents,
        TriggerMode defaultMode = TriggerMode.Standard)
    {
        ArgumentNullException.ThrowIfNull(contents);

        var syntaxErrors = new List<string>();
        var unknownAliases = new List<string>();
        var tokens = new List<RapidToken>();
        var resolvedContents = new List<ContentRecord>();

        var mode = defaultMode;
        var raw = (expression ?? string.Empty).Trim();
        var body = raw;
        if (TryExtractPrefixFromExpression(raw, out var parsedMode, out var parsedBody))
        {
            mode = parsedMode;
            body = parsedBody;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            syntaxErrors.Add("Expression is missing asset alias or ID.");
            return new OrderedInsertPlanValidation(false, mode, tokens, resolvedContents, syntaxErrors, unknownAliases);
        }

        var trimmedBody = body.Trim();
        var hasTrailingSeparator = trimmedBody.Length > 0 && TokenSeparators.Contains(trimmedBody[^1]);
        var rawSegments = trimmedBody.Split(TokenSeparators);

        for (var i = 0; i < rawSegments.Length; i++)
        {
            var segment = rawSegments[i].Trim();
            if (segment.Length == 0)
            {
                if (i == rawSegments.Length - 1 && hasTrailingSeparator)
                {
                    syntaxErrors.Add("Trailing '+' or ',' connector is missing an alias or ID.");
                }
                else
                {
                    syntaxErrors.Add($"Empty segment at position {i + 1} (leading or consecutive '+'/' ,').");
                }

                continue;
            }

            RapidToken? parsedToken = null;
            if (IsAllAsciiDigits(segment))
            {
                if (!long.TryParse(segment, out var id) || id <= 0 || id > PressInsertConstants.MaxRapidId)
                {
                    syntaxErrors.Add($"Invalid Rapid ID '{segment}'.");
                    continue;
                }

                parsedToken = RapidToken.FromId(id);
            }
            else if (IsValidRapidAliasSegment(segment))
            {
                parsedToken = RapidToken.FromAlias(segment);
            }
            else
            {
                syntaxErrors.Add($"Invalid token syntax '{segment}'.");
                continue;
            }

            tokens.Add(parsedToken);

            var matched = TemplateEngine.FindContentMatchingToken(contents, parsedToken);
            if (matched is null)
            {
                unknownAliases.Add(segment);
            }
            else
            {
                // Preserve duplicates in exact expression order (e.g. --a+a).
                resolvedContents.Add(matched);
            }
        }

        var isValid = syntaxErrors.Count == 0 && unknownAliases.Count == 0 && resolvedContents.Count > 0;
        return new OrderedInsertPlanValidation(
            isValid,
            mode,
            tokens,
            resolvedContents,
            syntaxErrors,
            unknownAliases);
    }

    public bool IsValidRapidAlias(string? alias, out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            errorMessage = null;
            return true;
        }

        var trimmed = alias.Trim();
        foreach (var ch in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_'))
            {
                errorMessage = "Rapid Alias can only contain English letters, digits, hyphens, and underscores";
                return false;
            }
        }

        if (!trimmed.Any(char.IsAsciiLetter))
        {
            errorMessage = "Rapid Alias must contain at least one English letter";
            return false;
        }

        if (CountUnicodeScalars(trimmed) > PressInsertConstants.MaxRapidAliasLength)
        {
            errorMessage = $"Rapid Alias too long. Maximum length is {PressInsertConstants.MaxRapidAliasLength} characters";
            return false;
        }

        errorMessage = null;
        return true;
    }

    public string AppendBufferCharWithLimit(
        string buffer,
        char ch,
        int maxUtf8Bytes = PressInsertConstants.MaxTriggerBufferBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxUtf8Bytes);

        var combined = (buffer ?? string.Empty) + ch;
        if (Encoding.UTF8.GetByteCount(combined) <= maxUtf8Bytes)
        {
            return combined;
        }

        // Front-evict whole Unicode scalar values until UTF-8 byte length fits.
        var startIndex = 0;
        var currentBytes = Encoding.UTF8.GetByteCount(combined);
        while (startIndex < combined.Length && currentBytes > maxUtf8Bytes)
        {
            var step = char.IsHighSurrogate(combined[startIndex]) &&
                       startIndex + 1 < combined.Length &&
                       char.IsLowSurrogate(combined[startIndex + 1])
                ? 2
                : 1;

            currentBytes -= Encoding.UTF8.GetByteCount(combined.AsSpan(startIndex, step));
            startIndex += step;
        }

        return startIndex >= combined.Length ? string.Empty : combined[startIndex..];
    }

    private static bool IsAllAsciiDigits(string text)
    {
        foreach (var ch in text)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }

        return text.Length > 0;
    }

    private static bool IsValidRapidAliasSegment(string segment)
    {
        if (segment.Length > PressInsertConstants.MaxRapidAliasLength)
        {
            return false;
        }

        var hasLetter = false;
        foreach (var ch in segment)
        {
            if (char.IsAsciiLetter(ch))
            {
                hasLetter = true;
            }
            else if (!(char.IsAsciiDigit(ch) || ch == '-' || ch == '_'))
            {
                return false;
            }
        }

        return hasLetter;
    }

    private static int CountUnicodeScalars(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }
}
