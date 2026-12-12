using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public class ColorContrastTests
{
    [Fact]
    public void ContrastRatio_ShouldDetectLowContrastAndApproveSoftPalette()
    {
        Assert.True(ColorContrastHelper.TryParseHexRgb("#FFFFFF", out var wr, out var wg, out var wb));
        Assert.True(ColorContrastHelper.TryParseHexRgb("#000000", out var br, out var bg, out var bb));
        var bwRatio = ColorContrastHelper.ComputeContrastRatio(wr, wg, wb, br, bg, bb);
        Assert.InRange(bwRatio, 20.9, 21.1);

        // TextMate 注释绿 (#6A9955) 叠在旧版绿色词高亮 (#23593D) 上对比度过低，应触发保护回退
        Assert.False(ColorContrastHelper.IsReadable(0x6A, 0x99, 0x55, 0x23, 0x59, 0x3D, 4.0));
        // 偏红标识符 (#D16969) 叠在旧版红色词高亮 (#662933) 上对比度过低，应触发保护回退
        Assert.False(ColorContrastHelper.IsReadable(0xD1, 0x69, 0x69, 0x66, 0x29, 0x33, 4.0));

        // 柔和护眼配色 + 主前景色应具有高可读性
        var softDark = DiffColorPaletteConfig.DefaultSoft.ResolveEffective(isDark: true);
        Assert.True(ColorContrastHelper.TryParseHexRgb(softDark.AddedWordBg, out var dBgR, out var dBgG, out var dBgB));
        Assert.True(ColorContrastHelper.IsReadable(0xE6, 0xED, 0xF3, dBgR, dBgG, dBgB, 4.0));

        var softLight = DiffColorPaletteConfig.DefaultSoft.ResolveEffective(isDark: false);
        Assert.True(ColorContrastHelper.TryParseHexRgb(softLight.DeletedWordBg, out var lBgR, out var lBgG, out var lBgB));
        Assert.True(ColorContrastHelper.IsReadable(0x1F, 0x23, 0x28, lBgR, lBgG, lBgB, 4.0));
    }

    [Fact]
    public void IdentifierExtractor_ShouldExtractAtStartMidEndAndIgnoreLiterals()
    {
        const string line = "    var result = Calculate_Total(item1, 123);";

        var atStart = IdentifierExtractor.ExtractIdentifierAt(line, line.IndexOf("Calculate", StringComparison.Ordinal));
        Assert.NotNull(atStart);
        Assert.Equal("Calculate_Total", atStart!.Value.Name);

        var atMid = IdentifierExtractor.ExtractIdentifierAt(line, line.IndexOf("Total", StringComparison.Ordinal) + 2);
        Assert.NotNull(atMid);
        Assert.Equal("Calculate_Total", atMid!.Value.Name);

        var onNumber = IdentifierExtractor.ExtractIdentifierAt(line, line.IndexOf("123", StringComparison.Ordinal) + 1);
        Assert.Null(onNumber);
    }
}
