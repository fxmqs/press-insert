using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using PressInsert.App.Infrastructure;
using PressInsert.App.Services;
using PressInsert.Core.Contracts;
using PressInsert.Core.Data;
using PressInsert.Core.Parsing;
using PressInsert.Core.Search;

namespace PressInsert.App.ViewModels;

public sealed partial class MainViewModel
{
    public const double NarrowSplitLockThreshold = 760.0;

    private readonly ConcurrentDictionary<string, byte> _ocrInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _ocrThrottle = new(1, 1);
    private CancellationTokenSource _ocrCts = new();

    private TriggerMode _chordMode = TriggerMode.Multimodal;
    private bool _chordDrivenBySelection;
    private bool _chordDrivenByExpression;
    private bool _hasChordValidationError;
    private string _chordErrorMessage = string.Empty;
    private bool _hasChordSyntaxError;
    private int _chordUidCounter;

    private K8CaptureState _captureState = K8CaptureState.Unknown;
    private K8PrivacyState _privacyState = K8PrivacyState.Ready;
    private int _privacyBlockedCount;
    private string _lastPrivacyBlockedSource = string.Empty;
    private DispatcherTimer? _privacyResetTimer;

    private PasteStackPhase _pasteStackPhase = PasteStackPhase.Empty;
    private int _pasteStackPastedCount;
    private int _pasteStackTotalCount;
    private K8InsertionState _insertionFeedbackState = K8InsertionState.Idle;
    private string _insertionFeedbackText = string.Empty;

    public ObservableCollection<ChordNodeViewModel> ChordNodes { get; } = [];
    public ObservableCollection<PasteStackSlotViewModel> PasteStackSlots { get; } = [];

    // v4 Callbacks
    public Action<ContentCardViewModel>? OpenQuickLookRequested { get; set; }
    public Func<IReadOnlyList<TemplateVariableSpec>, TargetWindowSnapshot?, Task<IReadOnlyDictionary<string, string>?>>? PromptTemplateVariableSpecsAsync { get; set; }

    // v4 Commands
    public RelayCommand CycleChordModeCommand { get; private set; } = null!;
    public AsyncRelayCommand LaunchChordCommand { get; private set; } = null!;
    public RelayCommand EnqueueChordToPasteStackCommand { get; private set; } = null!;
    public RelayCommand ClearChordRailCommand { get; private set; } = null!;
    public RelayCommand<ChordNodeViewModel> MoveChordNodeLeftCommand { get; private set; } = null!;
    public RelayCommand<ChordNodeViewModel> MoveChordNodeRightCommand { get; private set; } = null!;
    public RelayCommand<ChordNodeViewModel> RemoveChordNodeCommand { get; private set; } = null!;
    public AsyncRelayCommand PopPasteStackNextCommand { get; private set; } = null!;
    public RelayCommand ResetPasteStackCommand { get; private set; } = null!;
    public RelayCommand ClearPasteStackCommand { get; private set; } = null!;

    private void InitializeV4Features()
    {
        CycleChordModeCommand = new RelayCommand(CycleChordMode);
        LaunchChordCommand = new AsyncRelayCommand(LaunchChordAsync);
        EnqueueChordToPasteStackCommand = new RelayCommand(EnqueueChordToPasteStack);
        ClearChordRailCommand = new RelayCommand(ClearChordRail);
        MoveChordNodeLeftCommand = new RelayCommand<ChordNodeViewModel>(n => { if (n is not null) MoveChordNode(n.Index, n.Index - 1); });
        MoveChordNodeRightCommand = new RelayCommand<ChordNodeViewModel>(n => { if (n is not null) MoveChordNode(n.Index, n.Index + 1); });
        RemoveChordNodeCommand = new RelayCommand<ChordNodeViewModel>(n => { if (n is not null) RemoveChordNode(n.Index); });
        PopPasteStackNextCommand = new AsyncRelayCommand(PopPasteStackNextAsync);
        ResetPasteStackCommand = new RelayCommand(ResetPasteStack);
        ClearPasteStackCommand = new RelayCommand(ClearPasteStack);

        _captureState = MapCaptureStatus(_services.ClipboardMonitor.CaptureStatus, _settings.ClipboardMonitoringEnabled);
        _privacyState = _services.ClipboardMonitor.IsPrivacyShieldEnabled ? K8PrivacyState.Ready : K8PrivacyState.Unknown;
        _insertionFeedbackState = K8InsertionState.Idle;
        _insertionFeedbackText = _loc.Get("Str.K8.ClipboardGuardReady");

        _services.PasteStack.StateChanged += OnPasteStackStateChanged;
        _services.ClipboardMonitor.SensitiveClipboardBlocked += OnSensitiveClipboardBlocked;
        SyncPasteStackFromSnapshot(_services.PasteStack.GetSnapshot());
    }

    private void DisposeV4Features()
    {
        _services.PasteStack.StateChanged -= OnPasteStackStateChanged;
        _services.ClipboardMonitor.SensitiveClipboardBlocked -= OnSensitiveClipboardBlocked;
        _privacyResetTimer?.Stop();
        _privacyResetTimer = null;

        try
        {
            _ocrCts.Cancel();
            _ocrCts.Dispose();
        }
        catch
        {
            // Ignore shutdown cancellation errors.
        }
        _ocrThrottle.Dispose();
    }

    // -----------------------------------------------------------------------
    // Responsive Narrow Split Auto-Lock (<= 760 DIP)
    // -----------------------------------------------------------------------

    public bool IsSplitLayoutAllowed => _windowWidth > NarrowSplitLockThreshold;

    public string LayoutToggleTooltip => IsSplitLayoutAllowed
        ? _loc.Get("Str.Layout.ToggleTooltip")
        : _loc.Get("Str.Layout.NarrowLockedTooltip");

    // -----------------------------------------------------------------------
    // K1 Single Primary CTA Arbitration (ChordRail > PasteStack Armed > FocusedCard)
    // -----------------------------------------------------------------------

    public PrimaryCtaOwner PrimaryCtaOwner
    {
        get
        {
            if (IsChordRailExpanded) return PrimaryCtaOwner.ChordRail;
            if (_pasteStackPhase == PasteStackPhase.Armed && _pasteStackTotalCount > 0) return PrimaryCtaOwner.PasteStack;
            return PrimaryCtaOwner.FocusedCard;
        }
    }

    public bool IsChordRailPrimaryCta => PrimaryCtaOwner == PrimaryCtaOwner.ChordRail;
    public bool IsPasteStackPrimaryCta => PrimaryCtaOwner == PrimaryCtaOwner.PasteStack;
    public bool IsFocusedCardPrimaryCta => PrimaryCtaOwner == PrimaryCtaOwner.FocusedCard;

    private void SyncPrimaryCtaArbitration()
    {
        OnPropertyChanged(nameof(PrimaryCtaOwner));
        OnPropertyChanged(nameof(IsChordRailPrimaryCta));
        OnPropertyChanged(nameof(IsPasteStackPrimaryCta));
        OnPropertyChanged(nameof(IsFocusedCardPrimaryCta));

        var focusedOwnsPrimary = IsFocusedCardPrimaryCta;
        var activeFocusId = FocusedCard?.Id ?? (_orderedSelectionIds.Count > 0 ? _orderedSelectionIds[^1] : (long?)null);
        foreach (var card in ActiveVisibleList)
        {
            var isFocal = activeFocusId.HasValue && card.Id == activeFocusId.Value;
            card.IsFocusedCard = isFocal;
            card.IsCardPrimaryCta = focusedOwnsPrimary && isFocal;
        }
    }

    // -----------------------------------------------------------------------
    // On-Demand Magnetic Chord Assembly Rail
    // -----------------------------------------------------------------------

    public bool IsChordExpressionQuery => IsExpressionQueryString(_searchQuery);

    public static bool IsExpressionQueryString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        return s.StartsWith("*-", StringComparison.Ordinal) ||
               s.StartsWith("--", StringComparison.Ordinal) ||
               s.StartsWith("=-", StringComparison.Ordinal);
    }

    public TriggerMode ChordMode
    {
        get => _chordMode;
        set
        {
            if (SetProperty(ref _chordMode, value))
            {
                OnPropertyChanged(nameof(ChordModePrefix));
                OnPropertyChanged(nameof(ChordModeSemanticLabel));
                if (_chordDrivenByExpression && IsChordExpressionQuery)
                {
                    var body = _searchQuery.Trim().Length > 2 ? _searchQuery.Trim()[2..] : string.Empty;
                    _searchQuery = ChordModePrefix + body;
                    OnPropertyChanged(nameof(SearchQuery));
                }
            }
        }
    }

    public string ChordModePrefix => RapidExpressionParser.ToTriggerPrefix(_chordMode);

    public string ChordModeSemanticLabel => _chordMode switch
    {
        TriggerMode.Multimodal => _loc.Get("Str.Chord.ModeMultimodal"),
        TriggerMode.PlainText => _loc.Get("Str.Chord.ModePlainText"),
        _ => _loc.Get("Str.Chord.ModeStandard"),
    };

    public bool IsChordRailExpanded => ChordNodes.Count > 0 || HasChordValidationError;

    public bool HasChordValidationError
    {
        get => _hasChordValidationError;
        private set
        {
            if (SetProperty(ref _hasChordValidationError, value))
            {
                OnPropertyChanged(nameof(IsChordRailExpanded));
                OnPropertyChanged(nameof(CanLaunchChord));
                OnPropertyChanged(nameof(ChordLaunchButtonText));
            }
        }
    }

    public string ChordErrorMessage
    {
        get => _chordErrorMessage;
        private set => SetProperty(ref _chordErrorMessage, value);
    }

    public bool CanLaunchChord =>
        ChordNodes.Count > 0 &&
        !HasChordValidationError &&
        ChordNodes.All(n => n.IsValid);

    public string ChordLaunchButtonText
    {
        get
        {
            if (_hasChordSyntaxError) return _loc.Get("Str.Chord.BlockedSyntax");
            if (HasChordValidationError) return _loc.Get("Str.Chord.BlockedUnknown");
            return _loc.Format("Str.Chord.LaunchCount", ChordNodes.Count);
        }
    }

    public void AddCardToChord(ContentCardViewModel card)
    {
        if (card is null) return;
        _chordDrivenBySelection = false;
        _chordDrivenByExpression = false;

        var tokenText = card.HasRapidAlias ? card.RapidAlias! : card.RapidId.ToString();
        ChordNodes.Add(new ChordNodeViewModel(
            $"cn-{++_chordUidCounter}",
            tokenText,
            card.Id,
            card.Record,
            isValid: true,
            isSyntaxError: false,
            card.TypeBadgeLabel,
            ChordNodes.Count,
            ChordNodes.Count + 1));

        ReindexChordNodes();
        RevalidateCurrentChordNodes();
        NotifyChordStateChanged();
    }

    public void MoveChordNode(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= ChordNodes.Count || toIndex < 0 || toIndex >= ChordNodes.Count || fromIndex == toIndex)
        {
            return;
        }

        _chordDrivenBySelection = false;
        var item = ChordNodes[fromIndex];
        ChordNodes.RemoveAt(fromIndex);
        ChordNodes.Insert(toIndex, item);
        ReindexChordNodes();
        SyncExpressionInputFromChordIfDriven();
        NotifyChordStateChanged();
    }

    public void RemoveChordNode(int index)
    {
        if (index < 0 || index >= ChordNodes.Count) return;
        _chordDrivenBySelection = false;
        ChordNodes.RemoveAt(index);

        if (ChordNodes.Count == 0)
        {
            _hasChordSyntaxError = false;
            HasChordValidationError = false;
            ChordErrorMessage = string.Empty;
            if (_chordDrivenByExpression)
            {
                _chordDrivenByExpression = false;
                _searchQuery = string.Empty;
                OnPropertyChanged(nameof(SearchQuery));
                OnPropertyChanged(nameof(IsChordExpressionQuery));
            }
        }
        else
        {
            ReindexChordNodes();
            RevalidateCurrentChordNodes();
            SyncExpressionInputFromChordIfDriven();
        }

        NotifyChordStateChanged();
    }

    public void CycleChordMode()
    {
        ChordMode = ChordMode switch
        {
            TriggerMode.Multimodal => TriggerMode.Standard,
            TriggerMode.Standard => TriggerMode.PlainText,
            _ => TriggerMode.Multimodal,
        };
    }

    public void ClearChordRail()
    {
        ChordNodes.Clear();
        _chordDrivenBySelection = false;
        _hasChordSyntaxError = false;
        HasChordValidationError = false;
        ChordErrorMessage = string.Empty;
        if (_chordDrivenByExpression || IsChordExpressionQuery)
        {
            _chordDrivenByExpression = false;
            _searchQuery = string.Empty;
            OnPropertyChanged(nameof(SearchQuery));
            OnPropertyChanged(nameof(IsChordExpressionQuery));
            OnPropertyChanged(nameof(IsSearchOrFilterActive));
        }

        SetInsertionFeedback(K8InsertionState.Idle, _loc.Get("Str.K8.ClipboardGuardReady"));
        NotifyChordStateChanged();
    }

    public void SetResonantCard(long? contentId)
    {
        foreach (var card in ActiveVisibleList)
        {
            card.IsChordResonant = contentId.HasValue && card.Id == contentId.Value;
        }
    }

    public async Task<bool> LaunchChordAsync()
    {
        if (!CanLaunchChord)
        {
            _sound.PlayCancel();
            var reason = string.IsNullOrWhiteSpace(ChordErrorMessage)
                ? _loc.Get("Str.K8.ClipboardGuardBlocked")
                : ChordErrorMessage;
            SetInsertionFeedback(K8InsertionState.Blocked, reason);
            ShowToast(reason, ToastSeverity.Error);
            return false;
        }

        var orderedContents = ChordNodes
            .Where(n => n.IsValid && n.Record is not null)
            .Select(n => n.Record!)
            .ToList();
        if (orderedContents.Count == 0) return false;

        return await ExecuteOrderedInsertWorkflowAsync(orderedContents, ChordMode);
    }

    public void EnqueueChordToPasteStack()
    {
        if (!CanLaunchChord)
        {
            _sound.PlayCancel();
            return;
        }

        var entries = ChordNodes
            .Where(n => n.IsValid && n.Record is not null)
            .Select(n => new PasteStackEntry(n.Record!.Id, n.Record, ChordMode))
            .ToList();
        if (entries.Count == 0) return;

        var current = _services.PasteStack.GetSnapshot();
        var next = current.Phase == PasteStackPhase.Exhausted
            ? _services.PasteStack.Load(entries)
            : _services.PasteStack.EnqueueRange(entries);

        var toastKey = ChordMode == TriggerMode.PlainText
            ? "Str.PasteStack.EnqueuedPlain"
            : "Str.PasteStack.Enqueued";
        var msg = _loc.Format(toastKey, next.RemainingCount);
        SetInsertionFeedback(K8InsertionState.Confirmed, msg);
        ShowToast(msg, ToastSeverity.Success);
    }

    private void SyncChordFromSelectionIfAppropriate()
    {
        if (_chordDrivenByExpression) return;

        if (_orderedSelectionIds.Count >= 2)
        {
            var selected = GetSelectedCards();
            if (selected.Count >= 2)
            {
                _chordDrivenBySelection = true;
                _hasChordSyntaxError = false;
                HasChordValidationError = false;
                ChordErrorMessage = string.Empty;
                ChordNodes.Clear();
                for (var i = 0; i < selected.Count; i++)
                {
                    var c = selected[i];
                    ChordNodes.Add(new ChordNodeViewModel(
                        $"cn-{++_chordUidCounter}",
                        c.HasRapidAlias ? c.RapidAlias! : c.RapidId.ToString(),
                        c.Id,
                        c.Record,
                        isValid: true,
                        isSyntaxError: false,
                        c.TypeBadgeLabel,
                        i,
                        selected.Count));
                }
                NotifyChordStateChanged();
            }
        }
        else if (_chordDrivenBySelection)
        {
            _chordDrivenBySelection = false;
            ChordNodes.Clear();
            _hasChordSyntaxError = false;
            HasChordValidationError = false;
            ChordErrorMessage = string.Empty;
            NotifyChordStateChanged();
        }
    }

    private void SyncChordFromSearchExpression(string rawExpression)
    {
        _chordDrivenByExpression = true;
        _chordDrivenBySelection = false;

        var trimmed = rawExpression.Trim();
        var allContents = _services.Database.GetAllContents();
        var validation = _services.ExpressionParser.ValidateExpression(trimmed, allContents);

        _chordMode = validation.Mode;
        OnPropertyChanged(nameof(ChordMode));
        OnPropertyChanged(nameof(ChordModePrefix));
        OnPropertyChanged(nameof(ChordModeSemanticLabel));

        ChordNodes.Clear();
        var body = trimmed.Length >= 2 ? trimmed[2..] : string.Empty;

        if (string.IsNullOrWhiteSpace(body))
        {
            _hasChordSyntaxError = true;
            HasChordValidationError = true;
            ChordErrorMessage = _loc.Format("Str.Chord.ErrorSyntaxPrefix", _loc.Get("Str.Chord.SyntaxMissingAlias"));
            NotifyChordStateChanged();
            return;
        }

        var rawParts = body.Split(['+', ',']);
        var byAlias = allContents
            .Where(c => !string.IsNullOrWhiteSpace(c.RapidAlias))
            .GroupBy(c => c.RapidAlias!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var byRapidId = allContents
            .GroupBy(c => c.RapidId)
            .ToDictionary(g => g.Key, g => g.First());

        var trailingSep = body.EndsWith('+') || body.EndsWith(',');
        var localSyntaxErr = false;
        var unknownList = new List<string>();

        for (var i = 0; i < rawParts.Length; i++)
        {
            var part = rawParts[i].Trim();
            if (string.IsNullOrEmpty(part))
            {
                localSyntaxErr = true;
                var errLabel = (i == rawParts.Length - 1 && trailingSep) ? "+" : "∅";
                ChordNodes.Add(new ChordNodeViewModel(
                    $"cn-{++_chordUidCounter}",
                    errLabel,
                    null,
                    null,
                    isValid: false,
                    isSyntaxError: true,
                    "ERR",
                    ChordNodes.Count,
                    rawParts.Length));
                continue;
            }

            ContentRecord? resolved = null;
            if (long.TryParse(part, out var rapidId) && byRapidId.TryGetValue(rapidId, out var idMatch))
            {
                resolved = idMatch;
            }
            else if (byAlias.TryGetValue(part, out var aliasMatch))
            {
                resolved = aliasMatch;
            }

            if (resolved is not null)
            {
                var display = !string.IsNullOrWhiteSpace(resolved.RapidAlias) ? resolved.RapidAlias! : resolved.RapidId.ToString();
                ChordNodes.Add(new ChordNodeViewModel(
                    $"cn-{++_chordUidCounter}",
                    display,
                    resolved.Id,
                    resolved,
                    isValid: true,
                    isSyntaxError: false,
                    GetRecordModalityShortTag(resolved),
                    ChordNodes.Count,
                    rawParts.Length));
            }
            else
            {
                unknownList.Add(part);
                ChordNodes.Add(new ChordNodeViewModel(
                    $"cn-{++_chordUidCounter}",
                    part,
                    null,
                    null,
                    isValid: false,
                    isSyntaxError: false,
                    "?",
                    ChordNodes.Count,
                    rawParts.Length));
            }
        }

        ReindexChordNodes();

        var hasSyntaxErr = localSyntaxErr || validation.SyntaxErrors.Count > 0;
        var allUnknown = unknownList.Count > 0 ? unknownList : validation.UnknownAliases.ToList();
        _hasChordSyntaxError = hasSyntaxErr;
        HasChordValidationError = !validation.IsValid || hasSyntaxErr || allUnknown.Count > 0;

        if (hasSyntaxErr)
        {
            var detail = trailingSep
                ? _loc.Get("Str.Chord.SyntaxTrailingPlus")
                : _loc.Get("Str.Chord.SyntaxEmptySegment");
            ChordErrorMessage = _loc.Format("Str.Chord.ErrorSyntaxPrefix", detail);
        }
        else if (allUnknown.Count > 0)
        {
            var joined = string.Join("、", allUnknown.Select(a => $"--{a}"));
            ChordErrorMessage = _loc.Format("Str.Chord.ErrorUnknownPrefix", joined);
        }
        else
        {
            ChordErrorMessage = string.Empty;
        }

        NotifyChordStateChanged();
    }

    private void RevalidateCurrentChordNodes()
    {
        var hasSyntax = ChordNodes.Any(n => n.IsSyntaxError);
        var unknown = ChordNodes.Where(n => !n.IsValid && !n.IsSyntaxError).Select(n => n.TokenText).ToList();
        _hasChordSyntaxError = hasSyntax;
        HasChordValidationError = hasSyntax || unknown.Count > 0;
        if (hasSyntax)
        {
            ChordErrorMessage = _loc.Format("Str.Chord.ErrorSyntaxPrefix", _loc.Get("Str.Chord.SyntaxEmptySegment"));
        }
        else if (unknown.Count > 0)
        {
            ChordErrorMessage = _loc.Format("Str.Chord.ErrorUnknownPrefix", string.Join("、", unknown.Select(a => $"--{a}")));
        }
        else
        {
            ChordErrorMessage = string.Empty;
        }
    }

    private void ReindexChordNodes()
    {
        var total = ChordNodes.Count;
        for (var i = 0; i < total; i++)
        {
            ChordNodes[i].Index = i;
            ChordNodes[i].TotalCount = total;
        }
    }

    private void SyncExpressionInputFromChordIfDriven()
    {
        if (!_chordDrivenByExpression) return;
        var validTokens = ChordNodes.Select(n => n.IsSyntaxError ? string.Empty : n.TokenText);
        _searchQuery = ChordNodes.Count > 0 ? ChordModePrefix + string.Join("+", validTokens) : string.Empty;
        OnPropertyChanged(nameof(SearchQuery));
        OnPropertyChanged(nameof(IsChordExpressionQuery));
    }

    private void NotifyChordStateChanged()
    {
        SyncChordOrderBadgesOnCards();
        OnPropertyChanged(nameof(IsChordRailExpanded));
        OnPropertyChanged(nameof(CanLaunchChord));
        OnPropertyChanged(nameof(ChordLaunchButtonText));
        OnPropertyChanged(nameof(ChordModePrefix));
        OnPropertyChanged(nameof(ChordModeSemanticLabel));
        SyncPrimaryCtaArbitration();
    }

    private void SyncChordOrderBadgesOnCards()
    {
        var labelsByCardId = new Dictionary<long, List<string>>();
        for (var i = 0; i < ChordNodes.Count; i++)
        {
            var node = ChordNodes[i];
            if (!node.IsValid || !node.ContentId.HasValue) continue;
            if (!labelsByCardId.TryGetValue(node.ContentId.Value, out var list))
            {
                list = [];
                labelsByCardId[node.ContentId.Value] = list;
            }
            list.Add($"#{i + 1}");
        }

        foreach (var card in ActiveVisibleList)
        {
            card.ChordOrderLabel = labelsByCardId.TryGetValue(card.Id, out var labels)
                ? string.Join("+", labels)
                : string.Empty;
        }
    }

    // -----------------------------------------------------------------------
    // Paste Stack FIFO Bar (Empty / Armed / Exhausted — Strictly Stops Without Looping)
    // -----------------------------------------------------------------------

    public PasteStackPhase PasteStackPhase
    {
        get => _pasteStackPhase;
        private set
        {
            if (SetProperty(ref _pasteStackPhase, value))
            {
                OnPropertyChanged(nameof(IsPasteStackBarVisible));
                OnPropertyChanged(nameof(IsPasteStackArmed));
                OnPropertyChanged(nameof(IsPasteStackExhausted));
                OnPropertyChanged(nameof(CanPopPasteStack));
            }
        }
    }

    public bool IsPasteStackBarVisible => _pasteStackPhase != PasteStackPhase.Empty;
    public bool IsPasteStackArmed => _pasteStackPhase == PasteStackPhase.Armed;
    public bool IsPasteStackExhausted => _pasteStackPhase == PasteStackPhase.Exhausted;
    public bool CanPopPasteStack => _pasteStackPhase == PasteStackPhase.Armed;

    public double PasteStackProgressRatio => _pasteStackTotalCount > 0
        ? Math.Clamp((double)_pasteStackPastedCount / _pasteStackTotalCount, 0.0, 1.0)
        : 0.0;

    public double PasteStackProgressWidth => Math.Round(48.0 * PasteStackProgressRatio);

    public string PasteStackStatusText => _pasteStackPhase switch
    {
        PasteStackPhase.Armed => _loc.Format("Str.PasteStack.Armed", _pasteStackPastedCount, _pasteStackTotalCount),
        PasteStackPhase.Exhausted => _loc.Format("Str.PasteStack.Exhausted", _pasteStackTotalCount),
        _ => _loc.Get("Str.PasteStack.Empty"),
    };

    public string PasteStackPopButtonText => _pasteStackPhase == PasteStackPhase.Armed
        ? _loc.Format("Str.PasteStack.PopNext", _pasteStackPastedCount + 1, _pasteStackTotalCount)
        : _loc.Get("Str.PasteStack.ExhaustedButton");

    public async Task<bool> PopPasteStackNextAsync()
    {
        if (!_services.PasteStack.TryPopNext(out var entry, out var snapshot))
        {
            _sound.PlayCancel();
            var exhaustedMsg = _loc.Get("Str.PasteStack.ExhaustedToast");
            SetInsertionFeedback(K8InsertionState.Blocked, exhaustedMsg);
            ShowToast(exhaustedMsg, ToastSeverity.Warning);
            return false;
        }

        var succeeded = await ExecuteOrderedInsertWorkflowAsync([entry.Content], entry.Mode);
        if (!succeeded)
        {
            // Keep honest K8 Blocked / Degraded feedback from ExecuteOrderedInsertWorkflowAsync without overwriting.
            return false;
        }

        if (snapshot.Phase == PasteStackPhase.Exhausted)
        {
            var doneMsg = _loc.Get("Str.PasteStack.ExhaustedToast");
            SetInsertionFeedback(
                entry.Mode == TriggerMode.PlainText ? K8InsertionState.Degraded : K8InsertionState.Confirmed,
                doneMsg);
        }
        else
        {
            var stepMsg = _loc.Format("Str.PasteStack.PoppedToast", snapshot.PastedCount, snapshot.RemainingCount);
            SetInsertionFeedback(
                entry.Mode == TriggerMode.PlainText ? K8InsertionState.Degraded : K8InsertionState.Confirmed,
                stepMsg);
        }

        return true;
    }

    public void ResetPasteStack()
    {
        _services.PasteStack.Reset();
    }

    public void ClearPasteStack()
    {
        _services.PasteStack.Clear();
    }

    private void OnPasteStackStateChanged(object? sender, PasteStackSnapshot snapshot)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            SyncPasteStackFromSnapshot(snapshot);
            return;
        }

        if (dispatcher.CheckAccess()) SyncPasteStackFromSnapshot(snapshot);
        else _ = dispatcher.BeginInvoke(() => SyncPasteStackFromSnapshot(snapshot));
    }

    private void SyncPasteStackFromSnapshot(PasteStackSnapshot snapshot)
    {
        _pasteStackPastedCount = snapshot.PastedCount;
        _pasteStackTotalCount = snapshot.TotalCount;
        PasteStackPhase = snapshot.Phase;

        PasteStackSlots.Clear();
        for (var i = 0; i < snapshot.Entries.Count; i++)
        {
            var e = snapshot.Entries[i];
            var label = !string.IsNullOrWhiteSpace(e.Content.RapidAlias)
                ? $"--{e.Content.RapidAlias}"
                : $"#{e.Content.RapidId}";
            PasteStackSlots.Add(new PasteStackSlotViewModel(
                i,
                e.ContentId,
                label,
                isPlainTextMode: e.Mode == TriggerMode.PlainText,
                isDone: i < snapshot.NextIndex,
                isNext: snapshot.Phase == PasteStackPhase.Armed && i == snapshot.NextIndex));
        }

        OnPropertyChanged(nameof(PasteStackProgressRatio));
        OnPropertyChanged(nameof(PasteStackProgressWidth));
        OnPropertyChanged(nameof(PasteStackStatusText));
        OnPropertyChanged(nameof(PasteStackPopButtonText));
        SyncPrimaryCtaArbitration();
    }

    // -----------------------------------------------------------------------
    // K8 Strict 4-Dimension Decoupled Status Bar
    // -----------------------------------------------------------------------

    public K8CaptureState CaptureState
    {
        get => _captureState;
        private set
        {
            if (SetProperty(ref _captureState, value))
            {
                OnPropertyChanged(nameof(CaptureStatusText));
                OnPropertyChanged(nameof(IsCaptureListening));
                OnPropertyChanged(nameof(IsCapturePaused));
                OnPropertyChanged(nameof(IsCaptureFaulted));
            }
        }
    }

    public bool IsCaptureListening => _captureState == K8CaptureState.Listening;
    public bool IsCapturePaused => _captureState == K8CaptureState.Paused;
    public bool IsCaptureFaulted => _captureState == K8CaptureState.Faulted;

    public string CaptureStatusText => _captureState switch
    {
        K8CaptureState.Listening => _loc.Get("Str.K8.CaptureListening"),
        K8CaptureState.Paused => _loc.Get("Str.K8.CapturePaused"),
        K8CaptureState.Faulted => _loc.Get("Str.K8.CaptureFaulted"),
        _ => _loc.Get("Str.K8.CaptureUnknown"),
    };

    public K8PrivacyState PrivacyState
    {
        get => _privacyState;
        private set
        {
            if (SetProperty(ref _privacyState, value))
            {
                OnPropertyChanged(nameof(IsPrivacyBlocked));
                OnPropertyChanged(nameof(PrivacyStatusText));
            }
        }
    }

    public bool IsPrivacyBlocked => _privacyState == K8PrivacyState.Blocked;

    public int PrivacyBlockedCount
    {
        get => _privacyBlockedCount;
        private set
        {
            if (SetProperty(ref _privacyBlockedCount, value))
            {
                OnPropertyChanged(nameof(PrivacyStatusText));
            }
        }
    }

    public string PrivacyStatusText => _privacyState switch
    {
        K8PrivacyState.Blocked => _loc.Format(
            "Str.K8.PrivacyBlocked",
            string.IsNullOrWhiteSpace(_lastPrivacyBlockedSource) ? "Sensitive" : _lastPrivacyBlockedSource,
            _privacyBlockedCount),
        K8PrivacyState.Unknown => _loc.Get("Str.K8.PrivacyUnknown"),
        _ => _privacyBlockedCount > 0
            ? _loc.Format("Str.K8.PrivacyReadyCount", _privacyBlockedCount)
            : _loc.Get("Str.K8.PrivacyReady"),
    };

    public K8InsertionState InsertionFeedbackState
    {
        get => _insertionFeedbackState;
        private set
        {
            if (SetProperty(ref _insertionFeedbackState, value))
            {
                OnPropertyChanged(nameof(IsInsertionConfirmed));
                OnPropertyChanged(nameof(IsInsertionDegraded));
                OnPropertyChanged(nameof(IsInsertionBlocked));
            }
        }
    }

    public bool IsInsertionConfirmed => _insertionFeedbackState == K8InsertionState.Confirmed;
    public bool IsInsertionDegraded => _insertionFeedbackState == K8InsertionState.Degraded;
    public bool IsInsertionBlocked => _insertionFeedbackState == K8InsertionState.Blocked;

    public string InsertionFeedbackText
    {
        get => _insertionFeedbackText;
        private set => SetProperty(ref _insertionFeedbackText, value);
    }

    public void SetInsertionFeedback(K8InsertionState state, string message)
    {
        InsertionFeedbackState = state;
        InsertionFeedbackText = message;
    }

    public void RefreshCaptureStatusFromService()
    {
        CaptureState = MapCaptureStatus(_services.ClipboardMonitor.CaptureStatus, _settings.ClipboardMonitoringEnabled);
    }

    public void ReportCaptureFault()
    {
        CaptureState = K8CaptureState.Faulted;
    }

    public void HandlePrivacyBlocked(ClipboardPrivacyBlockedEventArgs args)
    {
        _lastPrivacyBlockedSource = string.IsNullOrWhiteSpace(args.SourceProcess) ? args.Reason : args.SourceProcess;
        PrivacyBlockedCount++;
        PrivacyState = K8PrivacyState.Blocked;
        ShowToast(PrivacyStatusText, ToastSeverity.Warning);

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        _privacyResetTimer?.Stop();
        var timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(4),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            PrivacyState = _services.ClipboardMonitor.IsPrivacyShieldEnabled
                ? K8PrivacyState.Ready
                : K8PrivacyState.Unknown;
        };
        _privacyResetTimer = timer;
        timer.Start();
    }

    private void OnSensitiveClipboardBlocked(object? sender, ClipboardPrivacyBlockedEventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            HandlePrivacyBlocked(e);
            return;
        }

        if (dispatcher.CheckAccess()) HandlePrivacyBlocked(e);
        else _ = dispatcher.BeginInvoke(() => HandlePrivacyBlocked(e));
    }

    private static K8CaptureState MapCaptureStatus(ClipboardCaptureStatus status, bool settingEnabled) => status switch
    {
        ClipboardCaptureStatus.Listening => K8CaptureState.Listening,
        ClipboardCaptureStatus.Faulted => K8CaptureState.Faulted,
        ClipboardCaptureStatus.Unknown => K8CaptureState.Unknown,
        _ => settingEnabled ? K8CaptureState.Listening : K8CaptureState.Paused,
    };

    // -----------------------------------------------------------------------
    // Pinyin + Offline OCR Search & Background Async Image Indexing
    // -----------------------------------------------------------------------

    public string? GetCachedOcrText(ContentRecord record)
    {
        if (record.ContentType != ContentType.File || string.IsNullOrWhiteSpace(record.FilePath))
        {
            return null;
        }

        return _services.OcrIndexStore.GetValidTextOrNull(record.FilePath);
    }

    public string? GetCachedOcrTextByPath(string? filePath) =>
        _services.OcrIndexStore.GetValidTextOrNull(filePath);

    public async Task<string?> EnsureOcrTextForImageAsync(string imagePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return null;
        }

        if (_services.OcrIndexStore.TryGetValidText(imagePath, out var cached))
        {
            return cached;
        }

        if (!_services.OcrService.IsSupported)
        {
            return null;
        }

        var extracted = await _services.OcrService.ExtractTextAsync(imagePath, ct);
        if (extracted is not null)
        {
            _services.OcrIndexStore.SetText(imagePath, extracted);
            UpdateVisibleCardOcrText(imagePath, extracted);
        }

        return extracted;
    }

    public void ScheduleBackgroundOcrIndexing(IEnumerable<ContentRecord> records)
    {
        if (!_services.OcrService.IsSupported) return;

        var imagePaths = new List<string>();
        foreach (var rec in records)
        {
            if (rec.ContentType != ContentType.File || string.IsNullOrWhiteSpace(rec.FilePath)) continue;
            if (ThumbnailLoader.ClassifyFileSubtype(rec.FilePath) != FileSubtype.Image) continue;
            if (!File.Exists(rec.FilePath)) continue;
            if (_services.OcrIndexStore.TryGetValidText(rec.FilePath, out _)) continue;
            if (_ocrInFlight.TryAdd(rec.FilePath, 0))
            {
                imagePaths.Add(rec.FilePath);
            }
        }

        if (imagePaths.Count == 0) return;

        var token = _ocrCts.Token;
        _ = Task.Run(async () =>
        {
            foreach (var path in imagePaths)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    await _ocrThrottle.WaitAsync(token);
                    try
                    {
                        var text = await _services.OcrService.ExtractTextAsync(path, token);
                        if (text is not null)
                        {
                            _services.OcrIndexStore.SetText(path, text);
                            UpdateVisibleCardOcrText(path, text);
                        }
                    }
                    finally
                    {
                        _ocrThrottle.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Warn("OCR", $"Background OCR indexing skipped ({ex.GetType().Name}).");
                }
                finally
                {
                    _ocrInFlight.TryRemove(path, out _);
                }
            }
        }, token);
    }

    private void UpdateVisibleCardOcrText(string imagePath, string extractedText)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        void Apply()
        {
            foreach (var card in ActiveVisibleList)
            {
                if (card.ContentType == ContentType.File &&
                    !string.IsNullOrWhiteSpace(card.Record.FilePath) &&
                    string.Equals(card.Record.FilePath, imagePath, StringComparison.OrdinalIgnoreCase))
                {
                    card.OcrSnippetText = extractedText;
                }
            }
        }

        if (dispatcher.CheckAccess()) Apply();
        else _ = dispatcher.BeginInvoke(Apply);
    }

    public bool CopyTextToClipboardWithFeedback(string text, string? successToastMessage = null)
    {
        if (string.IsNullOrEmpty(text)) return false;
        using var pause = _services.ClipboardMonitor.PauseMonitoring();
        if (_services.ClipboardEngine.SetText(text))
        {
            _sound.PlaySuccess();
            ShowToast(successToastMessage ?? _loc.Get("Str.Toast.Copied"), ToastSeverity.Success);
            return true;
        }

        _sound.PlayCancel();
        ShowToast(_loc.Get("Str.Toast.CopyFailed"), ToastSeverity.Error);
        return false;
    }

    // -----------------------------------------------------------------------
    // Caret Autocomplete Matching Helpers (Shared with AppController)
    // -----------------------------------------------------------------------

    public bool MatchesCaretCandidate(ContentRecord record, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        if (!string.IsNullOrWhiteSpace(record.RapidAlias) &&
            record.RapidAlias.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (PinyinMatcher.Matches(record.TextValue, query)) return true;
        if (PinyinMatcher.Matches(record.NoteText, query)) return true;
        if (PinyinMatcher.Matches(record.UrlValue, query)) return true;
        if (record.ContentType == ContentType.File)
        {
            var fileName = string.IsNullOrWhiteSpace(record.FilePath) ? null : Path.GetFileName(record.FilePath);
            if (PinyinMatcher.Matches(fileName, query)) return true;
            var ocr = GetCachedOcrText(record);
            if (PinyinMatcher.Matches(ocr, query)) return true;
        }

        return false;
    }

    public string FormatCaretCandidateSummary(ContentRecord record)
    {
        var raw = record.ContentType switch
        {
            ContentType.Url => record.UrlValue ?? string.Empty,
            ContentType.File => GetCachedOcrText(record) is { Length: > 0 } ocr
                ? ocr
                : (string.IsNullOrWhiteSpace(record.FilePath) ? "(file)" : Path.GetFileName(record.FilePath)),
            _ => record.TextValue ?? string.Empty,
        };
        return FormatSingleLineGhostPreview(raw);
    }

    public static string GetRecordModalityShortTag(ContentRecord record) => record.ContentType switch
    {
        ContentType.Url => "URL",
        ContentType.File => ThumbnailLoader.ClassifyFileSubtype(record.FilePath) switch
        {
            FileSubtype.Image => "IMG",
            FileSubtype.Video => "VID",
            FileSubtype.Audio => "AUD",
            _ => Path.GetExtension(record.FilePath ?? string.Empty).TrimStart('.').ToUpperInvariant() is { Length: > 0 and <= 4 } ext
                ? ext
                : "FILE",
        },
        _ => ContentCardViewModel.DetectColorSwatchVisual(record) is not null ? "CLR" : "TXT",
    };

    private void RaiseV4LocalizedLabels()
    {
        OnPropertyChanged(nameof(LayoutToggleTooltip));
        OnPropertyChanged(nameof(ChordModeSemanticLabel));
        OnPropertyChanged(nameof(ChordLaunchButtonText));
        OnPropertyChanged(nameof(PasteStackStatusText));
        OnPropertyChanged(nameof(PasteStackPopButtonText));
        OnPropertyChanged(nameof(CaptureStatusText));
        OnPropertyChanged(nameof(PrivacyStatusText));
        if (_insertionFeedbackState == K8InsertionState.Idle)
        {
            InsertionFeedbackText = _loc.Get("Str.K8.ClipboardGuardReady");
        }
    }
}
