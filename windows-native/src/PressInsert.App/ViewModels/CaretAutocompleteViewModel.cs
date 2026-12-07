using System.Collections.ObjectModel;
using PressInsert.App.Infrastructure;
using PressInsert.App.Localization;
using PressInsert.Core.Contracts;

namespace PressInsert.App.ViewModels;

/// <summary>
/// ViewModel for the pure-native non-activating <c>CaretAutocompleteWindow</c>.
/// Tracks the live direct-insert trigger buffer (<c>--</c>, <c>*-</c>, <c>=-</c>), shows up to 5 candidates
/// matched by alias / content / Pinyin initials / OCR text, and strictly distinguishes auto-suggestion from
/// explicit user confirmation to eliminate accidental misfires.
/// </summary>
public sealed class CaretAutocompleteViewModel : ObservableObject
{
    public const int MaxCandidates = 5;

    private readonly LocalizationService _loc;
    private string _rawExpression = string.Empty;
    private string _modePrefix = "--";
    private string _modeLabel = string.Empty;
    private string _errorMessage = string.Empty;
    private int _activeIndex;
    private bool _isUserConfirmed;
    private bool _isOpen;

    public CaretAutocompleteViewModel(LocalizationService loc)
    {
        _loc = loc;
        _modeLabel = _loc.Get("Str.Chord.ModeStandard");
    }

    public ObservableCollection<CaretCandidateViewModel> Candidates { get; } = [];

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    public string RawExpression
    {
        get => _rawExpression;
        private set => SetProperty(ref _rawExpression, value);
    }

    public string ModePrefix
    {
        get => _modePrefix;
        private set => SetProperty(ref _modePrefix, value);
    }

    public string ModeLabel
    {
        get => _modeLabel;
        private set => SetProperty(ref _modeLabel, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public int ActiveIndex
    {
        get => _activeIndex;
        private set => SetProperty(ref _activeIndex, value);
    }

    public bool IsUserConfirmed
    {
        get => _isUserConfirmed;
        private set => SetProperty(ref _isUserConfirmed, value);
    }

    public string CountDisplay => _loc.Format("Str.Caret.Count", Candidates.Count);

    public CaretCandidateViewModel? ActiveCandidate =>
        Candidates.Count > 0 && ActiveIndex >= 0 && ActiveIndex < Candidates.Count
            ? Candidates[ActiveIndex]
            : null;

    /// <summary>
    /// Updates candidate suggestions from a live trigger buffer snapshot (e.g. <c>--fb</c>, <c>*-intro_a+pic</c>).
    /// </summary>
    public bool UpdateFromTriggerBuffer(
        string? rawBuffer,
        IReadOnlyList<ContentRecord> allContents,
        Func<ContentRecord, string, bool> queryMatcher,
        Func<ContentRecord, string> summarySelector,
        Func<ContentRecord, string> modalitySelector)
    {
        var expr = (rawBuffer ?? string.Empty).Trim();
        if (expr.Length < 2 || (!expr.StartsWith("--", StringComparison.Ordinal) &&
                                !expr.StartsWith("*-", StringComparison.Ordinal) &&
                                !expr.StartsWith("=-", StringComparison.Ordinal)))
        {
            Close();
            return false;
        }

        var prefix = expr[..2];
        var body = expr[2..];

        var expressionChanged = !string.Equals(_rawExpression, expr, StringComparison.Ordinal);
        if (expressionChanged)
        {
            IsUserConfirmed = false;
            ActiveIndex = 0;
        }

        RawExpression = expr;
        ModePrefix = prefix;
        ModeLabel = prefix switch
        {
            "*-" => _loc.Get("Str.Chord.ModeMultimodal"),
            "=-" => _loc.Get("Str.Chord.ModePlainText"),
            _ => _loc.Get("Str.Chord.ModeStandard"),
        };

        var parts = body.Split(['+', ',']);
        var currentFrag = parts[^1].Trim();
        var priorParts = parts.Length > 1 ? parts[..^1].Select(p => p.Trim()).ToList() : [];
        var hasEmptyPrior = priorParts.Any(string.IsNullOrEmpty);

        var aliasRecords = allContents
            .Where(c => !string.IsNullOrWhiteSpace(c.RapidAlias))
            .ToList();

        bool HasExactAlias(string token) =>
            aliasRecords.Any(c => string.Equals(c.RapidAlias, token, StringComparison.OrdinalIgnoreCase)) ||
            (long.TryParse(token, out var id) && allContents.Any(c => c.RapidId == id));

        var invalidPrior = priorParts.Where(p => !string.IsNullOrEmpty(p) && !HasExactAlias(p)).ToList();

        var matched = string.IsNullOrEmpty(currentFrag)
            ? aliasRecords.Take(MaxCandidates).ToList()
            : aliasRecords
                .Where(c => queryMatcher(c, currentFrag))
                .OrderBy(c =>
                {
                    var a = c.RapidAlias ?? string.Empty;
                    if (string.Equals(a, currentFrag, StringComparison.OrdinalIgnoreCase)) return 0;
                    if (a.StartsWith(currentFrag, StringComparison.OrdinalIgnoreCase)) return 1;
                    return 2;
                })
                .ThenBy(c => c.RapidId)
                .Take(MaxCandidates)
                .ToList();

        if (ActiveIndex >= matched.Count)
        {
            ActiveIndex = 0;
        }

        Candidates.Clear();
        for (var i = 0; i < matched.Count; i++)
        {
            var rec = matched[i];
            var isConfirmed = IsUserConfirmed && i == ActiveIndex;
            var isSuggested = !IsUserConfirmed && i == ActiveIndex;
            Candidates.Add(new CaretCandidateViewModel(
                rec,
                $"--{rec.RapidAlias}",
                summarySelector(rec),
                modalitySelector(rec),
                isAutoSuggested: isSuggested,
                isUserConfirmed: isConfirmed));
        }

        var isExactCurrent = !string.IsNullOrEmpty(currentFrag) && HasExactAlias(currentFrag);
        if (hasEmptyPrior)
        {
            ErrorMessage = _loc.Get("Str.Caret.SyntaxWarn");
        }
        else if (invalidPrior.Count > 0)
        {
            ErrorMessage = _loc.Format("Str.Caret.UnknownWarn", string.Join(", --", invalidPrior));
        }
        else if (!string.IsNullOrEmpty(currentFrag) && matched.Count == 0 && !isExactCurrent)
        {
            ErrorMessage = _loc.Format("Str.Caret.UnknownWarn", currentFrag);
        }
        else if (!string.IsNullOrEmpty(currentFrag) && !isExactCurrent && !IsUserConfirmed)
        {
            ErrorMessage = _loc.Format("Str.Caret.NonExactWarn", currentFrag);
        }
        else
        {
            ErrorMessage = string.Empty;
        }

        IsOpen = true;
        OnPropertyChanged(nameof(CountDisplay));
        OnPropertyChanged(nameof(ActiveCandidate));
        return true;
    }

    public void MoveSelection(int delta)
    {
        if (!IsOpen || Candidates.Count == 0) return;
        ActiveIndex = (ActiveIndex + delta + Candidates.Count) % Candidates.Count;
        IsUserConfirmed = true;
        SyncCandidateFlags();
    }

    public void ConfirmCandidate(int index)
    {
        if (!IsOpen || index < 0 || index >= Candidates.Count) return;
        ActiveIndex = index;
        IsUserConfirmed = true;
        SyncCandidateFlags();
    }

    public void Close()
    {
        IsOpen = false;
        IsUserConfirmed = false;
        ActiveIndex = 0;
        RawExpression = string.Empty;
        ErrorMessage = string.Empty;
        Candidates.Clear();
        OnPropertyChanged(nameof(CountDisplay));
        OnPropertyChanged(nameof(ActiveCandidate));
    }

    private void SyncCandidateFlags()
    {
        for (var i = 0; i < Candidates.Count; i++)
        {
            Candidates[i].IsUserConfirmed = IsUserConfirmed && i == ActiveIndex;
            Candidates[i].IsAutoSuggested = !IsUserConfirmed && i == ActiveIndex;
        }
        OnPropertyChanged(nameof(ActiveCandidate));
    }
}
