namespace VonSense.Core.Helpers;

public static class CodeFontHelper
{
    public const string BundledFamilyName = "JetBrains Mono";
    public const string BundledFontUri = "fonts:JetBrainsMono#JetBrains Mono";

    /// <summary>
    /// 将用户配置的代码字体链解析为 Avalonia FontFamily 源字符串：
    /// 1. 将 JetBrains Mono 映射到内置嵌入字体 URI；
    /// 2. 确保任意配置都以内嵌等宽字体保底（插在泛型 monospace 之前），避免无系统等宽字体时退回比例字体。
    /// </summary>
    public static string ResolveFontFamilySource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return BundledFontUri;
        }

        var entries = new List<string>();
        var hasBundled = false;

        foreach (var part in raw.Split(','))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var mapped = string.Equals(trimmed, BundledFamilyName, StringComparison.OrdinalIgnoreCase)
                ? BundledFontUri
                : trimmed;

            if (string.Equals(mapped, BundledFontUri, StringComparison.OrdinalIgnoreCase))
            {
                hasBundled = true;
            }

            if (!entries.Any(e => string.Equals(e, mapped, StringComparison.OrdinalIgnoreCase)))
            {
                entries.Add(mapped);
            }
        }

        if (entries.Count == 0)
        {
            return BundledFontUri;
        }

        if (!hasBundled)
        {
            var monoIndex = entries.FindIndex(e => string.Equals(e, "monospace", StringComparison.OrdinalIgnoreCase));
            if (monoIndex >= 0)
            {
                entries.Insert(monoIndex, BundledFontUri);
            }
            else
            {
                entries.Add(BundledFontUri);
            }
        }

        return string.Join(", ", entries);
    }

    public static IReadOnlyList<string> SystemFontCandidates { get; } =
    [
        "Cascadia Code",
        "Cascadia Mono",
        "Fira Code",
        "Source Code Pro",
        "Hack",
        "IBM Plex Mono",
        "Iosevka",
        "Maple Mono",
        "Consolas",
        "SF Mono",
        "Menlo",
        "Monaco",
        "Ubuntu Mono",
        "DejaVu Sans Mono",
        "Liberation Mono",
        "Noto Sans Mono"
    ];

    /// <summary>
    /// 根据系统已安装字体集合筛选可用的代码字体预设，始终以内置的 JetBrains Mono 为第一项。
    /// </summary>
    public static IReadOnlyList<string> BuildAvailablePresets(IEnumerable<string>? installedFamilyNames)
    {
        List<string> presets = [BundledFamilyName];
        if (installedFamilyNames is null)
        {
            return presets;
        }

        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in installedFamilyNames)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            installed.Add(name.Trim());
        }

        if (installed.Count == 0)
        {
            return presets;
        }

        foreach (var candidate in SystemFontCandidates)
        {
            if (string.Equals(candidate, BundledFamilyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (installed.Contains(candidate)
                && !presets.Any(p => string.Equals(p, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                presets.Add(candidate);
            }
        }

        return presets;
    }
}
