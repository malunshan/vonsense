using Avalonia.Media;
using Avalonia.Media.Fonts;
using VonSense.Core.Helpers;

namespace VonSense.App.Services;

public sealed class JetBrainsMonoFontCollection() : EmbeddedFontCollection(
    new Uri("fonts:JetBrainsMono", UriKind.Absolute),
    new Uri("avares://VonSense.App/Assets/Fonts", UriKind.Absolute));

public static class CodeFontService
{
    public static FontFamily BundledFontFamily { get; } = FontFamily.Parse(CodeFontHelper.BundledFontUri);

    public static FontFamily Parse(string? raw) =>
        FontFamily.Parse(CodeFontHelper.ResolveFontFamilySource(raw));

    public static FontFamily ParseOrDefault(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return BundledFontFamily;
        }

        try
        {
            return Parse(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return BundledFontFamily;
        }
    }

    public static IReadOnlyList<string> GetAvailableFontPresets()
    {
        try
        {
            var installed = FontManager.Current.SystemFonts.Select(static font => font.Name);
            return CodeFontHelper.BuildAvailablePresets(installed);
        }
        catch
        {
            return CodeFontHelper.BuildAvailablePresets(null);
        }
    }
}
