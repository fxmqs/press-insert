using PressInsert.Core.Contracts;
using PressInsert.Win32.Interop;
using Xunit;

namespace PressInsert.Win32.Tests;

public sealed class WindowsOcrServiceTests
{
    [Fact]
    public void NormalizeOcrText_CollapsesSpuriousCjkSpacesWhilePreservingLatinSpaces()
    {
        Assert.Equal("PressInsert 2026 测试", WindowsOcrService.NormalizeOcrText("PressInsert 2026 测 试"));
        Assert.Equal("中文识别结果\nHello World", WindowsOcrService.NormalizeOcrText("  中 文 识 别 结 果\nHello World  "));
        Assert.Null(WindowsOcrService.NormalizeOcrText("   "));
        Assert.Null(WindowsOcrService.NormalizeOcrText(null));
    }

    [Fact]
    public async Task ExtractTextAsync_HandlesMissingCorruptAndValidPngGracefully()
    {
        IOcrService ocr = new WindowsOcrService();
        Assert.Equal(WindowsOcrService.IsAvailable(), ocr.IsSupported);

        Assert.Null(await ocr.ExtractTextAsync(string.Empty));
        Assert.Null(await ocr.ExtractTextAsync(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.png")));

        string corruptFile = Path.Combine(Path.GetTempPath(), $"pi-ocr-corrupt-{Guid.NewGuid():N}.png");
        string blankPngFile = Path.Combine(Path.GetTempPath(), $"pi-ocr-blank-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllTextAsync(corruptFile, "not a valid png image");
            Assert.Null(await ocr.ExtractTextAsync(corruptFile));

            // Valid 32x32 blank PNG should decode cleanly via WIC and return null (no text) without throwing.
            byte[] dib = ClipboardEngineTests.BuildTest32BppDib(32, 32);
            byte[]? png = DibPngEncoder.TryConvertDibToPng(dib);
            Assert.NotNull(png);
            await File.WriteAllBytesAsync(blankPngFile, png!);

            string? blankResult = await ocr.ExtractTextAsync(blankPngFile);
            Assert.Null(blankResult);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ocr.ExtractTextAsync(blankPngFile, cts.Token));
        }
        finally
        {
            if (File.Exists(corruptFile)) File.Delete(corruptFile);
            if (File.Exists(blankPngFile)) File.Delete(blankPngFile);
        }
    }
}
