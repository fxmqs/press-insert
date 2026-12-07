using System.Text;
using PressInsert.Core.Contracts;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace PressInsert.Win32;

/// <summary>
/// Zero-dependency offline Windows native OCR service backed by WinRT <c>Windows.Media.Ocr.OcrEngine</c>.
/// Supports Chinese and English recognition out-of-the-box on Windows 10/11 with 0 MB installer overhead,
/// automatic downscaling for oversized images, CJK inter-character space normalization, and graceful fallback
/// when no OS OCR language pack is installed.
/// </summary>
public sealed class WindowsOcrService : IOcrService
{
    private const long MaxImageFileBytes = 50L * 1024 * 1024;
    private static readonly SemaphoreSlim ConcurrencyGate = new(2, 2);

    private readonly string? _preferredLanguageTag;

    public bool IsSupported => IsAvailable();

    public WindowsOcrService(string? preferredLanguageTag = null)
    {
        _preferredLanguageTag = string.IsNullOrWhiteSpace(preferredLanguageTag)
            ? null
            : preferredLanguageTag.Trim();
    }

    /// <summary>
    /// Returns whether at least one Windows native OCR language pack is available on this machine.
    /// </summary>
    public static bool IsAvailable()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts offline OCR text from an image file using Windows native <c>Windows.Media.Ocr</c>.
    /// Returns <c>null</c> when the file is missing, unreadable, unsupported, contains no text, or no OCR language is installed.
    /// </summary>
    public async Task<string?> ExtractTextAsync(string imagePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();

        string trimmedPath = imagePath.Trim();
        if (!File.Exists(trimmedPath))
        {
            return null;
        }

        try
        {
            var fileInfo = new FileInfo(trimmedPath);
            if (fileInfo.Length <= 0 || fileInfo.Length > MaxImageFileBytes)
            {
                return null;
            }
        }
        catch
        {
            return null;
        }

        OcrEngine? engine = TryCreateEngine(_preferredLanguageTag);
        if (engine is null)
        {
            return null;
        }

        await ConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();

            await using FileStream stream = new(
                trimmedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);

            using var randomAccessStream = stream.AsRandomAccessStream();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(randomAccessStream).AsTask(ct).ConfigureAwait(false);

            uint maxDim = OcrEngine.MaxImageDimension;
            uint width = decoder.PixelWidth;
            uint height = decoder.PixelHeight;
            if (width == 0 || height == 0)
            {
                return null;
            }

            SoftwareBitmap softwareBitmap;
            if (width > maxDim || height > maxDim)
            {
                double scale = Math.Min((double)maxDim / width, (double)maxDim / height);
                uint scaledWidth = Math.Max(1u, (uint)Math.Floor(width * scale));
                uint scaledHeight = Math.Max(1u, (uint)Math.Floor(height * scale));
                var transform = new BitmapTransform
                {
                    ScaledWidth = scaledWidth,
                    ScaledHeight = scaledHeight,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                };
                softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
            }
            else
            {
                softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied).AsTask(ct).ConfigureAwait(false);
            }

            using (softwareBitmap)
            {
                ct.ThrowIfCancellationRequested();
                OcrResult result = await engine.RecognizeAsync(softwareBitmap).AsTask(ct).ConfigureAwait(false);
                if (result.Lines is null || result.Lines.Count == 0)
                {
                    return NormalizeOcrText(result.Text);
                }

                var sb = new StringBuilder();
                for (int i = 0; i < result.Lines.Count; i++)
                {
                    string? normalizedLine = NormalizeOcrText(result.Lines[i].Text);
                    if (string.IsNullOrEmpty(normalizedLine))
                    {
                        continue;
                    }
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }
                    sb.Append(normalizedLine);
                }

                return sb.Length > 0 ? sb.ToString() : null;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Non-image files, corrupt streams, or transient WIC decode errors degrade cleanly to null.
            return null;
        }
        finally
        {
            ConcurrencyGate.Release();
        }
    }

    private static OcrEngine? TryCreateEngine(string? preferredLanguageTag)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(preferredLanguageTag))
            {
                var preferred = new Language(preferredLanguageTag);
                if (OcrEngine.IsLanguageSupported(preferred))
                {
                    OcrEngine? byPreferred = OcrEngine.TryCreateFromLanguage(preferred);
                    if (byPreferred is not null)
                    {
                        return byPreferred;
                    }
                }
            }

            OcrEngine? fromProfile = OcrEngine.TryCreateFromUserProfileLanguages();
            if (fromProfile is not null)
            {
                return fromProfile;
            }

            IReadOnlyList<Language> available = OcrEngine.AvailableRecognizerLanguages;
            if (available.Count == 0)
            {
                return null;
            }

            // Prefer Simplified Chinese (also recognizes Latin/digits), then English, then first installed pack.
            Language? chosen = available.FirstOrDefault(static l => l.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase))
                ?? available.FirstOrDefault(static l => l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                ?? available.FirstOrDefault(static l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                ?? available[0];

            return OcrEngine.TryCreateFromLanguage(chosen);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Removes spurious single spaces inserted by <c>Windows.Media.Ocr</c> between adjacent CJK ideographs
    /// while preserving normal whitespace between Latin words/numbers and line breaks.
    /// </summary>
    internal static string? NormalizeOcrText(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        string trimmed = rawText.Trim();
        var sb = new StringBuilder(trimmed.Length);
        for (int i = 0; i < trimmed.Length; i++)
        {
            char ch = trimmed[i];
            if (ch == ' ' && sb.Length > 0 && i + 1 < trimmed.Length)
            {
                char prev = sb[^1];
                char next = trimmed[i + 1];
                if (IsCjkChar(prev) && IsCjkChar(next))
                {
                    continue;
                }
            }
            sb.Append(ch);
        }

        string result = sb.ToString().Trim();
        return result.Length > 0 ? result : null;
    }

    private static bool IsCjkChar(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') ||
        (ch >= '\u3400' && ch <= '\u4DBF') ||
        (ch >= '\u3000' && ch <= '\u303F') ||
        (ch >= '\u3040' && ch <= '\u30FF') ||
        (ch >= '\uFF00' && ch <= '\uFFEF');
}
