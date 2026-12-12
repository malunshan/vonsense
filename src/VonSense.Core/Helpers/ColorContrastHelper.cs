using System.Globalization;

namespace VonSense.Core.Helpers;

/// <summary>
/// 基于 WCAG 2.1 相对亮度的文本可读性对比度计算与校验工具。
/// </summary>
public static class ColorContrastHelper
{
    public static bool TryParseHexRgb(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var s = hex.Trim();
        if (s.StartsWith('#'))
        {
            s = s[1..];
        }

        if (s.Length == 6)
        {
            return byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
                   byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
                   byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
        }

        if (s.Length == 8)
        {
            // #AARRGGBB 格式忽略 Alpha 取 RGB
            return byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
                   byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
                   byte.TryParse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
        }

        return false;
    }

    public static double ComputeRelativeLuminance(byte r, byte g, byte b)
    {
        static double Linearize(byte c)
        {
            var srgb = c / 255.0;
            return srgb <= 0.03928
                ? srgb / 12.92
                : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }

    public static double ComputeContrastRatio(
        byte fgR, byte fgG, byte fgB,
        byte bgR, byte bgG, byte bgB)
    {
        var l1 = ComputeRelativeLuminance(fgR, fgG, fgB);
        var l2 = ComputeRelativeLuminance(bgR, bgG, bgB);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public static bool IsReadable(
        byte fgR, byte fgG, byte fgB,
        byte bgR, byte bgG, byte bgB,
        double minRatio = 3.5)
    {
        return ComputeContrastRatio(fgR, fgG, fgB, bgR, bgG, bgB) >= minRatio;
    }
}
