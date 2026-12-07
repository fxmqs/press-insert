using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PressInsert.Core.Contracts;

namespace PressInsert.Core.Templates;

/// <summary>
/// Single-pass template engine supporting user variables (<c>{{name}}</c>, <c>{{tone=default}}</c>,
/// <c>{{lang=A|B}}</c>), zero-popup built-ins (<c>{{date}}</c>, <c>{{time}}</c>, <c>{{datetime}}</c>,
/// <c>{{uuid}}</c>, <c>{{clipboard}}</c>), and exact post-paste cursor placement (<c>{{cursor}}</c>).
/// Uses a single-pass regex <see cref="MatchEvaluator"/> after splitting on <c>{{cursor}}</c> so
/// replacement values containing <c>$&amp;</c>, <c>$$</c>, or nested <c>{{...}}</c> are never
/// misinterpreted or re-expanded.
/// </summary>
public sealed partial class TemplateEngine : ITemplateEngine
{
    private static readonly HashSet<string> BuiltInNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "date",
        "time",
        "datetime",
        "uuid",
        "clipboard",
        "cursor",
    };

    private readonly Lock _memorySync = new();
    private readonly Dictionary<string, string> _sessionValues = new(StringComparer.Ordinal);

    public IReadOnlyList<string> ExtractVariables(string text) =>
        ExtractVariableSpecs(text).Select(spec => spec.Name).ToList();

    public IReadOnlyList<TemplateVariableSpec> ExtractVariableSpecs(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var specs = new List<TemplateVariableSpec>();
        var indexByName = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (Match match in TokenRegex().Matches(text))
        {
            var rawInner = match.Groups[1].Value;
            if (!TryParseToken(rawInner, out var token) || token.Kind != ParsedTokenKind.UserVariable)
            {
                continue;
            }

            if (indexByName.TryGetValue(token.Name, out var existingIdx))
            {
                var existing = specs[existingIdx];
                if (existing.DefaultValue is null && token.DefaultValue is not null)
                {
                    specs[existingIdx] = existing with
                    {
                        DefaultValue = token.DefaultValue,
                        Choices = existing.Choices.Count > 0 ? existing.Choices : token.Choices,
                    };
                }
                else if (existing.Choices.Count == 0 && token.Choices.Count > 0)
                {
                    specs[existingIdx] = existing with
                    {
                        DefaultValue = existing.DefaultValue ?? token.DefaultValue,
                        Choices = token.Choices,
                    };
                }
            }
            else
            {
                indexByName[token.Name] = specs.Count;
                specs.Add(new TemplateVariableSpec(token.Name, token.DefaultValue, token.Choices));
            }
        }

        return specs;
    }

    public IReadOnlyList<string> CollectVariables(
        IReadOnlyList<RapidToken> tokens,
        IReadOnlyList<ContentRecord> contents) =>
        CollectVariableSpecs(tokens, contents).Select(spec => spec.Name).ToList();

    public IReadOnlyList<TemplateVariableSpec> CollectVariableSpecs(
        IReadOnlyList<RapidToken> tokens,
        IReadOnlyList<ContentRecord> contents)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(contents);

        var specs = new List<TemplateVariableSpec>();
        var indexByName = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var token in tokens)
        {
            var content = FindContentMatchingToken(contents, token);
            if (content is null)
            {
                continue;
            }

            var text = GetRenderableText(content);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            foreach (var spec in ExtractVariableSpecs(text))
            {
                if (indexByName.TryGetValue(spec.Name, out var existingIdx))
                {
                    var existing = specs[existingIdx];
                    if (existing.DefaultValue is null && spec.DefaultValue is not null)
                    {
                        specs[existingIdx] = existing with
                        {
                            DefaultValue = spec.DefaultValue,
                            Choices = existing.Choices.Count > 0 ? existing.Choices : spec.Choices,
                        };
                    }
                    else if (existing.Choices.Count == 0 && spec.Choices.Count > 0)
                    {
                        specs[existingIdx] = existing with
                        {
                            DefaultValue = existing.DefaultValue ?? spec.DefaultValue,
                            Choices = spec.Choices,
                        };
                    }
                }
                else
                {
                    indexByName[spec.Name] = specs.Count;
                    specs.Add(spec);
                }
            }
        }

        return specs;
    }

    public IReadOnlyList<TemplateVariableSpec> CollectVariableSpecsFromContents(
        IReadOnlyList<ContentRecord> orderedContents)
    {
        ArgumentNullException.ThrowIfNull(orderedContents);

        var specs = new List<TemplateVariableSpec>();
        var indexByName = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var content in orderedContents)
        {
            var text = GetRenderableText(content);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            foreach (var spec in ExtractVariableSpecs(text))
            {
                if (!indexByName.TryGetValue(spec.Name, out var existingIdx))
                {
                    indexByName[spec.Name] = specs.Count;
                    specs.Add(spec);
                }
                else
                {
                    var existing = specs[existingIdx];
                    if ((existing.DefaultValue is null && spec.DefaultValue is not null) ||
                        (existing.Choices.Count == 0 && spec.Choices.Count > 0))
                    {
                        specs[existingIdx] = existing with
                        {
                            DefaultValue = existing.DefaultValue ?? spec.DefaultValue,
                            Choices = existing.Choices.Count > 0 ? existing.Choices : spec.Choices,
                        };
                    }
                }
            }
        }

        return specs;
    }

    public string SanitizeValue(string value, bool targetIsTerminal)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return targetIsTerminal
            ? value.Replace("\n", " ", StringComparison.Ordinal)
                   .Replace("\r", string.Empty, StringComparison.Ordinal)
                   .Replace("\t", " ", StringComparison.Ordinal)
            : value.Replace("\r", string.Empty, StringComparison.Ordinal);
    }

    public IReadOnlyDictionary<string, string> SanitizeValues(
        IReadOnlyDictionary<string, string> values,
        bool targetIsTerminal)
    {
        ArgumentNullException.ThrowIfNull(values);

        var sanitized = new Dictionary<string, string>(values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            sanitized[key] = SanitizeValue(value, targetIsTerminal);
        }

        return sanitized;
    }

    public string RenderText(string text, IReadOnlyDictionary<string, string> values) =>
        RenderWithOutput(text, values, context: null).RenderedText;

    public bool TryRenderText(
        string text,
        IReadOnlyDictionary<string, string> values,
        out string rendered,
        out IReadOnlyList<string> missingVariables)
    {
        if (TryRenderWithOutput(text, values, context: null, out var output, out missingVariables))
        {
            rendered = output.RenderedText;
            return true;
        }

        rendered = string.Empty;
        return false;
    }

    public TemplateRenderOutput RenderWithOutput(
        string text,
        IReadOnlyDictionary<string, string> values,
        TemplateBuiltInContext? context = null)
    {
        if (TryRenderWithOutput(text, values, context, out var output, out var missing))
        {
            return output;
        }

        throw new MissingTemplateVariablesException(missing);
    }

    public bool TryRenderWithOutput(
        string text,
        IReadOnlyDictionary<string, string> values,
        TemplateBuiltInContext? context,
        out TemplateRenderOutput output,
        out IReadOnlyList<string> missingVariables)
    {
        ArgumentNullException.ThrowIfNull(values);

        if (string.IsNullOrEmpty(text))
        {
            output = new TemplateRenderOutput(text ?? string.Empty, 0);
            missingVariables = [];
            return true;
        }

        var now = context?.Now ?? DateTimeOffset.Now;
        var clipboardText = context?.OriginalClipboardText ?? string.Empty;
        var missing = new List<string>();
        var missingSeen = new HashSet<string>(StringComparer.Ordinal);

        // Pre-resolve defaults across the full template so a plain {{tone}} followed later by {{tone=默认}}
        // still honors the default cleanly if not explicitly provided.
        var defaultByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var spec in ExtractVariableSpecs(text))
        {
            if (spec.DefaultValue is not null)
            {
                defaultByName[spec.Name] = spec.DefaultValue;
            }
        }

        // Split the raw template at the first {{cursor}} BEFORE variable substitution so
        // values containing literal "{{cursor}}", "$&", or "$$" can never move the caret or re-expand.
        var cursorMatch = FindFirstCursorMarker(text);
        if (cursorMatch is null)
        {
            var rendered = SubstituteSegmentSinglePass(text, values, defaultByName, clipboardText, now, missing, missingSeen);
            if (missing.Count > 0)
            {
                output = new TemplateRenderOutput(string.Empty, 0);
                missingVariables = missing;
                return false;
            }

            output = new TemplateRenderOutput(rendered, 0) { HasCursorMarker = false };
            missingVariables = [];
            return true;
        }

        var leftRaw = text[..cursorMatch.Index];
        var rightRaw = text[(cursorMatch.Index + cursorMatch.Length)..];

        var leftRendered = SubstituteSegmentSinglePass(leftRaw, values, defaultByName, clipboardText, now, missing, missingSeen);
        var rightRendered = SubstituteSegmentSinglePass(rightRaw, values, defaultByName, clipboardText, now, missing, missingSeen);

        if (missing.Count > 0)
        {
            output = new TemplateRenderOutput(string.Empty, 0);
            missingVariables = missing;
            return false;
        }

        var backsteps = CountCursorSteps(rightRendered);
        output = new TemplateRenderOutput(leftRendered + rightRendered, backsteps) { HasCursorMarker = true };
        missingVariables = [];
        return true;
    }

    public void RememberValues(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        lock (_memorySync)
        {
            foreach (var (key, value) in values)
            {
                if (IsValidVariableName(key) && !IsBuiltInName(key))
                {
                    _sessionValues[key] = value;
                }
            }
        }
    }

    public IReadOnlyDictionary<string, string> GetRememberedValues(IReadOnlyList<string> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        lock (_memorySync)
        {
            var result = new Dictionary<string, string>(variables.Count, StringComparer.Ordinal);
            foreach (var variable in variables)
            {
                result[variable] = _sessionValues.TryGetValue(variable, out var remembered)
                    ? remembered
                    : string.Empty;
            }

            return result;
        }
    }

    public IReadOnlyDictionary<string, string> GetPrefilledValues(IReadOnlyList<TemplateVariableSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        lock (_memorySync)
        {
            var result = new Dictionary<string, string>(specs.Count, StringComparer.Ordinal);
            foreach (var spec in specs)
            {
                if (_sessionValues.TryGetValue(spec.Name, out var remembered) && remembered.Length > 0)
                {
                    result[spec.Name] = remembered;
                }
                else
                {
                    result[spec.Name] = spec.DefaultValue ?? string.Empty;
                }
            }

            return result;
        }
    }

    public void ClearRememberedValues()
    {
        lock (_memorySync)
        {
            _sessionValues.Clear();
        }
    }

    public static bool IsBuiltInName(string name) =>
        !string.IsNullOrEmpty(name) && BuiltInNames.Contains(name);

    public static int CountCursorSteps(string? trailingText)
    {
        if (string.IsNullOrEmpty(trailingText))
        {
            return 0;
        }

        // Normalize CRLF to LF so a Windows newline counts as a single VK_LEFT keypress.
        var normalized = trailingText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var enumerator = StringInfo.GetTextElementEnumerator(normalized);
        var count = 0;
        while (enumerator.MoveNext())
        {
            count++;
        }

        return count;
    }

    internal static string? GetRenderableText(ContentRecord content) =>
        content.ContentType switch
        {
            ContentType.Text => content.TextValue,
            ContentType.Url => content.UrlValue,
            ContentType.File => null,
            _ => null,
        };

    internal static ContentRecord? FindContentMatchingToken(
        IReadOnlyList<ContentRecord> contents,
        RapidToken token)
    {
        foreach (var content in contents)
        {
            if (ContentMatchesToken(content, token))
            {
                return content;
            }
        }

        return null;
    }

    internal static bool ContentMatchesToken(ContentRecord content, RapidToken token) =>
        token.Kind switch
        {
            RapidTokenKind.Id => content.RapidId == token.Id,
            RapidTokenKind.Alias => !string.IsNullOrEmpty(content.RapidAlias) &&
                                    string.Equals(content.RapidAlias, token.Alias, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

    public static bool IsValidVariableName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > PressInsertConstants.MaxTemplateVariableNameLength)
        {
            return false;
        }

        if (!char.IsAsciiLetter(name[0]))
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            var ch = name[i];
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static string SubstituteSegmentSinglePass(
        string segment,
        IReadOnlyDictionary<string, string> values,
        IReadOnlyDictionary<string, string> defaultByName,
        string clipboardText,
        DateTimeOffset now,
        List<string> missing,
        HashSet<string> missingSeen)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return string.Empty;
        }

        // Regex.Replace with MatchEvaluator executes strictly single-pass and treats the
        // returned string as literal text (never interpreting $&, $$, $1, or re-scanning {{...}}).
        return TokenRegex().Replace(segment, match =>
        {
            var rawInner = match.Groups[1].Value;
            if (!TryParseToken(rawInner, out var token))
            {
                return match.Value;
            }

            switch (token.Kind)
            {
                case ParsedTokenKind.Cursor:
                    // Any extra {{cursor}} markers after the first evaluate to empty string.
                    return string.Empty;

                case ParsedTokenKind.BuiltIn:
                    return ResolveBuiltIn(token, values, clipboardText, now);

                case ParsedTokenKind.UserVariable:
                    if (values.TryGetValue(token.Name, out var explicitValue))
                    {
                        // Preserve leading/trailing whitespace intentionally entered by the user.
                        return explicitValue;
                    }

                    if (token.DefaultValue is not null)
                    {
                        return token.DefaultValue;
                    }

                    if (defaultByName.TryGetValue(token.Name, out var fallbackDefault))
                    {
                        return fallbackDefault;
                    }

                    if (missingSeen.Add(token.Name))
                    {
                        missing.Add(token.Name);
                    }

                    return string.Empty;

                default:
                    return match.Value;
            }
        });
    }

    private static Match? FindFirstCursorMarker(string text)
    {
        foreach (Match match in TokenRegex().Matches(text))
        {
            var rawInner = match.Groups[1].Value;
            if (TryParseToken(rawInner, out var token) && token.Kind == ParsedTokenKind.Cursor)
            {
                return match;
            }
        }

        return null;
    }

    private static string ResolveBuiltIn(
        ParsedToken token,
        IReadOnlyDictionary<string, string> values,
        string clipboardText,
        DateTimeOffset now)
    {
        var lower = token.Name.ToLowerInvariant();
        return lower switch
        {
            "date" => FormatDateTimeSafe(now, token.FormatSpec, "yyyy-MM-dd"),
            "time" => FormatDateTimeSafe(now, token.FormatSpec, "HH:mm:ss"),
            "datetime" => FormatDateTimeSafe(now, token.FormatSpec, "yyyy-MM-dd HH:mm:ss"),
            "uuid" => Guid.NewGuid().ToString("D"),
            "clipboard" => values.TryGetValue("clipboard", out var overrideClip)
                ? overrideClip
                : clipboardText,
            _ => string.Empty,
        };
    }

    private static string FormatDateTimeSafe(DateTimeOffset now, string? customFormat, string defaultFormat)
    {
        if (string.IsNullOrWhiteSpace(customFormat))
        {
            return now.ToString(defaultFormat, CultureInfo.InvariantCulture);
        }

        try
        {
            return now.ToString(customFormat.Trim(), CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            return now.ToString(defaultFormat, CultureInfo.InvariantCulture);
        }
    }

    private static bool TryParseToken(string rawInner, out ParsedToken token)
    {
        token = default;
        var trimmed = rawInner.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        // Check built-in with optional format specifier: {{date:yyyy/MM/dd}} / {{time:HH:mm}} / {{datetime:...}}
        // Only treat ':' as a built-in format separator when it precedes any '=' (so defaults/choices like
        // {{url=https://example.com}} or {{slot=09:00|14:00}} fall through to user variable parsing).
        var eqIdx = trimmed.IndexOf('=');
        var colonIdx = trimmed.IndexOf(':');
        if (colonIdx > 0 && (eqIdx < 0 || colonIdx < eqIdx))
        {
            var head = trimmed[..colonIdx].Trim();
            if (head.Equals("date", StringComparison.OrdinalIgnoreCase) ||
                head.Equals("time", StringComparison.OrdinalIgnoreCase) ||
                head.Equals("datetime", StringComparison.OrdinalIgnoreCase))
            {
                var formatSpec = trimmed[(colonIdx + 1)..].Trim();
                token = new ParsedToken(ParsedTokenKind.BuiltIn, head.ToLowerInvariant(), null, [], formatSpec);
                return true;
            }

            return false;
        }

        // Check user variable with default/choices: {{var=default}} or {{var=A|B}}
        if (eqIdx > 0)
        {
            var varName = trimmed[..eqIdx].Trim();
            if (!IsValidVariableName(varName) || IsBuiltInName(varName))
            {
                return false;
            }

            var rhs = trimmed[(eqIdx + 1)..];
            if (rhs.Contains('|'))
            {
                var choices = rhs
                    .Split('|')
                    .Select(s => s.Trim())
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                var defaultValue = choices.Count > 0 ? choices[0] : string.Empty;
                token = new ParsedToken(ParsedTokenKind.UserVariable, varName, defaultValue, choices, null);
                return true;
            }

            token = new ParsedToken(ParsedTokenKind.UserVariable, varName, rhs.Trim(), [], null);
            return true;
        }

        if (!IsValidVariableName(trimmed))
        {
            return false;
        }

        if (trimmed.Equals("cursor", StringComparison.OrdinalIgnoreCase))
        {
            token = new ParsedToken(ParsedTokenKind.Cursor, "cursor", null, [], null);
            return true;
        }

        if (IsBuiltInName(trimmed))
        {
            token = new ParsedToken(ParsedTokenKind.BuiltIn, trimmed.ToLowerInvariant(), null, [], null);
            return true;
        }

        token = new ParsedToken(ParsedTokenKind.UserVariable, trimmed, null, [], null);
        return true;
    }

    [GeneratedRegex(@"\{\{([^{}]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    private enum ParsedTokenKind
    {
        UserVariable,
        BuiltIn,
        Cursor,
    }

    private readonly record struct ParsedToken(
        ParsedTokenKind Kind,
        string Name,
        string? DefaultValue,
        IReadOnlyList<string> Choices,
        string? FormatSpec);
}
