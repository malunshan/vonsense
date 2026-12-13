using VonSense.Core.Helpers;
using Xunit;

namespace VonSense.Tests;

public sealed class CodeFontHelperTests
{
    [Theory]
    [InlineData(null, "fonts:JetBrainsMono#JetBrains Mono")]
    [InlineData("", "fonts:JetBrainsMono#JetBrains Mono")]
    [InlineData("   ", "fonts:JetBrainsMono#JetBrains Mono")]
    [InlineData("JetBrains Mono", "fonts:JetBrainsMono#JetBrains Mono")]
    [InlineData(" jetbrains mono ", "fonts:JetBrainsMono#JetBrains Mono")]
    [InlineData("Cascadia Code, Consolas, monospace", "Cascadia Code, Consolas, fonts:JetBrainsMono#JetBrains Mono, monospace")]
    [InlineData("Cascadia Code, JetBrains Mono, Consolas", "Cascadia Code, fonts:JetBrainsMono#JetBrains Mono, Consolas")]
    [InlineData("Fira Code", "Fira Code, fonts:JetBrainsMono#JetBrains Mono")]
    [InlineData("fonts:JetBrainsMono#JetBrains Mono", "fonts:JetBrainsMono#JetBrains Mono")]
    public void ResolveFontFamilySource_MapsBundledFontAndEnsuresFallback(string? input, string expected)
    {
        Assert.Equal(expected, CodeFontHelper.ResolveFontFamilySource(input));
    }

    [Fact]
    public void BuildAvailablePresets_ReturnsOnlyBundledFontWhenInstalledListEmptyOrNull()
    {
        Assert.Equal([CodeFontHelper.BundledFamilyName], CodeFontHelper.BuildAvailablePresets(null));
        Assert.Equal([CodeFontHelper.BundledFamilyName], CodeFontHelper.BuildAvailablePresets([]));
        Assert.Equal([CodeFontHelper.BundledFamilyName], CodeFontHelper.BuildAvailablePresets(["", "   ", "Arial", "Segoe UI"]));
    }

    [Fact]
    public void BuildAvailablePresets_FiltersByInstalledSystemFontsAndPreservesPriorityOrder()
    {
        var windowsPresets = CodeFontHelper.BuildAvailablePresets(["Segoe UI", "Consolas", "Arial", "Cascadia Code"]);
        Assert.Equal(["JetBrains Mono", "Cascadia Code", "Consolas"], windowsPresets);

        var unixPresets = CodeFontHelper.BuildAvailablePresets(["Helvetica", "Menlo", "DejaVu Sans Mono", "sf mono"]);
        Assert.Equal(["JetBrains Mono", "SF Mono", "Menlo", "DejaVu Sans Mono"], unixPresets);
    }

    [Fact]
    public void BuildAvailablePresets_DoesNotDuplicateBundledOrInstalledFonts()
    {
        var presets = CodeFontHelper.BuildAvailablePresets(["JetBrains Mono", "jetbrains mono", "Consolas", " CONSOLAS "]);
        Assert.Equal(["JetBrains Mono", "Consolas"], presets);
    }
}
