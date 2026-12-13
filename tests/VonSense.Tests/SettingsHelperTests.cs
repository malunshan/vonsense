using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public sealed class SettingsHelperTests
{
    private static readonly KeybindingDefinition QuickOpen =
        new("file.quickOpen", "快速打开文件", "导航", "Primary+K", "Primary+P");

    [Theory]
    [InlineData("Ctrl + P", "ctrl+p")]
    [InlineData("Cmd + P", " Cmd + p ")]
    [InlineData("Cmd + P", "primary+p")]
    [InlineData("Ctrl + P", "quickopen")]
    [InlineData("Ctrl + P", "打开文件")]
    [InlineData("Ctrl + P", "导航")]
    [InlineData("Ctrl + P", "  ")]
    public void SearchMatchesDisplayedAndCanonicalGesturesAndLocalizedMetadata(string display, string query)
    {
        Assert.True(SettingsHelper.MatchesKeybinding(QuickOpen, display, query));
    }

    [Fact]
    public void SearchDoesNotMatchReplacedDefault()
    {
        Assert.False(SettingsHelper.MatchesKeybinding(QuickOpen, "Ctrl + P", "Primary+K"));
    }

    [Fact]
    public void CheckExecutableAcceptsInstalledProgramAndRejectsMissingFilesAndArguments()
    {
        var program = Environment.ProcessPath!;
        Assert.True(SettingsHelper.CanLocateExecutable($" {program} "));
        Assert.False(SettingsHelper.CanLocateExecutable(program + " --help"));
        Assert.False(SettingsHelper.CanLocateExecutable(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.exe")));
        Assert.False(SettingsHelper.CanLocateExecutable("  "));
        Assert.False(SettingsHelper.CanLocateExecutable(Path.Combine(".", Path.GetFileName(program))));
    }
}
