using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed record LanguageOption(AppLanguageMode Mode, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record ThemeOption(AppThemeMode Theme, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record DiffLayoutOption(DiffLayoutMode Layout, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record DiffPresetOption(DiffColorPreset Preset, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed partial class SettingsWindowViewModel : ObservableObject, IDisposable
{
    private readonly IKeybindingService _keybindingService;
    private readonly IAppStorage _storage;
    private readonly Action<AppSettings> _applySettingsCallback;

    private AppSettings _lastSavedSettings;
    private KeybindingRowViewModel? _pendingConflictRow;
    private string? _pendingConflictGesture;
    private Func<string> _statusFactory = () => string.Empty;
    private Func<string>? _conflictMessageFactory;
    private bool _suppressPresetSync;
    private bool _suppressOptionSync;

    [ObservableProperty]
    private string _keybindingSearchQuery = string.Empty;

    [ObservableProperty]
    private bool _hasConflict;

    [ObservableProperty]
    private string _conflictMessage = string.Empty;

    [ObservableProperty]
    private LanguageOption _selectedLanguageOption = null!;

    [ObservableProperty]
    private ThemeOption _selectedThemeOption = null!;

    [ObservableProperty]
    private DiffLayoutOption _selectedDiffLayoutOption = null!;

    [ObservableProperty]
    private string _codeFontFamily;

    [ObservableProperty]
    private double _codeFontSize;

    [ObservableProperty]
    private string _customGitPath;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private DiffPresetOption _selectedDiffPresetOption = null!;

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

    [ObservableProperty]
    private int _selectedSectionIndex;

    public SettingsWindowViewModel(
        IKeybindingService keybindingService,
        IAppStorage storage,
        AppSettings currentSettings,
        Action<AppSettings> applySettingsCallback)
    {
        _keybindingService = keybindingService;
        _storage = storage;
        _applySettingsCallback = applySettingsCallback;
        _lastSavedSettings = currentSettings;

        _codeFontFamily = currentSettings.CodeFontFamily;
        _codeFontSize = currentSettings.CodeFontSize;
        _customGitPath = currentSettings.CustomGitPath;

        var palette = currentSettings.EffectiveDiffColors;
        RebuildLocalizedOptions(currentSettings.Language, currentSettings.Theme, currentSettings.DefaultDiffLayout, palette.Preset);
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
        AppLocalization.LanguageChanged += OnLanguageChanged;
    }

    public ObservableCollection<KeybindingRowViewModel> FilteredKeybindings { get; } = [];

    public IReadOnlyList<LanguageOption> LanguageOptions { get; private set; } = [];

    public IReadOnlyList<ThemeOption> ThemeOptions { get; private set; } = [];

    public IReadOnlyList<DiffLayoutOption> DiffLayoutOptions { get; private set; } = [];

    public IReadOnlyList<DiffPresetOption> DiffPresetOptions { get; private set; } = [];

    public IReadOnlyList<string> FontPresets { get; } =
    [
        "Cascadia Code, Consolas, JetBrains Mono, monospace",
        "JetBrains Mono, Cascadia Code, Consolas, monospace",
        "Consolas, monospace",
        "SF Mono, Menlo, monospace"
    ];

    partial void OnKeybindingSearchQueryChanged(string value) => ReloadKeybindings();

    partial void OnSelectedLanguageOptionChanged(LanguageOption value)
    {
        if (_suppressOptionSync || value is null)
        {
            return;
        }

        SetLocalizedStatus(() => AppLocalization.GetString("Settings_StatusLanguageChanged"));
        AppLocalization.SetLanguage(value.Mode);

        var updated = _lastSavedSettings with { Language = value.Mode };
        _lastSavedSettings = updated;
        _applySettingsCallback(updated);
        _ = PersistLanguageAsync(updated);
    }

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
            var conflictCommandId = conflict.CommandId;
            _conflictMessageFactory = () =>
            {
                var display = _keybindingService.FormatForDisplay(canonicalGesture);
                var conflictName = _keybindingService.GetAll()
                    .FirstOrDefault(d => string.Equals(d.CommandId, conflictCommandId, StringComparison.Ordinal))
                    ?.DisplayName ?? conflict.DisplayName;
                return AppLocalization.Format("Settings_ConflictMessage", display, conflictName);
            };
            ConflictMessage = _conflictMessageFactory();
            HasConflict = true;
            return;
        }

        ClearConflictState();
        _keybindingService.SetBinding(row.CommandId, canonicalGesture, clearConflict: false);
        ReloadKeybindings();
        var commandId = row.CommandId;
        SetLocalizedStatus(() => AppLocalization.Format("Settings_StatusKeybindingUpdated", ResolveCommandDisplayName(commandId, row.DisplayName)));
    }

    private void OnResetRow(KeybindingRowViewModel row)
    {
        ClearConflictState();
        _keybindingService.ResetBinding(row.CommandId);
        ReloadKeybindings();
        var commandId = row.CommandId;
        SetLocalizedStatus(() => AppLocalization.Format("Settings_StatusKeybindingReset", ResolveCommandDisplayName(commandId, row.DisplayName)));
    }

    [RelayCommand]
    private void ConfirmOverwriteConflict()
    {
        if (_pendingConflictRow is null || _pendingConflictGesture is null)
        {
            ClearConflictState();
            return;
        }

        var row = _pendingConflictRow;
        _keybindingService.SetBinding(row.CommandId, _pendingConflictGesture, clearConflict: true);
        SetLocalizedStatus(() => AppLocalization.Format("Settings_StatusKeybindingOverwritten", ResolveCommandDisplayName(row.CommandId, row.DisplayName)));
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
        SetLocalizedStatus(() => AppLocalization.GetString("Settings_StatusKeybindingsResetAll"));
    }

    [RelayCommand]
    private void SelectFontPreset(string preset)
    {
        CodeFontFamily = preset;
    }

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
        if (_suppressOptionSync || _suppressPresetSync || value is null || value.Preset == DiffColorPreset.Custom)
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

        SetLocalizedStatus(() => AppLocalization.GetString("Settings_StatusDiffResetSoft"));
    }

    [RelayCommand]
    private async Task SaveAppearanceAsync()
    {
        var updated = BuildUpdatedSettings();
        await _storage.SaveSettingsAsync(updated);
        _lastSavedSettings = updated;
        _applySettingsCallback(updated);
        SetLocalizedStatus(() => AppLocalization.GetString("Settings_StatusAppearanceSaved"));
    }

    [RelayCommand]
    private async Task SaveLspAsync()
    {
        var updated = BuildUpdatedSettings();
        await _storage.SaveSettingsAsync(updated);
        _lastSavedSettings = updated;
        _applySettingsCallback(updated);
        var enabled = updated.EffectiveLsp.Enabled;
        SetLocalizedStatus(() => AppLocalization.GetString(
            enabled ? "Settings_StatusLspSavedEnabled" : "Settings_StatusLspSavedTreeSitterOnly"));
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
        SetLocalizedStatus(() => AppLocalization.GetString("Settings_StatusLspReset"));
    }

    public void Dispose()
    {
        AppLocalization.LanguageChanged -= OnLanguageChanged;
    }

    private AppSettings BuildUpdatedSettings()
    {
        return new AppSettings(
            SelectedThemeOption?.Theme ?? _lastSavedSettings.Theme,
            string.IsNullOrWhiteSpace(CodeFontFamily) ? AppSettings.Default.CodeFontFamily : CodeFontFamily.Trim(),
            Math.Clamp(CodeFontSize, 10, 24),
            SelectedDiffLayoutOption?.Layout ?? _lastSavedSettings.DefaultDiffLayout,
            CustomGitPath.Trim(),
            BuildDiffColorConfig(),
            new LspSettings(
                LspEnabled,
                new LspServerConfig(LspCppCommand.Trim(), LspCppArgs.Trim()),
                new LspServerConfig(LspCSharpCommand.Trim(), LspCSharpArgs.Trim()),
                new LspServerConfig(LspPythonCommand.Trim(), LspPythonArgs.Trim()),
                new LspServerConfig(LspTypeScriptCommand.Trim(), LspTypeScriptArgs.Trim())),
            SelectedLanguageOption?.Mode ?? _lastSavedSettings.Language);
    }

    private async Task PersistLanguageAsync(AppSettings updated)
    {
        try
        {
            await _storage.SaveSettingsAsync(updated);
        }
        catch (Exception ex)
        {
            var errMsg = ex.Message;
            SetLocalizedStatus(() => AppLocalization.Format("Settings_StatusLanguageSaveFailed", errMsg));
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        var currentLang = SelectedLanguageOption?.Mode ?? _lastSavedSettings.Language;
        var currentTheme = SelectedThemeOption?.Theme ?? _lastSavedSettings.Theme;
        var currentLayout = SelectedDiffLayoutOption?.Layout ?? _lastSavedSettings.DefaultDiffLayout;
        var currentPreset = SelectedDiffPresetOption?.Preset ?? DiffColorPreset.Soft;

        RebuildLocalizedOptions(currentLang, currentTheme, currentLayout, currentPreset);
        ReloadKeybindings();
        StatusMessage = _statusFactory();
        if (HasConflict && _conflictMessageFactory is not null)
        {
            ConflictMessage = _conflictMessageFactory();
        }
    }

    private void RebuildLocalizedOptions(
        AppLanguageMode languageMode,
        AppThemeMode themeMode,
        DiffLayoutMode diffLayout,
        DiffColorPreset diffPreset)
    {
        _suppressOptionSync = true;
        try
        {
            LanguageOptions =
            [
                new(AppLanguageMode.System, AppLocalization.Format("Settings_LanguageSystem", AppLocalization.SystemDetectedNativeName)),
                new(AppLanguageMode.ZhCn, AppLocalization.GetString("Settings_LanguageNativeZhCn")),
                new(AppLanguageMode.EnUs, AppLocalization.GetString("Settings_LanguageNativeEnUs"))
            ];
            ThemeOptions =
            [
                new(AppThemeMode.System, AppLocalization.GetString("Settings_ThemeSystem")),
                new(AppThemeMode.Dark, AppLocalization.GetString("Settings_ThemeDark")),
                new(AppThemeMode.Light, AppLocalization.GetString("Settings_ThemeLight"))
            ];
            DiffLayoutOptions =
            [
                new(DiffLayoutMode.Split, AppLocalization.GetString("Settings_DiffLayoutSplit")),
                new(DiffLayoutMode.Unified, AppLocalization.GetString("Settings_DiffLayoutUnified"))
            ];
            DiffPresetOptions =
            [
                new(DiffColorPreset.Soft, AppLocalization.GetString("Settings_DiffPresetSoft")),
                new(DiffColorPreset.ColorBlindFriendly, AppLocalization.GetString("Settings_DiffPresetColorBlind")),
                new(DiffColorPreset.HighContrast, AppLocalization.GetString("Settings_DiffPresetHighContrast")),
                new(DiffColorPreset.Custom, AppLocalization.GetString("Settings_DiffPresetCustom"))
            ];

            OnPropertyChanged(nameof(LanguageOptions));
            OnPropertyChanged(nameof(ThemeOptions));
            OnPropertyChanged(nameof(DiffLayoutOptions));
            OnPropertyChanged(nameof(DiffPresetOptions));

            SelectedLanguageOption = LanguageOptions.FirstOrDefault(o => o.Mode == languageMode) ?? LanguageOptions[0];
            SelectedThemeOption = ThemeOptions.FirstOrDefault(o => o.Theme == themeMode) ?? ThemeOptions[0];
            SelectedDiffLayoutOption = DiffLayoutOptions.FirstOrDefault(o => o.Layout == diffLayout) ?? DiffLayoutOptions[0];
            SelectedDiffPresetOption = DiffPresetOptions.FirstOrDefault(o => o.Preset == diffPreset) ?? DiffPresetOptions[0];
        }
        finally
        {
            _suppressOptionSync = false;
        }
    }

    private void SetLocalizedStatus(Func<string> factory)
    {
        _statusFactory = factory;
        StatusMessage = factory();
    }

    private string ResolveCommandDisplayName(string commandId, string fallback) =>
        _keybindingService.GetAll()
            .FirstOrDefault(d => string.Equals(d.CommandId, commandId, StringComparison.Ordinal))
            ?.DisplayName ?? fallback;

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
            SelectedDiffPresetOption?.Preset ?? DiffColorPreset.Soft,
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
        _conflictMessageFactory = null;
        HasConflict = false;
        ConflictMessage = string.Empty;
    }

    public bool IsKeybindingsSection => SelectedSectionIndex == 0;
    public bool IsGeneralSection => SelectedSectionIndex == 1;
    public bool IsLspSection => SelectedSectionIndex == 2;

    partial void OnSelectedSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsKeybindingsSection));
        OnPropertyChanged(nameof(IsGeneralSection));
        OnPropertyChanged(nameof(IsLspSection));
    }

    [RelayCommand]
    private void SelectSection(string indexText)
    {
        if (int.TryParse(indexText, out var idx) && idx is >= 0 and <= 2)
        {
            SelectedSectionIndex = idx;
        }
    }
}
