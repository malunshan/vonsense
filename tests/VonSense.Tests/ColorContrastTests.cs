using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public class ColorContrastTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReviewBadgesHaveReadableTextInBothThemes(bool dark)
    {
        foreach (var severity in Enum.GetValues<ReviewSeverity>())
        {
            var (background, foreground) = ColorContrastHelper.ReviewBadge(severity, dark);
            Assert.True(ColorContrastHelper.TryParseHexRgb(background, out var br, out var bg, out var bb));
            Assert.True(ColorContrastHelper.TryParseHexRgb(foreground, out var fr, out var fg, out var fb));
            var ratio = ColorContrastHelper.ComputeContrastRatio(fr, fg, fb, br, bg, bb);
            Assert.True(ratio >= 4.5, $"{severity}: {ratio:F2}");
        }
    }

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

    [Fact]
    public void CodexMonochromePalette_ShouldMeetWcagContrastInDarkAndLightThemes()
    {
        static void AssertContrastAtLeast(string fgHex, string bgHex, double minRatio)
        {
            Assert.True(ColorContrastHelper.TryParseHexRgb(fgHex, out var fr, out var fg, out var fb));
            Assert.True(ColorContrastHelper.TryParseHexRgb(bgHex, out var br, out var bg, out var bb));
            var ratio = ColorContrastHelper.ComputeContrastRatio(fr, fg, fb, br, bg, bb);
            Assert.True(ratio >= minRatio, $"Contrast between {fgHex} and {bgHex} was {ratio:F2}, expected >= {minRatio:F2}.");
        }

        // Dark 模式：主文字在画布、卡片、激活胶囊上高可读；反相主按钮高对比
        AssertContrastAtLeast("#F4F4F5", "#141518", 14.0);
        AssertContrastAtLeast("#F4F4F5", "#1B1D22", 12.0);
        AssertContrastAtLeast("#F4F4F5", "#262932", 10.0);
        AssertContrastAtLeast("#0B0B0D", "#F4F4F5", 15.0);

        // Light 模式：主文字在画布、卡片、激活胶囊上高可读；反相主按钮高对比
        AssertContrastAtLeast("#141416", "#FFFFFF", 15.0);
        AssertContrastAtLeast("#141416", "#F4F4F5", 14.0);
        AssertContrastAtLeast("#FFFFFF", "#141416", 15.0);

        // Codex 新主前景色在默认柔和 Diff 词高亮背景上保持高可读性
        var softDark = DiffColorPaletteConfig.DefaultSoft.ResolveEffective(isDark: true);
        AssertContrastAtLeast("#F4F4F5", softDark.AddedWordBg, 4.5);
        AssertContrastAtLeast("#F4F4F5", softDark.DeletedWordBg, 4.5);

        var softLight = DiffColorPaletteConfig.DefaultSoft.ResolveEffective(isDark: false);
        AssertContrastAtLeast("#141416", softLight.AddedWordBg, 4.5);
        AssertContrastAtLeast("#141416", softLight.DeletedWordBg, 4.5);
    }

    [Fact]
    public void RealSignalBrushesContrast()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName,"VonSense.sln"))) dir = dir.Parent;
        var xml = System.Xml.Linq.XDocument.Load(Path.Combine(dir!.FullName,"src/VonSense.App/Styles/VonSenseTheme.axaml"));
        var themes = xml.Descendants().Where(x => x.Name.LocalName == "ResourceDictionary" && x.Attributes().Any(a => a.Value is "Light" or "Dark")).ToArray();
        Assert.Equal(2,themes.Length);
        foreach (var t in themes)
        {
            var colors = t.Elements().Where(x => x.Name.LocalName == "SolidColorBrush")
                .ToDictionary(x => x.Attributes().First(a => a.Name.LocalName == "Key").Value,x => x.Value);
            var icons = colors.Where(p => p.Key.StartsWith("Signal")).ToArray();
            Assert.Equal(5,icons.Length);
            foreach (var icon in icons)
            foreach (var bg in colors.Where(p => p.Key.StartsWith("Bg")))
            {
                Assert.True(ColorContrastHelper.TryParseHexRgb(icon.Value,out var r,out var g,out var b));
                Assert.True(ColorContrastHelper.TryParseHexRgb(bg.Value,out var x,out var y,out var z));
                Assert.True(ColorContrastHelper.ComputeContrastRatio(r,g,b,x,y,z) >= 5.4);
            }
        }
    }
}
