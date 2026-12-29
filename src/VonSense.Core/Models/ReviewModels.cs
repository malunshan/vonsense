namespace VonSense.Core.Models;

public enum ReviewSeverity
{
    Bug,
    Suggestion,
    Question,
    Nit
}

public sealed record ReviewComment(
    string Id,
    string RepoPath,
    string TargetKey,
    string FilePath,
    int StartLine,
    int EndLine,
    DiffSide Side,
    ReviewSeverity Severity,
    string Body,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    ReviewTextSelection? Selection = null)
{
    public ReviewCommentRange Range => new(StartLine, EndLine, Side, Selection);
}

// 行号从 1 开始。列是 UTF-16 偏移量，从 0 开始，结束列不包含在选区内。
public sealed record ReviewTextSpan(DiffSide Side, int StartLine, int StartColumn, int EndLine, int EndColumn);

// 统一视图可能同时选中删除和新增行，跨折叠区的选区也需要多个独立片段。
public sealed record ReviewTextSelection(string Text, IReadOnlyList<ReviewTextSpan> Spans);

public sealed record ReviewCommentRange(
    int StartLine, int EndLine, DiffSide Side, ReviewTextSelection? Selection = null)
{
    public ReviewCommentRange WithLines(int start, int end) =>
        start == StartLine && end == EndLine ? this : new(start, end, Side);
}

public sealed record FileReviewState(
    string RepoPath,
    string TargetKey,
    string FilePath,
    bool IsReviewed,
    DateTimeOffset UpdatedUtc);

public sealed record RecentRepoItem(
    string Path,
    string DisplayName,
    DateTimeOffset LastOpenedUtc);

public sealed record AppSettings(
    AppThemeMode Theme,
    string CodeFontFamily,
    double CodeFontSize,
    DiffLayoutMode DefaultDiffLayout,
    string CustomGitPath,
    DiffColorPaletteConfig? DiffColors = null,
    LspSettings? Lsp = null,
    AppLanguageMode Language = AppLanguageMode.System,
    bool PreindexSymbols = false,
    bool WindowsHardwareAcceleration = true,
    bool UsePreviewTabs = true)
{
    public WindowsRenderingModePreference WindowsGpuPreference { get; init; } =
        WindowsHardwareAcceleration ? WindowsRenderingModePreference.SystemDefault : WindowsRenderingModePreference.Software;

    // 旧位置构造与 with 表达式仍可用，记录相等性只比较实际偏好。
    public bool WindowsHardwareAcceleration
    {
        get => WindowsGpuPreference != WindowsRenderingModePreference.Software;
        init
        {
            if (!value) WindowsGpuPreference = WindowsRenderingModePreference.Software;
            else if (!WindowsHardwareAcceleration) WindowsGpuPreference = WindowsRenderingModePreference.SystemDefault;
        }
    }

    public DiffColorPaletteConfig EffectiveDiffColors => DiffColors ?? DiffColorPaletteConfig.DefaultSoft;

    public LspSettings EffectiveLsp => Lsp ?? LspSettings.Default;

    public static AppSettings Default => new(
        Theme: AppThemeMode.System,
        CodeFontFamily: Helpers.CodeFontHelper.BundledFamilyName,
        CodeFontSize: 13.0,
        DefaultDiffLayout: DiffLayoutMode.Split,
        CustomGitPath: string.Empty,
        DiffColors: DiffColorPaletteConfig.DefaultSoft,
        Lsp: LspSettings.Default,
        Language: AppLanguageMode.System);
}

public enum DiffColorPreset
{
    Soft,
    ColorBlindFriendly,
    HighContrast,
    Custom
}

public sealed record DiffThemeColors(
    string AddedBg,
    string AddedWordBg,
    string DeletedBg,
    string DeletedWordBg);

public sealed record DiffColorPaletteConfig(
    DiffColorPreset Preset,
    DiffThemeColors Dark,
    DiffThemeColors Light)
{
    public static DiffColorPaletteConfig DefaultSoft => new(
        DiffColorPreset.Soft,
        Dark: new("#172A21", "#244D38", "#2B1A1E", "#55262E"),
        Light: new("#EEFBF2", "#C9F0D6", "#FDF0EF", "#FAD1CE"));

    public static DiffColorPaletteConfig ColorBlindPreset => new(
        DiffColorPreset.ColorBlindFriendly,
        Dark: new("#162436", "#24466B", "#332417", "#633F1D"),
        Light: new("#EDF5FF", "#C6DFFD", "#FFF4E8", "#FADAB8"));

    public static DiffColorPaletteConfig HighContrastPreset => new(
        DiffColorPreset.HighContrast,
        Dark: new("#153425", "#266644", "#3B1C22", "#752C38"),
        Light: new("#DCFCE7", "#A7F3C0", "#FEE2E2", "#FCA5A5"));

    public static DiffColorPaletteConfig FromPreset(DiffColorPreset preset) => preset switch
    {
        DiffColorPreset.ColorBlindFriendly => ColorBlindPreset,
        DiffColorPreset.HighContrast => HighContrastPreset,
        _ => DefaultSoft
    };

    public DiffThemeColors ResolveEffective(bool isDark)
    {
        var source = Preset switch
        {
            DiffColorPreset.Soft => DefaultSoft,
            DiffColorPreset.ColorBlindFriendly => ColorBlindPreset,
            DiffColorPreset.HighContrast => HighContrastPreset,
            _ => this
        };
        return isDark ? source.Dark : source.Light;
    }
}

public sealed record LspServerConfig(
    string Command,
    string Arguments = "");

public sealed record LspSettings(
    bool Enabled,
    LspServerConfig Cpp,
    LspServerConfig CSharp,
    LspServerConfig Python,
    LspServerConfig TypeScript)
{
    public static LspSettings Default => new(
        Enabled: false,
        Cpp: new("clangd", "--background-index"),
        CSharp: new("csharp-ls", ""),
        Python: new("pyright-langserver", "--stdio"),
        TypeScript: new("typescript-language-server", "--stdio"));

    public LspServerConfig? ResolveForExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".c" or ".h" or ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hh" or ".hxx"
            or ".cppm" or ".ixx" or ".ccm" or ".cxxm" or ".mpp" => Cpp,
        ".cs" => CSharp,
        ".py" => Python,
        ".ts" or ".tsx" or ".js" or ".jsx" => TypeScript,
        _ => null
    };
}

public sealed record WindowBoundsState(
    int X,
    int Y,
    double Width,
    double Height,
    bool IsMaximized);

public enum WindowsRenderingModePreference
{
    SystemDefault,
    HighPerformanceGpu,
    PowerSavingGpu,
    Software
}
