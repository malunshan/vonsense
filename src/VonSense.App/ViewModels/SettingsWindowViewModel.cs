using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed record DiffPresetOption(DiffColorPreset Preset, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed partial class SettingsWindowViewModel : ObservableObject
{
    private readonly IKeybindingService _keybindingService;
    private readonly IAppStorage _storage;
    private readonly Action<AppSettings> _applySettingsCallback;

    private KeybindingRowViewModel? _pendingConflictRow;
    private string? _pendingConflictGesture;

    [ObservableProperty]
    private string _keybindingSearchQuery = string.Empty;

    [ObservableProperty]
    private bool _hasConflict;

    [ObservableProperty]
    private string _conflictMessage = string.Empty;

    [ObservableProperty]
    private AppThemeMode _selectedTheme;

    [ObservableProperty]
    private string _codeFontFamily;

    [ObservableProperty]
    private double _codeFontSize;

    [ObservableProperty]
    private DiffLayoutMode _selectedDefaultDiffLayout;

    [ObservableProperty]
    private string _customGitPath;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private DiffPresetOption _selectedDiffPresetOption;

    [ObservableProperty]
    private string _darkAddedBg = string.Empty;

    [ObservableProperty]
    private string _darkAddedWordBg = string.Empty;

    [ObservableProperty]
    private string _darkDeletedBg = string.Empty;

    [ObservableProperty]
    private string _darkDeletedWordBg = string.Empty;

    [ObservableProperty]
    private string _lightAddedBg = string.Empty;

    [ObservableProperty]
    private string _lightAddedWordBg = string.Empty;

    [ObservableProperty]
    private string _lightDeletedBg = string.Empty;

    [ObservableProperty]
    private string _lightDeletedWordBg = string.Empty;

    [ObservableProperty]
    private bool _lspEnabled;

    [ObservableProperty]
    private string _lspCppCommand = "clangd";

    [ObservableProperty]
    private string _lspCppArgs = "--background-index";

    [ObservableProperty]
    private string _lspCSharpCommand = "csharp-ls";

    [ObservableProperty]
    private string _lspCSharpArgs = string.Empty;

    [ObservableProperty]
    private string _lspPythonCommand = "pyright-langserver";

    [ObservableProperty]
    private string _lspPythonArgs = "--stdio";

    [ObservableProperty]
    private string _lspTypeScriptCommand = "typescript-language-server";

    [ObservableProperty]
    private string _lspTypeScriptArgs = "--stdio";

    private bool _suppressPresetSync;

    public SettingsWindowViewModel(
        IKeybindingService keybindingService,
        IAppStorage storage,
        AppSettings currentSettings,
        Action<AppSettings> applySettingsCallback)
    {
        _keybindingService = keybindingService;
        _storage = storage;
        _applySettingsCallback = applySettingsCallback;

        _selectedTheme = currentSettings.Theme;
        _codeFontFamily = currentSettings.CodeFontFamily;
        _codeFontSize = currentSettings.CodeFontSize;
        _selectedDefaultDiffLayout = currentSettings.DefaultDiffLayout;
        _customGitPath = currentSettings.CustomGitPath;

        var palette = currentSettings.EffectiveDiffColors;
        _selectedDiffPresetOption = DiffPresetOptions.FirstOrDefault(o => o.Preset == palette.Preset)
                                    ?? DiffPresetOptions[0];
        ApplyColorStrings(palette.Dark, palette.Light);

        var lsp = currentSettings.EffectiveLsp;
        _lspEnabled = lsp.Enabled;
        _lspCppCommand = lsp.Cpp.Command;
        _lspCppArgs = lsp.Cpp.Arguments;
        _lspCSharpCommand = lsp.CSharp.Command;
        _lspCSharpArgs = lsp.CSharp.Arguments;
        _lspPythonCommand = lsp.Python.Command;
        _lspPythonArgs = lsp.Python.Arguments;
        _lspTypeScriptCommand = lsp.TypeScript.Command;
        _lspTypeScriptArgs = lsp.TypeScript.Arguments;

        ReloadKeybindings();
    }

    public ObservableCollection<KeybindingRowViewModel> FilteredKeybindings { get; } = [];

    public IReadOnlyList<AppThemeMode> ThemeModes { get; } =
        [AppThemeMode.System, AppThemeMode.Dark, AppThemeMode.Light];

    public IReadOnlyList<DiffLayoutMode> DiffLayouts { get; } =
        [DiffLayoutMode.Split, DiffLayoutMode.Unified];

    public IReadOnlyList<string> FontPresets { get; } =
    [
        "Cascadia Code, Consolas, JetBrains Mono, monospace",
        "JetBrains Mono, Cascadia Code, Consolas, monospace",
        "Consolas, monospace",
        "SF Mono, Menlo, monospace"
    ];

    partial void OnKeybindingSearchQueryChanged(string value) => ReloadKeybindings();

    public void ReloadKeybindings()
    {
        FilteredKeybindings.Clear();
        var q = KeybindingSearchQuery.Trim();

        foreach (var def in _keybindingService.GetAll())
        {
            if (!string.IsNullOrEmpty(q) &&
                !def.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !def.Category.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !def.CommandId.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredKeybindings.Add(new KeybindingRowViewModel(
                def,
                _keybindingService.FormatForDisplay(def.CurrentGesture),
                OnGestureRecorded,
                OnResetRow));
        }
    }

    private void OnGestureRecorded(KeybindingRowViewModel row, string canonicalGesture)
    {
        var conflict = _keybindingService.FindConflict(row.CommandId, canonicalGesture);
        if (conflict is not null)
        {
            _pendingConflictRow = row;
            _pendingConflictGesture = canonicalGesture;
            var display = _keybindingService.FormatForDisplay(canonicalGesture);
            ConflictMessage = $"快捷键 {display} 已被「{conflict.DisplayName}」占用，是否覆盖？";
            HasConflict = true;
            return;
        }

        ClearConflictState();
        _keybindingService.SetBinding(row.CommandId, canonicalGesture, clearConflict: false);
        ReloadKeybindings();
        StatusMessage = $"已更新「{row.DisplayName}」快捷键（立即生效）";
    }

    private void OnResetRow(KeybindingRowViewModel row)
    {
        ClearConflictState();
        _keybindingService.ResetBinding(row.CommandId);
        ReloadKeybindings();
        StatusMessage = $"已恢复「{row.DisplayName}」默认快捷键";
    }

    [RelayCommand]
    private void ConfirmOverwriteConflict()
    {
        if (_pendingConflictRow is null || _pendingConflictGesture is null)
        {
            ClearConflictState();
            return;
        }

        _keybindingService.SetBinding(_pendingConflictRow.CommandId, _pendingConflictGesture, clearConflict: true);
        StatusMessage = $"已覆盖并更新「{_pendingConflictRow.DisplayName}」快捷键（立即生效）";
        ClearConflictState();
        ReloadKeybindings();
    }

    [RelayCommand]
    private void CancelConflict()
    {
        ClearConflictState();
        ReloadKeybindings();
    }

    [RelayCommand]
    private void ResetAllKeybindings()
    {
        ClearConflictState();
        _keybindingService.ResetAll();
        ReloadKeybindings();
        StatusMessage = "已恢复全部默认快捷键";
    }

    [RelayCommand]
    private void SelectFontPreset(string preset)
    {
        CodeFontFamily = preset;
    }

    public IReadOnlyList<DiffPresetOption> DiffPresetOptions { get; } =
    [
        new(DiffColorPreset.Soft, "柔和护眼（默认）"),
        new(DiffColorPreset.ColorBlindFriendly, "色盲友好（蓝 / 橙）"),
        new(DiffColorPreset.HighContrast, "高对比清晰"),
        new(DiffColorPreset.Custom, "自定义配色")
    ];

    public IBrush PreviewDarkAddedBg => ParseSwatch(DarkAddedBg, "#172A21");
    public IBrush PreviewDarkAddedWordBg => ParseSwatch(DarkAddedWordBg, "#244D38");
    public IBrush PreviewDarkDeletedBg => ParseSwatch(DarkDeletedBg, "#2B1A1E");
    public IBrush PreviewDarkDeletedWordBg => ParseSwatch(DarkDeletedWordBg, "#55262E");
    public IBrush PreviewLightAddedBg => ParseSwatch(LightAddedBg, "#EEFBF2");
    public IBrush PreviewLightAddedWordBg => ParseSwatch(LightAddedWordBg, "#C9F0D6");
    public IBrush PreviewLightDeletedBg => ParseSwatch(LightDeletedBg, "#FDF0EF");
    public IBrush PreviewLightDeletedWordBg => ParseSwatch(LightDeletedWordBg, "#FAD1CE");

    partial void OnSelectedDiffPresetOptionChanged(DiffPresetOption value)
    {
        if (_suppressPresetSync || value.Preset == DiffColorPreset.Custom)
        {
            return;
        }

        var preset = DiffColorPaletteConfig.FromPreset(value.Preset);
        ApplyColorStrings(preset.Dark, preset.Light);
    }

    partial void OnDarkAddedBgChanged(string value) => HandleColorTextEdited(nameof(PreviewDarkAddedBg));
    partial void OnDarkAddedWordBgChanged(string value) => HandleColorTextEdited(nameof(PreviewDarkAddedWordBg));
    partial void OnDarkDeletedBgChanged(string value) => HandleColorTextEdited(nameof(PreviewDarkDeletedBg));
    partial void OnDarkDeletedWordBgChanged(string value) => HandleColorTextEdited(nameof(PreviewDarkDeletedWordBg));
    partial void OnLightAddedBgChanged(string value) => HandleColorTextEdited(nameof(PreviewLightAddedBg));
    partial void OnLightAddedWordBgChanged(string value) => HandleColorTextEdited(nameof(PreviewLightAddedWordBg));
    partial void OnLightDeletedBgChanged(string value) => HandleColorTextEdited(nameof(PreviewLightDeletedBg));
    partial void OnLightDeletedWordBgChanged(string value) => HandleColorTextEdited(nameof(PreviewLightDeletedWordBg));

    [RelayCommand]
    private void ResetDiffColorsToSoft()
    {
        _suppressPresetSync = true;
        try
        {
            SelectedDiffPresetOption = DiffPresetOptions[0];
            ApplyColorStrings(DiffColorPaletteConfig.DefaultSoft.Dark, DiffColorPaletteConfig.DefaultSoft.Light);
        }
        finally
        {
            _suppressPresetSync = false;
        }

        StatusMessage = "已重置为柔和护眼默认配色（点击保存生效）";
    }

    [RelayCommand]
    private async Task SaveAppearanceAsync()
    {
        var updated = BuildUpdatedSettings();
        await _storage.SaveSettingsAsync(updated);
        _applySettingsCallback(updated);
        StatusMessage = "外观、字体与 Diff 配色已保存并即时生效";
    }

    [RelayCommand]
    private async Task SaveLspAsync()
    {
        var updated = BuildUpdatedSettings();
        await _storage.SaveSettingsAsync(updated);
        _applySettingsCallback(updated);
        StatusMessage = updated.EffectiveLsp.Enabled
            ? "代码智能 (LSP) 设置已保存并启用"
            : "代码智能设置已保存（仅使用 Tree-sitter）";
    }

    [RelayCommand]
    private void ResetLspDefaults()
    {
        var def = LspSettings.Default;
        LspCppCommand = def.Cpp.Command;
        LspCppArgs = def.Cpp.Arguments;
        LspCSharpCommand = def.CSharp.Command;
        LspCSharpArgs = def.CSharp.Arguments;
        LspPythonCommand = def.Python.Command;
        LspPythonArgs = def.Python.Arguments;
        LspTypeScriptCommand = def.TypeScript.Command;
        LspTypeScriptArgs = def.TypeScript.Arguments;
        StatusMessage = "已重置各语言 LSP 默认命令（点击保存生效）";
    }

    private AppSettings BuildUpdatedSettings()
    {
        return new AppSettings(
            SelectedTheme,
            string.IsNullOrWhiteSpace(CodeFontFamily) ? AppSettings.Default.CodeFontFamily : CodeFontFamily.Trim(),
            Math.Clamp(CodeFontSize, 10, 24),
            SelectedDefaultDiffLayout,
            CustomGitPath.Trim(),
            BuildDiffColorConfig(),
            new LspSettings(
                LspEnabled,
                new LspServerConfig(LspCppCommand.Trim(), LspCppArgs.Trim()),
                new LspServerConfig(LspCSharpCommand.Trim(), LspCSharpArgs.Trim()),
                new LspServerConfig(LspPythonCommand.Trim(), LspPythonArgs.Trim()),
                new LspServerConfig(LspTypeScriptCommand.Trim(), LspTypeScriptArgs.Trim())));
    }

    private void ApplyColorStrings(DiffThemeColors dark, DiffThemeColors light)
    {
        _suppressPresetSync = true;
        try
        {
            DarkAddedBg = dark.AddedBg;
            DarkAddedWordBg = dark.AddedWordBg;
            DarkDeletedBg = dark.DeletedBg;
            DarkDeletedWordBg = dark.DeletedWordBg;
            LightAddedBg = light.AddedBg;
            LightAddedWordBg = light.AddedWordBg;
            LightDeletedBg = light.DeletedBg;
            LightDeletedWordBg = light.DeletedWordBg;
        }
        finally
        {
            _suppressPresetSync = false;
        }

        NotifyAllPreviewSwatches();
    }

    private void HandleColorTextEdited(string swatchProperty)
    {
        OnPropertyChanged(swatchProperty);
        if (_suppressPresetSync)
        {
            return;
        }

        _suppressPresetSync = true;
        try
        {
            SelectedDiffPresetOption = DiffPresetOptions.First(o => o.Preset == DiffColorPreset.Custom);
        }
        finally
        {
            _suppressPresetSync = false;
        }
    }

    private void NotifyAllPreviewSwatches()
    {
        OnPropertyChanged(nameof(PreviewDarkAddedBg));
        OnPropertyChanged(nameof(PreviewDarkAddedWordBg));
        OnPropertyChanged(nameof(PreviewDarkDeletedBg));
        OnPropertyChanged(nameof(PreviewDarkDeletedWordBg));
        OnPropertyChanged(nameof(PreviewLightAddedBg));
        OnPropertyChanged(nameof(PreviewLightAddedWordBg));
        OnPropertyChanged(nameof(PreviewLightDeletedBg));
        OnPropertyChanged(nameof(PreviewLightDeletedWordBg));
    }

    private DiffColorPaletteConfig BuildDiffColorConfig()
    {
        var soft = DiffColorPaletteConfig.DefaultSoft;
        return new DiffColorPaletteConfig(
            SelectedDiffPresetOption.Preset,
            new DiffThemeColors(
                NormalizeHexOrFallback(DarkAddedBg, soft.Dark.AddedBg),
                NormalizeHexOrFallback(DarkAddedWordBg, soft.Dark.AddedWordBg),
                NormalizeHexOrFallback(DarkDeletedBg, soft.Dark.DeletedBg),
                NormalizeHexOrFallback(DarkDeletedWordBg, soft.Dark.DeletedWordBg)),
            new DiffThemeColors(
                NormalizeHexOrFallback(LightAddedBg, soft.Light.AddedBg),
                NormalizeHexOrFallback(LightAddedWordBg, soft.Light.AddedWordBg),
                NormalizeHexOrFallback(LightDeletedBg, soft.Light.DeletedBg),
                NormalizeHexOrFallback(LightDeletedWordBg, soft.Light.DeletedWordBg)));
    }

    private static string NormalizeHexOrFallback(string raw, string fallback) =>
        Color.TryParse(raw.Trim(), out _) ? raw.Trim() : fallback;

    private static IBrush ParseSwatch(string raw, string fallback) =>
        Color.TryParse(raw.Trim(), out var c)
            ? new SolidColorBrush(c)
            : new SolidColorBrush(Color.Parse(fallback));

    private void ClearConflictState()
    {
        _pendingConflictRow = null;
        _pendingConflictGesture = null;
        HasConflict = false;
        ConflictMessage = string.Empty;
    }
}
