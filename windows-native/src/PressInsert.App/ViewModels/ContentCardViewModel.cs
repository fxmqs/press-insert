using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using PressInsert.App.Infrastructure;
using PressInsert.App.Services;
using PressInsert.Core.Contracts;

namespace PressInsert.App.ViewModels;

public sealed class CardTagChip : ObservableObject
{
    private string _tooltipText;

    public CardTagChip(string name, bool isActive, string tooltipText)
    {
        Name = name;
        IsActive = isActive;
        _tooltipText = tooltipText;
    }

    public string Name { get; }
    public bool IsActive { get; }

    public string TooltipText
    {
        get => _tooltipText;
        set => SetProperty(ref _tooltipText, value);
    }
}

public sealed class ContentCardViewModel : ObservableObject
{
    private bool _isSelected;
    private int _selectionOrder;
    private bool _isFirstStarred;
    private bool _isFirstUnstarred;
    private bool _isSwapSource;
    private bool _isDraggingSource;
    private bool _isDropInsertBefore;
    private bool _isDropInsertAfter;
    private bool _isDropLandingHighlight;
    private bool _isEditingRapidId;
    private string _editingRapidIdText;
    private bool _isEditingRapidAlias;
    private string _editingRapidAliasText;
    private string _directTriggerTooltip = string.Empty;
    private BitmapSource? _thumbnail;

    public ContentCardViewModel(
        ContentRecord record,
        string? libraryName,
        IReadOnlyList<string> templateVariables,
        ThumbnailLoader thumbnailLoader,
        string? activeTagFilter = null,
        Func<string, string>? tagTooltipFormatter = null)
    {
        Record = record;
        LibraryName = libraryName;
        TemplateVariables = templateVariables;
        _editingRapidIdText = record.RapidId.ToString();
        _editingRapidAliasText = record.RapidAlias ?? string.Empty;
        TagChips = record.Tags
            .Select(tag => new CardTagChip(
                tag,
                activeTagFilter is not null &&
                string.Equals(tag, activeTagFilter, StringComparison.OrdinalIgnoreCase),
                tagTooltipFormatter is not null ? tagTooltipFormatter(tag) : tag))
            .ToList();

        FileSubtype = record.ContentType == ContentType.File
            ? ThumbnailLoader.ClassifyFileSubtype(record.FilePath)
            : FileSubtype.Generic;

        ComputeFileMetadata();
        ComputePreviewText();
        LoadThumbnailAsync(thumbnailLoader);
    }

    public ContentRecord Record { get; }
    public long Id => Record.Id;
    public long RapidId => Record.RapidId;
    public long LibraryId => Record.LibraryId;
    public string? LibraryName { get; }
    public ContentType ContentType => Record.ContentType;
    public bool IsUrl => Record.ContentType == ContentType.Url;
    public bool IsMediaFile => Record.ContentType == ContentType.File &&
                               FileSubtype is FileSubtype.Image or FileSubtype.Video or FileSubtype.Audio;
    public FileSubtype FileSubtype { get; }
    public bool IsStarred => Record.IsStarred;
    public string? RapidAlias => Record.RapidAlias;
    public bool HasRapidAlias => !string.IsNullOrWhiteSpace(Record.RapidAlias);
    public bool HasNoRapidAlias => !HasRapidAlias;
    public bool ShowExistingAliasPill => HasRapidAlias && !IsEditingRapidAlias;
    public bool ShowAddAliasButton => !HasRapidAlias && !IsEditingRapidAlias;
    public string DirectTriggerSyntax => HasRapidAlias ? $"--{RapidAlias}" : $"--{RapidId}";
    public string ShortPinLabel => HasRapidAlias ? RapidAlias! : RapidId.ToString();

    public string DirectTriggerTooltip
    {
        get => _directTriggerTooltip;
        set => SetProperty(ref _directTriggerTooltip, value);
    }

    public ICommand? BeginEditRapidAliasCommand { get; set; }
    public ICommand? CommitEditRapidAliasCommand { get; set; }
    public ICommand? CancelEditRapidAliasCommand { get; set; }

    public string? NoteText => Record.NoteText;
    public bool HasNote => !string.IsNullOrWhiteSpace(Record.NoteText);
    public IReadOnlyList<string> Tags => Record.Tags;
    public IReadOnlyList<CardTagChip> TagChips { get; }
    public bool HasTags => Record.Tags.Count > 0;
    public IReadOnlyList<string> TemplateVariables { get; }
    public bool HasTemplateVariables => TemplateVariables.Count > 0;
    public string AutomationId => $"ContentCard_{RapidId}";

    public string PrimaryPreviewText { get; private set; } = string.Empty;
    public string SecondaryMetaText { get; private set; } = string.Empty;
    public string FullTooltipText { get; private set; } = string.Empty;
    public bool IsFileMissing { get; private set; }
    public string FileSizeDisplay { get; private set; } = string.Empty;

    public string TypeBadgeLabel => ContentType switch
    {
        ContentType.Text => "TXT",
        ContentType.Url => "URL",
        ContentType.File => FileSubtype switch
        {
            FileSubtype.Image => "IMG",
            FileSubtype.Video => "VID",
            FileSubtype.Audio => "AUD",
            _ => "FILE",
        },
        _ => "TXT",
    };

    public string TypeIconGlyph => ContentType switch
    {
        ContentType.Text => "\uE8C4", // Document/Text
        ContentType.Url => "\uE774",  // Globe
        ContentType.File => FileSubtype switch
        {
            FileSubtype.Image => "\uEB9F", // Photo
            FileSubtype.Video => "\uE714", // Video
            FileSubtype.Audio => "\uE8D6", // Music
            _ => "\uE8A5",                 // File
        },
        _ => "\uE8C4",
    };

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(HasSelectionOrder));
                OnPropertyChanged(nameof(SelectionOrderStatus));
            }
        }
    }

    public int SelectionOrder
    {
        get => _selectionOrder;
        set
        {
            if (SetProperty(ref _selectionOrder, value))
            {
                OnPropertyChanged(nameof(SelectionOrderLabel));
                OnPropertyChanged(nameof(HasSelectionOrder));
                OnPropertyChanged(nameof(SelectionOrderStatus));
            }
        }
    }

    public bool HasSelectionOrder => IsSelected && SelectionOrder > 0;

    public string SelectionOrderLabel => $"#{SelectionOrder}";

    /// <summary>
    /// Exposed via UIA <c>AutomationProperties.ItemStatus</c> so E2E harnesses can verify exact selection order.
    /// </summary>
    public string SelectionOrderStatus => !IsSelected
        ? string.Empty
        : SelectionOrder > 0
            ? SelectionOrderLabel
            : "selected";

    public bool IsFirstStarred
    {
        get => _isFirstStarred;
        set => SetProperty(ref _isFirstStarred, value);
    }

    public bool IsFirstUnstarred
    {
        get => _isFirstUnstarred;
        set => SetProperty(ref _isFirstUnstarred, value);
    }

    public bool IsSwapSource
    {
        get => _isSwapSource;
        set => SetProperty(ref _isSwapSource, value);
    }

    public bool IsDraggingSource
    {
        get => _isDraggingSource;
        set
        {
            if (SetProperty(ref _isDraggingSource, value))
            {
                OnPropertyChanged(nameof(IsDragging));
            }
        }
    }

    public bool IsDragging
    {
        get => _isDraggingSource;
        set => IsDraggingSource = value;
    }

    public bool IsDropInsertBefore
    {
        get => _isDropInsertBefore;
        set => SetProperty(ref _isDropInsertBefore, value);
    }

    public bool IsDropInsertAfter
    {
        get => _isDropInsertAfter;
        set => SetProperty(ref _isDropInsertAfter, value);
    }

    public bool IsDropLandingHighlight
    {
        get => _isDropLandingHighlight;
        set => SetProperty(ref _isDropLandingHighlight, value);
    }

    public bool IsEditingRapidId
    {
        get => _isEditingRapidId;
        set => SetProperty(ref _isEditingRapidId, value);
    }

    public string EditingRapidIdText
    {
        get => _editingRapidIdText;
        set => SetProperty(ref _editingRapidIdText, value);
    }

    public bool IsEditingRapidAlias
    {
        get => _isEditingRapidAlias;
        set
        {
            if (SetProperty(ref _isEditingRapidAlias, value))
            {
                OnPropertyChanged(nameof(ShowExistingAliasPill));
                OnPropertyChanged(nameof(ShowAddAliasButton));
            }
        }
    }

    public string EditingRapidAliasText
    {
        get => _editingRapidAliasText;
        set => SetProperty(ref _editingRapidAliasText, value);
    }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (SetProperty(ref _thumbnail, value))
            {
                OnPropertyChanged(nameof(HasThumbnail));
            }
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    private void ComputeFileMetadata()
    {
        if (ContentType != ContentType.File)
        {
            IsFileMissing = false;
            FileSizeDisplay = string.Empty;
            return;
        }

        var path = Record.FilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            IsFileMissing = true;
            FileSizeDisplay = string.Empty;
            return;
        }

        try
        {
            var fi = new FileInfo(path);
            IsFileMissing = false;
            FileSizeDisplay = ThumbnailLoader.FormatFileSize(fi.Length);
        }
        catch
        {
            IsFileMissing = true;
            FileSizeDisplay = string.Empty;
        }
    }

    private void ComputePreviewText()
    {
        switch (ContentType)
        {
            case ContentType.Text:
                var rawText = Record.TextValue ?? string.Empty;
                PrimaryPreviewText = rawText.Length > 360 ? rawText[..360] + "…" : rawText;
                SecondaryMetaText = string.Empty;
                FullTooltipText = rawText;
                break;

            case ContentType.Url:
                var url = Record.UrlValue ?? Record.TextValue ?? string.Empty;
                PrimaryPreviewText = url;
                SecondaryMetaText = string.Empty;
                FullTooltipText = url;
                break;

            case ContentType.File:
                var path = Record.FilePath ?? string.Empty;
                PrimaryPreviewText = string.IsNullOrWhiteSpace(path) ? "(no path)" : Path.GetFileName(path);
                SecondaryMetaText = IsFileMissing ? path : FileSizeDisplay;
                FullTooltipText = path;
                break;
        }
    }

    private async void LoadThumbnailAsync(ThumbnailLoader loader)
    {
        string? candidatePath = null;
        if (!string.IsNullOrWhiteSpace(Record.ThumbnailPath) && File.Exists(Record.ThumbnailPath))
        {
            candidatePath = Record.ThumbnailPath;
        }
        else if (ContentType == ContentType.File && FileSubtype == FileSubtype.Image && !IsFileMissing)
        {
            candidatePath = Record.FilePath;
        }

        if (string.IsNullOrWhiteSpace(candidatePath)) return;

        var img = await loader.LoadThumbnailAsync(candidatePath, decodePixelWidth: 160);
        if (img is null) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.BeginInvoke(() => Thumbnail = img);
        }
    }
}
