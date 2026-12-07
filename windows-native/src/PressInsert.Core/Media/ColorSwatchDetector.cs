using System.Globalization;
using System.Text.RegularExpressions;
using PressInsert.Core.Contracts;

namespace PressInsert.Core.Media;

/// <summary>
/// Zero-dependency detector for pure CSS HEX (<c>#RGB</c>, <c>#RGBA</c>, <c>#RRGGBB</c>, <c>#RRGGBBAA</c>)
/// and <c>rgb(r, g, b)</c> / <c>rgba(r, g, b, a)</c> color snippets.
/// </summary>
public static partial class ColorSwatchDetector
{
    public static bool TryDetect(string? text, out DetectedColorSwatch swatch)
    {
        swatch = null!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.Length is < 4 or > 48 || trimmed.IndexOfAny(['\r', '\n']) >= 0)
        {
            return false;
        }

        if (trimmed[0] == '#')
        {
            return TryParseHex(trimmed, out swatch);
        }

        if (trimmed.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseRgb(trimmed, out swatch);
        }

        return false;
    }

    private static bool TryParseHex(string raw, out DetectedColorSwatch swatch)
    {
        swatch = null!;
        var digits = raw.AsSpan(1);
        byte r, g, b, a = 255;

        switch (digits.Length)
        {
            case 3:
                if (!TryParseNibble(digits[0], out var r3) ||
                    !TryParseNibble(digits[1], out var g3) ||
                    !TryParseNibble(digits[2], out var b3))
                {
                    return false;
                }

                r = (byte)((r3 << 4) | r3);
                g = (byte)((g3 << 4) | g3);
                b = (byte)((b3 << 4) | b3);
                break;

            case 4:
                if (!TryParseNibble(digits[0], out var r4) ||
                    !TryParseNibble(digits[1], out var g4) ||
                    !TryParseNibble(digits[2], out var b4) ||
                    !TryParseNibble(digits[3], out var a4))
                {
                    return false;
                }

                r = (byte)((r4 << 4) | r4);
                g = (byte)((g4 << 4) | g4);
                b = (byte)((b4 << 4) | b4);
                a = (byte)((a4 << 4) | a4);
                break;

            case 6:
                if (!TryParseByte(digits[0..2], out r) ||
                    !TryParseByte(digits[2..4], out g) ||
                    !TryParseByte(digits[4..6], out b))
                {
                    return false;
                }

                break;

            case 8:
                if (!TryParseByte(digits[0..2], out r) ||
                    !TryParseByte(digits[2..4], out g) ||
                    !TryParseByte(digits[4..6], out b) ||
                    !TryParseByte(digits[6..8], out a))
                {
                    return false;
                }

                break;

            default:
                return false;
        }

        var normalized = FormatNormalizedHex(r, g, b, a);
        swatch = new DetectedColorSwatch(raw, normalized, r, g, b, a);
        return true;
    }

    private static bool TryParseRgb(string raw, out DetectedColorSwatch swatch)
    {
        swatch = null!;
        var match = RgbRegex().Match(raw);
        if (!match.Success)
        {
            return false;
        }

        var hasAlphaKeyword = match.Groups["fn"].Value.Equals("rgba", StringComparison.OrdinalIgnoreCase);
        var alphaGroup = match.Groups["a"];
        if (hasAlphaKeyword && !alphaGroup.Success)
        {
            return false;
        }

        if (!byte.TryParse(match.Groups["r"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(match.Groups["g"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(match.Groups["b"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var b))
        {
            return false;
        }

        byte a = 255;
        if (alphaGroup.Success)
        {
            var alphaText = alphaGroup.Value.Trim();
            if (alphaText.EndsWith('%'))
            {
                if (!decimal.TryParse(alphaText[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var pct) ||
                    pct < 0m || pct > 100m)
                {
                    return false;
                }

                a = (byte)Math.Round(pct * 255m / 100m, MidpointRounding.AwayFromZero);
            }
            else
            {
                if (!decimal.TryParse(alphaText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var alphaDecimal) ||
                    alphaDecimal < 0m || alphaDecimal > 1m)
                {
                    return false;
                }

                a = (byte)Math.Round(alphaDecimal * 255m, MidpointRounding.AwayFromZero);
            }
        }

        var normalized = FormatNormalizedHex(r, g, b, a);
        swatch = new DetectedColorSwatch(raw, normalized, r, g, b, a);
        return true;
    }

    private static string FormatNormalizedHex(byte r, byte g, byte b, byte a) =>
        a == 255
            ? $"#{r:X2}{g:X2}{b:X2}"
            : $"#{r:X2}{g:X2}{b:X2}{a:X2}";

    private static bool TryParseNibble(char ch, out int value)
    {
        if (ch is >= '0' and <= '9')
        {
            value = ch - '0';
            return true;
        }

        if (ch is >= 'a' and <= 'f')
        {
            value = 10 + (ch - 'a');
            return true;
        }

        if (ch is >= 'A' and <= 'F')
        {
            value = 10 + (ch - 'A');
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryParseByte(ReadOnlySpan<char> span, out byte value)
    {
        if (span.Length == 2 && TryParseNibble(span[0], out var hi) && TryParseNibble(span[1], out var lo))
        {
            value = (byte)((hi << 4) | lo);
            return true;
        }

        value = 0;
        return false;
    }

    [GeneratedRegex(@"^(?<fn>rgba?)\(\s*(?<r>\d{1,3})\s*,\s*(?<g>\d{1,3})\s*,\s*(?<b>\d{1,3})(?:\s*,\s*(?<a>(?:\d+(?:\.\d+)?|\.\d+)%?))?\s*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RgbRegex();
}
