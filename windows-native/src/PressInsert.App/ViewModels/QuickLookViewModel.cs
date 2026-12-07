using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using PressInsert.App.Infrastructure;
using PressInsert.App.Localization;
using PressInsert.App.Services;
using PressInsert.Core.Contracts;

namespace PressInsert.App.ViewModels;

public sealed class QuickLookTemplateFieldViewModel : ObservableObject
{
    private string _value;
    private readonly Action _onChanged;

    public QuickLookTemplateFieldViewModel(
        string name,
        string initialValue,
        IReadOnlyList<string> choices,
        Action onChanged)
    {
        Name = name;
        _value = initialValue;
        Choices = choices;
        _onChanged = onChanged;
    }

    public string Name { get; }
    public IReadOnlyList<string> Choices { get; }
    public bool HasChoices => Choices.Count > 0;
    public bool IsFreeText => !HasChoices;
    public string AutomationId => $"QuickLookTplVar_{Name}";

    public string Value
    {
        get => _value;
        set
        {
            if (SetProperty(ref _value, value ?? string.Empty))
            {
                _onChanged();
            }
        }
    }
}

/// <summary>
/// ViewModel for the Space Quick Look modal: supports large image + offline OCR text extraction,
/// live interactive template evaluation via <see cref="ITemplateEngine"/> ({{var=default}}, {{var=A|B}},
/// {{date}}, {{time}}, {{uuid}}, {{clipboard}}, {{cursor}}), physical 0px color swatches, and full file/text/URL inspection.
/// </summary>
public sealed class QuickLookViewModel : ObservableObject
{
    private readonly ITemplateEngine _templateEngine;
    private readonly TemplateSessionMemory _templateMemory;
    private readonly Func<string, CancellationToken, Task<string?>>? _ocrLoader;
    private BitmapSource? _imageSource;
    private string _ocrText = string.Empty;
    private bool _isOcrLoading;
    private string _evaluatedBeforeCursor = string.Empty;
    private string _evaluatedAfterCursor = string.Empty;
    private bool _hasCursorAnchor;

    public QuickLookViewModel(
        ContentRecord record,
        string? libraryName,
        ITemplateEngine templateEngine,
        ThumbnailLoader thumbnailLoader,
        TemplateSessionMemory templateMemory,
        LocalizationService loc,
        string? liveClipboardText,
        string? cachedOcrText,
        ColorSwatchVisual? colorSwatch,
        Func<string, CancellationToken, Task<string?>>? ocrLoader = null)
    {
        _ = loc;
        Record = record;
        LibraryName = libraryName ?? string.Empty;
        _templateEngine = templateEngine;
        _templateMemory = templateMemory;
        LiveClipboardText = liveClipboardText ?? string.Empty;
        ColorSwatch = colorSwatch;
        _ocrLoader = ocrLoader;

        FileSubtype = record.ContentType == ContentType.File
            ? ThumbnailLoader.ClassifyFileSubtype(record.FilePath)
            : FileSubtype.Generic;

        if (record.ContentType == ContentType.File && !string.IsNullOrWhiteSpace(record.FilePath))
        {
            FileExists = File.Exists(record.FilePath);
            FileName = Path.GetFileName(record.FilePath);
            if (FileExists)
            {
                try
                {
                    var fi = new FileInfo(record.FilePath);
                    FileSizeDisplay = ThumbnailLoader.FormatFileSize(fi.Length);
                    ModifiedDisplay = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss");
                }
                catch
                {
                    FileExists = false;
                }
            }
        }
        else
        {
            FileName = record.ContentType == ContentType.Url
                ? (record.UrlValue ?? "URL")
                : $"#{record.RapidId}";
        }

        _ocrText = cachedOcrText?.Trim() ?? string.Empty;

        InitializeTemplateFields();
        RecomputeTemplatePreview();

        if (IsImageMode && FileExists && !string.IsNullOrWhiteSpace(record.FilePath))
        {
            _ = LoadImageAsync(thumbnailLoader, record.FilePath);
            if (string.IsNullOrWhiteSpace(_ocrText) && _ocrLoader is not null)
            {
                _ = LoadOcrAsync(record.FilePath);
            }
        }
    }

    public ContentRecord Record { get; }
    public string LibraryName { get; }
    public FileSubtype FileSubtype { get; }
    public string FileName { get; }
    public string? FilePath => Record.FilePath;
    public bool FileExists { get; }
    public string FileSizeDisplay { get; } = "-";
    public string ModifiedDisplay { get; } = "-";
    public string LiveClipboardText { get; }
    public bool HasLiveClipboardText => !string.IsNullOrEmpty(LiveClipboardText);
    public ColorSwatchVisual? ColorSwatch { get; }

    public string AliasBadgeText => !string.IsNullOrWhiteSpace(Record.RapidAlias)
        ? $"--{Record.RapidAlias}"
        : $"#{Record.RapidId}";

    public bool HasFilePath => Record.ContentType == ContentType.File && !string.IsNullOrWhiteSpace(Record.FilePath);
    public bool IsMissingFile => Record.ContentType == ContentType.File && !FileExists;
    public bool IsImageMode => Record.ContentType == ContentType.File && FileSubtype == FileSubtype.Image && FileExists;
    public bool IsFileMode => Record.ContentType == ContentType.File && !IsImageMode;
    public bool IsColorMode => Record.ContentType == ContentType.Text && ColorSwatch is not null;
    public bool HasTemplateMode => Record.ContentType is ContentType.Text or ContentType.Url &&
                                   !IsColorMode &&
                                   (TemplateFields.Count > 0 || HasBuiltInTemplateToken);
    public bool IsPlainTextMode => Record.ContentType is ContentType.Text or ContentType.Url &&
                                   !IsColorMode &&
                                   !HasTemplateMode;
    public bool CanDegradeLaunch => Record.ContentType == ContentType.File;

    public string TextPayload => Record.ContentType == ContentType.Url
        ? (Record.UrlValue ?? string.Empty)
        : (Record.TextValue ?? string.Empty);

    public string FooterMetaText
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(LibraryName)) parts.Add(LibraryName);
            parts.Add($"#{Record.RapidId}");
            if (Record.ContentType == ContentType.File && FileExists) parts.Add(FileSizeDisplay);
            return string.Join(" · ", parts);
        }
    }

    public ObservableCollection<QuickLookTemplateFieldViewModel> TemplateFields { get; } = [];
    public bool HasTemplateFields => TemplateFields.Count > 0;
    public bool HasBuiltInTemplateToken { get; private set; }

    public BitmapSource? ImageSource
    {
        get => _imageSource;
        private set => SetProperty(ref _imageSource, value);
    }

    public string OcrText
    {
        get => _ocrText;
        set
        {
            if (SetProperty(ref _ocrText, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasOcrText));
                OnPropertyChanged(nameof(ShowOcrEmptyState));
            }
        }
    }

    public bool IsOcrLoading
    {
        get => _isOcrLoading;
        private set
        {
            if (SetProperty(ref _isOcrLoading, value))
            {
                OnPropertyChanged(nameof(ShowOcrEmptyState));
            }
        }
    }

    public bool HasOcrText => !string.IsNullOrWhiteSpace(_ocrText);
    public bool ShowOcrEmptyState => !IsOcrLoading && !HasOcrText;

    public string EvaluatedBeforeCursor
    {
        get => _evaluatedBeforeCursor;
        private set => SetProperty(ref _evaluatedBeforeCursor, value);
    }

    public string EvaluatedAfterCursor
    {
        get => _evaluatedAfterCursor;
        private set => SetProperty(ref _evaluatedAfterCursor, value);
    }

    public bool HasCursorAnchor
    {
        get => _hasCursorAnchor;
        private set => SetProperty(ref _hasCursorAnchor, value);
    }

    public event EventHandler? LivePreviewChanged;

    public IReadOnlyDictionary<string, string> BuildTemplateValues()
    {
        var dict = new Dictionary<string, string>(TemplateFields.Count, StringComparer.Ordinal);
        foreach (var field in TemplateFields)
        {
            dict[field.Name] = field.Value;
        }
        return dict;
    }

    public void RememberCurrentTemplateValues()
    {
        if (TemplateFields.Count > 0)
        {
            _templateMemory.Remember(BuildTemplateValues());
        }
    }

    private void InitializeTemplateFields()
    {
        if (Record.ContentType is not (ContentType.Text or ContentType.Url)) return;
        var payload = TextPayload;
        if (string.IsNullOrEmpty(payload)) return;

        var specs = _templateEngine.ExtractVariableSpecs(payload);
        foreach (var spec in specs)
        {
            var remembered = _templateMemory.GetOrDefault(spec.Name);
            string initial;
            if (!string.IsNullOrEmpty(remembered))
            {
                initial = spec.HasChoices && !spec.Choices.Contains(remembered, StringComparer.Ordinal)
                    ? (spec.DefaultValue ?? spec.Choices[0])
                    : remembered;
            }
            else if (spec.DefaultValue is not null)
            {
                initial = spec.DefaultValue;
            }
            else if (spec.HasChoices)
            {
                initial = spec.Choices[0];
            }
            else
            {
                initial = string.Empty;
            }

            TemplateFields.Add(new QuickLookTemplateFieldViewModel(spec.Name, initial, spec.Choices, RecomputeTemplatePreview));
        }

        // Detect zero-popup built-in tokens ({{clipboard}}, {{cursor}}, {{date}}, {{time}}, {{datetime}}, {{uuid}})
        var probe = _templateEngine.RenderWithOutput(
            payload,
            BuildTemplateValues(),
            new TemplateBuiltInContext(LiveClipboardText));
        HasBuiltInTemplateToken = probe.HasCursorMarker || !string.Equals(probe.RenderedText, payload, StringComparison.Ordinal);
    }

    public void RecomputeTemplatePreview()
    {
        var payload = TextPayload;
        if (string.IsNullOrEmpty(payload))
        {
            EvaluatedBeforeCursor = string.Empty;
            EvaluatedAfterCursor = string.Empty;
            HasCursorAnchor = false;
            LivePreviewChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var values = BuildTemplateValues();
        var context = new TemplateBuiltInContext(LiveClipboardText);
        var rendered = _templateEngine.RenderWithOutput(payload, values, context);

        if (rendered.HasCursorMarker)
        {
            HasCursorAnchor = true;
            var splitIndex = FindUtf16IndexFromTrailingCursorSteps(rendered.RenderedText, rendered.CursorBacksteps);
            EvaluatedBeforeCursor = rendered.RenderedText[..splitIndex];
            EvaluatedAfterCursor = rendered.RenderedText[splitIndex..];
        }
        else
        {
            HasCursorAnchor = false;
            EvaluatedBeforeCursor = rendered.RenderedText;
            EvaluatedAfterCursor = string.Empty;
        }

        LivePreviewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Maps <see cref="TemplateRenderOutput.CursorBacksteps"/> (counted identically to <c>TemplateEngine.CountCursorSteps</c>:
    /// CRLF counts as 1 step and each Unicode text element counts as 1 step) back to an exact UTF-16 split index.
    /// </summary>
    private static int FindUtf16IndexFromTrailingCursorSteps(string renderedText, int backsteps)
    {
        if (string.IsNullOrEmpty(renderedText) || backsteps <= 0)
        {
            return renderedText.Length;
        }

        var elementStarts = new List<int>(renderedText.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(renderedText);
        while (enumerator.MoveNext())
        {
            var start = enumerator.ElementIndex;
            // StringInfo already keeps "\r\n" together as a single text element, matching TemplateEngine.CountCursorSteps.
            elementStarts.Add(start);
        }

        if (backsteps >= elementStarts.Count)
        {
            return 0;
        }

        return elementStarts[elementStarts.Count - backsteps];
    }

    private async Task LoadImageAsync(ThumbnailLoader loader, string path)
    {
        var bmp = await loader.LoadThumbnailAsync(path, decodePixelWidth: 0);
        if (bmp is not null)
        {
            ImageSource = bmp;
        }
    }

    private async Task LoadOcrAsync(string path)
    {
        if (_ocrLoader is null) return;
        IsOcrLoading = true;
        try
        {
            var text = await _ocrLoader(path, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(text))
            {
                OcrText = text.Trim();
            }
        }
        catch
        {
            // Keep graceful empty OCR state when unavailable.
        }
        finally
        {
            IsOcrLoading = false;
        }
    }
}
