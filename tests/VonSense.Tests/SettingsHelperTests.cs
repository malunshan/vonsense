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

    [Fact]
    public void CheckExecutableAcceptsQuotedPathAndRejectsQuotedArguments()
    {
        var program = Environment.ProcessPath!;
        Assert.True(SettingsHelper.CanLocateExecutable($" \"{program}\" "));
        Assert.False(SettingsHelper.CanLocateExecutable($"\"{program}\" --help"));
        Assert.False(SettingsHelper.CanLocateExecutable($"\"{program}\" \"arg\""));
    }

    [Fact]
    public void WindowsCheckExecutableSupportsCmdBatDottedNamesAndSearchPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "VonSense_ExeTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var tsCmd = Path.Combine(tempDir, "ts-lsp.cmd");
            var pyBat = Path.Combine(tempDir, "py-lsp.bat");
            var pyDottedExe = Path.Combine(tempDir, "python3.12.exe");
            var readmeTxt = Path.Combine(tempDir, "readme.txt");
            File.WriteAllText(tsCmd, "@echo off\r\n");
            File.WriteAllText(pyBat, "@echo off\r\n");
            File.WriteAllText(pyDottedExe, string.Empty);
            File.WriteAllText(readmeTxt, "not executable");

            Assert.True(SettingsHelper.CanLocateExecutable(tsCmd));
            Assert.True(SettingsHelper.CanLocateExecutable(pyBat));
            Assert.True(SettingsHelper.CanLocateExecutable(Path.Combine(tempDir, "ts-lsp")));
            Assert.True(SettingsHelper.CanLocateExecutable(Path.Combine(tempDir, "py-lsp")));
            Assert.True(SettingsHelper.CanLocateExecutable(Path.Combine(tempDir, "python3.12")));
            Assert.False(SettingsHelper.CanLocateExecutable(readmeTxt));

            Assert.Equal(tsCmd, SettingsHelper.LocateExecutable("ts-lsp", tempDir));
            Assert.Equal(pyDottedExe, SettingsHelper.LocateExecutable("python3.12", tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
