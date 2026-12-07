using System.Windows.Media;
using PressInsert.App.Infrastructure;
using PressInsert.Core.Contracts;

namespace PressInsert.App.ViewModels;

/// <summary>
/// K1 Single Primary CTA Arbitration across the entire MainWindow surface:
/// Priority order: ChordAssemblyRail &gt; PasteStack (Armed) &gt; FocusedCard.
/// Strictly ONE solid terracotta primary CTA may render at any moment.
/// </summary>
public enum PrimaryCtaOwner
{
    FocusedCard,
    ChordRail,
    PasteStack,
}

/// <summary>
/// K8 Dimension 1: Clipboard capture listener state.
/// </summary>
public enum K8CaptureState
{
    Unknown,
    Listening,
    Paused,
    Faulted,
}

/// <summary>
/// K8 Dimension 2: Privacy shield state (calm neutral Ready at rest; Blocked only when actively shielding sensitive data).
/// </summary>
public enum K8PrivacyState
{
    Unknown,
    Ready,
    Blocked,
}

/// <summary>
/// K8 Dimension 3: Paste Stack FIFO queue visual state.
/// </summary>
public enum K8QueueUiState
{
    Empty,
    Armed,
    Exhausted,
}

/// <summary>
/// K8 Dimension 4: Latest insertion & original clipboard guard feedback state.
/// </summary>
public enum K8InsertionState
{
    Idle,
    Confirmed,
    Degraded,
    Blocked,
}

/// <summary>
/// Represents a single node chip inside the on-demand Magnetic Chord Assembly Rail.
/// </summary>
public sealed class ChordNodeViewModel : ObservableObject
{
    private int _index;
    private int _totalCount;

    public ChordNodeViewModel(
        string uid,
        string tokenText,
        long? contentId,
        ContentRecord? record,
        bool isValid,
        bool isSyntaxError,
        string modalityLabel,
        int index,
        int totalCount)
    {
        Uid = uid;
        TokenText = tokenText;
        ContentId = contentId;
        Record = record;
        IsValid = isValid;
        IsSyntaxError = isSyntaxError;
        ModalityLabel = modalityLabel;
        _index = index;
        _totalCount = totalCount;
    }

    public string Uid { get; }
    public string TokenText { get; }
    public long? ContentId { get; }
    public ContentRecord? Record { get; }
    public bool IsValid { get; }
    public bool IsSyntaxError { get; }
    public bool IsInvalid => !IsValid;
    public string ModalityLabel { get; }

    public int Index
    {
        get => _index;
        set
        {
            if (SetProperty(ref _index, value))
            {
                OnPropertyChanged(nameof(IndexLabel));
                OnPropertyChanged(nameof(ShowLeadingPlus));
                OnPropertyChanged(nameof(CanMoveLeft));
                OnPropertyChanged(nameof(CanMoveRight));
            }
        }
    }

    public int TotalCount
    {
        get => _totalCount;
        set
        {
            if (SetProperty(ref _totalCount, value))
            {
                OnPropertyChanged(nameof(CanMoveRight));
            }
        }
    }

    public string IndexLabel => IsValid ? $"#{Index + 1}" : "!";
    public string DisplayToken => IsSyntaxError ? $"[{TokenText}]" : TokenText;
    public bool ShowLeadingPlus => Index > 0;
    public bool CanMoveLeft => Index > 0;
    public bool CanMoveRight => Index < TotalCount - 1;
    public string TooltipText => IsSyntaxError ? $"{DisplayToken} · {ModalityLabel}" : $"--{TokenText} · {ModalityLabel}";
}

/// <summary>
/// Represents one ordered slot in the expandable bottom Paste Stack FIFO bar.
/// </summary>
public sealed class PasteStackSlotViewModel(
    int index,
    long contentId,
    string displayLabel,
    bool isPlainTextMode,
    bool isDone,
    bool isNext)
{
    public int Index { get; } = index;
    public long ContentId { get; } = contentId;
    public string DisplayLabel { get; } = displayLabel;
    public bool IsPlainTextMode { get; } = isPlainTextMode;
    public bool IsDone { get; } = isDone;
    public bool IsNext { get; } = isNext;
    public string SlotText => IsPlainTextMode
        ? $"#{Index + 1} {DisplayLabel} [=-]"
        : $"#{Index + 1} {DisplayLabel}";
}

/// <summary>
/// Candidate row inside the non-activating <c>CaretAutocompleteWindow</c>.
/// Clearly distinguishes auto-suggested vs explicitly user-confirmed items to prevent misfires.
/// </summary>
public sealed class CaretCandidateViewModel : ObservableObject
{
    private bool _isAutoSuggested;
    private bool _isUserConfirmed;

    public CaretCandidateViewModel(
        ContentRecord record,
        string aliasDisplay,
        string summary,
        string modalityLabel,
        bool isAutoSuggested,
        bool isUserConfirmed)
    {
        Record = record;
        AliasDisplay = aliasDisplay;
        Summary = summary;
        ModalityLabel = modalityLabel;
        _isAutoSuggested = isAutoSuggested;
        _isUserConfirmed = isUserConfirmed;
    }

    public ContentRecord Record { get; }
    public long ContentId => Record.Id;
    public long RapidId => Record.RapidId;
    public string AliasDisplay { get; }
    public string Summary { get; }
    public string ModalityLabel { get; }

    public bool IsAutoSuggested
    {
        get => _isAutoSuggested;
        set => SetProperty(ref _isAutoSuggested, value);
    }

    public bool IsUserConfirmed
    {
        get => _isUserConfirmed;
        set => SetProperty(ref _isUserConfirmed, value);
    }
}

/// <summary>
/// Frozen WPF brush & canonical color hex/spec metadata for smart color-swatch card faces.
/// </summary>
public sealed class ColorSwatchVisual(string canonicalHex, string detailSpec, SolidColorBrush swatchBrush)
{
    public string CanonicalHex { get; } = canonicalHex;
    public string DetailSpec { get; } = detailSpec;
    public SolidColorBrush SwatchBrush { get; } = swatchBrush;
}
