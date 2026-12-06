using System.Collections.ObjectModel;
using System.Windows.Threading;
using PressInsert.App.Infrastructure;
using PressInsert.App.Localization;
using PressInsert.Core.Contracts;

namespace PressInsert.App.ViewModels;

public sealed record QuickInsertChip(RapidToken Token, ContentRecord? ResolvedContent)
{
    public string DisplayText => Token.DisplayText;
    public bool IsFound => ResolvedContent is not null;
}

/// <summary>
/// Manages the centered dark translucent Quick Insert (<c>InputIndicator</c>) overlay inside MainWindow.
/// Supports typing <c>[a-zA-Z0-9_-]</c>, combining tokens with <c>+</c> or <c>,</c>, Backspace undo,
/// live merged preview text/file summary, and 1000ms debounced "not found" advisory feedback.
/// </summary>
public sealed class QuickInsertViewModel : ObservableObject, IDisposable
{
    private readonly IPressInsertDatabase _database;
    private readonly IRapidExpressionParser _parser;
    private readonly IInsertSequencePlanner _planner;
    private readonly LocalizationService _loc;
    private readonly DispatcherTimer _notFoundDebounceTimer;

    private bool _isOpen;
    private string _currentBuffer = string.Empty;
    private string _previewText = string.Empty;
    private string? _advisoryError;
    private bool _hasError;
    private string _separator = " ";
    private string _sentenceEnd = string.Empty;

    public QuickInsertViewModel(
        IPressInsertDatabase database,
        IRapidExpressionParser parser,
        IInsertSequencePlanner planner,
        LocalizationService loc)
    {
        _database = database;
        _parser = parser;
        _planner = planner;
        _loc = loc;

        _notFoundDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(PressInsertConstants.QuickInsertNotFoundDebounceMs),
        };
        _notFoundDebounceTimer.Tick += OnNotFoundDebounceTick;
    }

    public ObservableCollection<QuickInsertChip> ConfirmedTokens { get; } = [];

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    public string CurrentBuffer
    {
        get => _currentBuffer;
        private set
        {
            if (SetProperty(ref _currentBuffer, value))
            {
                OnPropertyChanged(nameof(HasCurrentBuffer));
                OnPropertyChanged(nameof(ExpressionDisplay));
            }
        }
    }

    public bool HasCurrentBuffer => !string.IsNullOrEmpty(CurrentBuffer);

    public string ExpressionDisplay
    {
        get
        {
            var parts = ConfirmedTokens.Select(t => t.DisplayText).ToList();
            if (!string.IsNullOrEmpty(CurrentBuffer))
            {
                parts.Add(CurrentBuffer);
                return string.Join(" + ", parts);
            }
            return parts.Count > 0 ? string.Join(" + ", parts) + " +" : string.Empty;
        }
    }

    public string PreviewText
    {
        get => _previewText;
        private set => SetProperty(ref _previewText, value);
    }

    public string? AdvisoryError
    {
        get => _advisoryError;
        private set
        {
            if (SetProperty(ref _advisoryError, value))
            {
                HasError = !string.IsNullOrEmpty(value);
            }
        }
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public void UpdateFormatting(bool autoAppendSeparator, string separator, string sentenceEnd)
    {
        _separator = autoAppendSeparator ? separator : string.Empty;
        _sentenceEnd = autoAppendSeparator ? sentenceEnd : string.Empty;
        if (IsOpen)
        {
            RefreshPreview();
        }
    }

    public static bool IsTokenChar(char ch) =>
        (ch >= 'a' && ch <= 'z') ||
        (ch >= 'A' && ch <= 'Z') ||
        (ch >= '0' && ch <= '9') ||
        ch == '_' ||
        ch == '-';

    public void OpenEmpty()
    {
        IsOpen = true;
        AdvisoryError = null;
        RefreshPreview();
    }

    public void AppendChar(char ch)
    {
        if (!IsTokenChar(ch)) return;
        if (CurrentBuffer.Length >= PressInsertConstants.MaxQuickInsertTokenLength) return;

        IsOpen = true;
        AdvisoryError = null;
        CurrentBuffer += ch;
        RefreshPreview();
        RestartNotFoundTimer();
    }

    public bool ConfirmCurrentTokenSeparator()
    {
        if (!IsOpen) return false;
        if (string.IsNullOrWhiteSpace(CurrentBuffer)) return true;

        var parsed = _parser.ParseExpression(CurrentBuffer);
        if (parsed is null || parsed.Count != 1)
        {
            AdvisoryError = _loc.Format("Str.QuickInsert.NotFound", CurrentBuffer);
            return false;
        }

        var token = parsed[0];
        var resolved = _database.GetContentsByTokens([token]).FirstOrDefault();
        if (resolved is null)
        {
            AdvisoryError = _loc.Format("Str.QuickInsert.NotFound", CurrentBuffer);
            return false;
        }

        ConfirmedTokens.Add(new QuickInsertChip(token, resolved));
        CurrentBuffer = string.Empty;
        AdvisoryError = null;
        _notFoundDebounceTimer.Stop();
        OnPropertyChanged(nameof(ExpressionDisplay));
        RefreshPreview();
        return true;
    }

    public void Backspace()
    {
        if (!IsOpen) return;

        AdvisoryError = null;
        _notFoundDebounceTimer.Stop();

        if (CurrentBuffer.Length > 0)
        {
            CurrentBuffer = CurrentBuffer[..^1];
            if (CurrentBuffer.Length == 0 && ConfirmedTokens.Count == 0)
            {
                Reset();
                return;
            }
            RefreshPreview();
            if (CurrentBuffer.Length > 0)
            {
                RestartNotFoundTimer();
            }
            return;
        }

        if (ConfirmedTokens.Count > 0)
        {
            var last = ConfirmedTokens[^1];
            ConfirmedTokens.RemoveAt(ConfirmedTokens.Count - 1);
            CurrentBuffer = last.DisplayText;
            OnPropertyChanged(nameof(ExpressionDisplay));
            RefreshPreview();
            RestartNotFoundTimer();
            return;
        }

        Reset();
    }

    /// <summary>
    /// Validates all confirmed tokens plus any active buffer token (including duplicate tokens
    /// such as <c>intro_a+intro_a</c>) and returns the ordered 1-to-1 <see cref="ContentRecord"/> list.
    /// </summary>
    public (IReadOnlyList<RapidToken> Tokens, IReadOnlyList<ContentRecord> Contents)? TryResolveForInsert()
    {
        if (!IsOpen) return null;

        var tokens = ConfirmedTokens.Select(c => c.Token).ToList();
        if (!string.IsNullOrWhiteSpace(CurrentBuffer))
        {
            var parsed = _parser.ParseExpression(CurrentBuffer);
            if (parsed is null || parsed.Count == 0)
            {
                AdvisoryError = _loc.Format("Str.QuickInsert.NotFound", CurrentBuffer);
                return null;
            }
            tokens.AddRange(parsed);
        }

        if (tokens.Count == 0) return null;

        var dbMatches = _database.GetContentsByTokens(tokens);
        var orderedContents = new List<ContentRecord>(tokens.Count);
        foreach (var token in tokens)
        {
            var matched = FindMatchingContent(dbMatches, token);
            if (matched is null)
            {
                AdvisoryError = _loc.Format("Str.QuickInsert.NotFound", token.DisplayText);
                return null;
            }
            orderedContents.Add(matched);
        }

        return (tokens, orderedContents);
    }

    private static ContentRecord? FindMatchingContent(IReadOnlyList<ContentRecord> candidates, RapidToken token)
    {
        if (token.Kind == RapidTokenKind.Id && token.Id.HasValue)
        {
            return candidates.FirstOrDefault(c => c.RapidId == token.Id.Value);
        }

        if (token.Kind == RapidTokenKind.Alias && !string.IsNullOrWhiteSpace(token.Alias))
        {
            return candidates.FirstOrDefault(c =>
                !string.IsNullOrWhiteSpace(c.RapidAlias) &&
                string.Equals(c.RapidAlias, token.Alias, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    public void Reset()
    {
        _notFoundDebounceTimer.Stop();
        ConfirmedTokens.Clear();
        CurrentBuffer = string.Empty;
        PreviewText = string.Empty;
        AdvisoryError = null;
        IsOpen = false;
        OnPropertyChanged(nameof(ExpressionDisplay));
    }

    private void RestartNotFoundTimer()
    {
        _notFoundDebounceTimer.Stop();
        if (!string.IsNullOrWhiteSpace(CurrentBuffer))
        {
            _notFoundDebounceTimer.Start();
        }
    }

    private void OnNotFoundDebounceTick(object? sender, EventArgs e)
    {
        _notFoundDebounceTimer.Stop();
        if (!IsOpen || string.IsNullOrWhiteSpace(CurrentBuffer)) return;

        var parsed = _parser.ParseExpression(CurrentBuffer);
        if (parsed is null || parsed.Count == 0)
        {
            AdvisoryError = _loc.Format("Str.QuickInsert.NotFound", CurrentBuffer);
            return;
        }

        var found = _database.GetContentsByTokens(parsed);
        foreach (var token in parsed)
        {
            if (FindMatchingContent(found, token) is null)
            {
                AdvisoryError = _loc.Format("Str.QuickInsert.NotFound", token.DisplayText);
                return;
            }
        }
    }

    private void RefreshPreview()
    {
        var contents = ConfirmedTokens
            .Where(c => c.ResolvedContent is not null)
            .Select(c => c.ResolvedContent!)
            .ToList();

        if (!string.IsNullOrWhiteSpace(CurrentBuffer))
        {
            var parsed = _parser.ParseExpression(CurrentBuffer);
            if (parsed is { Count: > 0 })
            {
                var found = _database.GetContentsByTokens(parsed);
                foreach (var token in parsed)
                {
                    var match = FindMatchingContent(found, token);
                    if (match is not null)
                    {
                        contents.Add(match);
                    }
                }
            }
        }

        if (contents.Count == 0)
        {
            PreviewText = _loc.Get("Str.QuickInsert.PreviewEmpty");
            return;
        }

        var parts = new List<InsertPart>(contents.Count);
        var fileCount = 0;
        foreach (var item in contents)
        {
            if (item.ContentType == ContentType.File)
            {
                fileCount++;
                parts.Add(InsertPart.FromFilePath(item.FilePath ?? string.Empty));
            }
            else
            {
                var raw = item.ContentType == ContentType.Url
                    ? (item.UrlValue ?? string.Empty)
                    : (item.TextValue ?? string.Empty);
                parts.Add(InsertPart.FromText(raw));
            }
        }

        var plan = _planner.PlanSequence(parts, _separator, _sentenceEnd, _ => true);
        var textSegments = plan.Steps
            .Where(s => !s.Part.IsFile)
            .Select(s => s.Part.Value)
            .ToList();

        var mergedText = string.Join(" · ", textSegments).Replace("\r\n", " ").Replace('\n', ' ');
        if (mergedText.Length > 240)
        {
            mergedText = mergedText[..240] + "…";
        }

        var fileSummary = fileCount == 1
            ? _loc.Get("Str.QuickInsert.FileSingle")
            : _loc.Format("Str.QuickInsert.FilesSummary", fileCount);

        if (fileCount > 0 && !string.IsNullOrEmpty(mergedText))
        {
            PreviewText = $"{mergedText}  +  {fileSummary}";
        }
        else if (fileCount > 0)
        {
            PreviewText = fileSummary;
        }
        else
        {
            PreviewText = mergedText;
        }
    }

    public void Dispose()
    {
        _notFoundDebounceTimer.Stop();
        _notFoundDebounceTimer.Tick -= OnNotFoundDebounceTick;
    }
}
