using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VonSense.App.Services;
using VonSense.Core.Helpers;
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

public sealed record RenderingOption(WindowsRenderingModePreference Mode, string DisplayName)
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

    [ObservableProperty] private bool _preindexSymbols;
    [ObservableProperty] private RenderingOption _selectedRenderingOption = null!;
    [ObservableProperty] private bool _usePreviewTabs;
    public bool IsWindows => OperatingSystem.IsWindows();
    [ObservableProperty] private bool _lspEnabled;
    [ObservableProperty] private bool _onlyCustomized;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private bool _canUndoReset;
    [ObservableProperty] private bool _hasCustomBindings;
    [ObservableProperty] private bool _hasGeneralChanges;
    [ObservableProperty] private bool _hasEditorChanges;
    [ObservableProperty] private bool _hasLspChanges;
    [ObservableProperty] private bool _hasChanges;
    [ObservableProperty] private bool _isLightPreview;
    [ObservableProperty] private bool _hasError;
    private IReadOnlyList<KeybindingDefinition> _beforeReset = [];

    public Func<string>? GetEngineLabel { get; init; }
    public string EngineLabel => GetEngineLabel?.Invoke() ?? string.Empty;
    public FontFamily PreviewFont => CodeFontService.ParseOrDefault(CodeFontFamily);

    public PaletteEditor Dark { get; }
    public PaletteEditor Light { get; }
    public PaletteEditor Preview => IsLightPreview ? Light : Dark;
    public IBrush PreviewBackground => IsLightPreview ? Brushes.White : Brush.Parse("#141518");
    public IBrush PreviewForeground => IsLightPreview ? Brush.Parse("#141416") : Brush.Parse("#F4F4F5");
    public bool IsCustomPalette => SelectedDiffPresetOption?.Preset == DiffColorPreset.Custom;
    public IReadOnlyList<ServerEditor> Servers { get; }
    public bool NoBindings => FilteredKeybindings.Count == 0;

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
        RebuildLocalizedOptions(currentSettings.Language, currentSettings.Theme, currentSettings.DefaultDiffLayout, palette.Preset, currentSettings.WindowsGpuPreference);
        Dark = new(palette.Dark, OnColorEdited);
        Light = new(palette.Light, OnColorEdited);
        _isLightPreview = currentSettings.Theme == AppThemeMode.Light;
        var lsp = currentSettings.EffectiveLsp;
        _preindexSymbols = currentSettings.PreindexSymbols;
        _usePreviewTabs = currentSettings.UsePreviewTabs;
        _lspEnabled = lsp.Enabled;
        Servers =
        [
            new("C / C++", lsp.Cpp, RefreshChanges),
            new("C#", lsp.CSharp, RefreshChanges),
            new("Python", lsp.Python, RefreshChanges),
            new("TypeScript / JS", lsp.TypeScript, RefreshChanges)
        ];

        ReloadKeybindings();
        AppLocalization.LanguageChanged += OnLanguageChanged;
    }

    public ObservableCollection<KeybindingRowViewModel> FilteredKeybindings { get; } = [];

    public IReadOnlyList<LanguageOption> LanguageOptions { get; private set; } = [];

    public IReadOnlyList<ThemeOption> ThemeOptions { get; private set; } = [];

    public IReadOnlyList<DiffLayoutOption> DiffLayoutOptions { get; private set; } = [];

    public IReadOnlyList<DiffPresetOption> DiffPresetOptions { get; private set; } = [];

    public IReadOnlyList<FontPreset> FontPresets { get; } =
        CodeFontService.GetAvailableFontPresets().Select(static family => new FontPreset(family)).ToList();

    partial void OnKeybindingSearchQueryChanged(string value) => ReloadKeybindings();
    partial void OnOnlyCustomizedChanged(bool value) => ReloadKeybindings();
    public IReadOnlyList<RenderingOption> RenderingOptions { get; private set; } = [];
    public bool SupportsGpuPreference => Win32GraphicsHelper.SupportsGpuPreference;

    partial void OnSelectedLanguageOptionChanged(LanguageOption value)
    {
        if (_suppressOptionSync || value is null) return;
        _ = PersistLanguageAsync(_lastSavedSettings with { Language = value.Mode });
    }

    public void ReloadKeybindings()
    {
        FilteredKeybindings.Clear();
        var bindings = _keybindingService.GetAll();
        HasCustomBindings = bindings.Any(d => d.CurrentGesture != d.DefaultGesture);
        foreach (var def in bindings)
        {
            var display = _keybindingService.FormatForDisplay(def.CurrentGesture);
            if ((OnlyCustomized && def.CurrentGesture == def.DefaultGesture)
                || !SettingsHelper.MatchesKeybinding(def, display, KeybindingSearchQuery)) continue;

            FilteredKeybindings.Add(new KeybindingRowViewModel(
                def, display,
                OnGestureRecorded,
                OnResetRow));
        }
        OnPropertyChanged(nameof(NoBindings));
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
        CanUndoReset = false;
        _keybindingService.SetBinding(row.CommandId, canonicalGesture, clearConflict: false);
        ReloadKeybindings();
        var commandId = row.CommandId;
        SetLocalizedStatus(() => AppLocalization.Format("Settings_StatusKeybindingUpdated", ResolveCommandDisplayName(commandId, row.DisplayName)));
    }

    private void OnResetRow(KeybindingRowViewModel row)
    {
        ClearConflictState();
        if (_keybindingService.FindConflict(row.CommandId, row.DefaultGesture) is not null)
        {
            OnGestureRecorded(row, row.DefaultGesture);
            return;
        }
        CanUndoReset = false;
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
        CanUndoReset = false;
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
        _beforeReset = _keybindingService.GetAll().Where(d => d.CurrentGesture != d.DefaultGesture).ToList();
        CanUndoReset = _beforeReset.Count > 0;
        _keybindingService.ResetAll();
        ReloadKeybindings();
        SetLocalizedStatus(() => AppLocalization.GetString("Settings_StatusKeybindingsResetAll"));
    }

    [RelayCommand]
    private void UndoReset()
    {
        if (!CanUndoReset) return;
        foreach (var def in _beforeReset)
            _keybindingService.SetBinding(def.CommandId, def.CurrentGesture);
        CanUndoReset = false;
        ReloadKeybindings();
        SetLocalizedStatus(() => AppLocalization.GetString("Settings_Restored"));
    }

    [RelayCommand]
    private void ClearFilter()
    {
        KeybindingSearchQuery = string.Empty;
        OnlyCustomized = false;
    }

    partial void OnIsLightPreviewChanged(bool value)
    {
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(PreviewForeground));
        OnPropertyChanged(nameof(PreviewBackground));
    }

    partial void OnSelectedDiffPresetOptionChanged(DiffPresetOption value)
    {
        OnPropertyChanged(nameof(IsCustomPalette));
        if (_suppressOptionSync || value is null) return;
        if (value.Preset != DiffColorPreset.Custom)
        {
            var preset = DiffColorPaletteConfig.FromPreset(value.Preset);
            _suppressPresetSync = true;
            Dark.Colors = preset.Dark;
            Light.Colors = preset.Light;
            _suppressPresetSync = false;
        }
        RefreshChanges();
    }

    private void OnColorEdited()
    {
        if (_suppressPresetSync) return;
        if (!IsCustomPalette) SelectedDiffPresetOption = DiffPresetOptions.First(o => o.Preset == DiffColorPreset.Custom);
        RefreshChanges();
    }

    partial void OnSelectedThemeOptionChanged(ThemeOption value) => RefreshChanges();
    partial void OnSelectedDiffLayoutOptionChanged(DiffLayoutOption value) => RefreshChanges();
    partial void OnCustomGitPathChanged(string value) => RefreshChanges();
    partial void OnCodeFontFamilyChanged(string value)
    {
        OnPropertyChanged(nameof(PreviewFont));
        RefreshChanges();
    }
    partial void OnCodeFontSizeChanged(double value) => RefreshChanges();
    partial void OnPreindexSymbolsChanged(bool value) => RefreshChanges();
    partial void OnSelectedRenderingOptionChanged(RenderingOption value) => RefreshChanges();
    partial void OnUsePreviewTabsChanged(bool value) => RefreshChanges();
    partial void OnLspEnabledChanged(bool value) => RefreshChanges();

    private void RefreshChanges()
    {
        if (_suppressOptionSync) return;
        var draft = BuildUpdatedSettings();
        var saved = _lastSavedSettings;
        HasGeneralChanges = draft.Theme != saved.Theme || draft.DefaultDiffLayout != saved.DefaultDiffLayout
            || draft.CustomGitPath != saved.CustomGitPath
            || draft.WindowsGpuPreference != saved.WindowsGpuPreference
            || draft.UsePreviewTabs != saved.UsePreviewTabs;
        HasEditorChanges = draft.CodeFontFamily != saved.CodeFontFamily || draft.CodeFontSize != saved.CodeFontSize
            || draft.EffectiveDiffColors != saved.EffectiveDiffColors;
        HasLspChanges = draft.EffectiveLsp != saved.EffectiveLsp || draft.PreindexSymbols != saved.PreindexSymbols;
        HasChanges = HasGeneralChanges || HasEditorChanges || HasLspChanges;
        SetLocalizedStatus(() => HasChanges ? AppLocalization.GetString("Settings_Unsaved") : string.Empty);
    }

    [RelayCommand]
    private void ResetDiffColorsToSoft() => SelectedDiffPresetOption = DiffPresetOptions[0];

    [RelayCommand]
    private void ResetLspDefaults()
    {
        var def = LspSettings.Default;
        Servers[0].Config = def.Cpp;
        Servers[1].Config = def.CSharp;
        Servers[2].Config = def.Python;
        Servers[3].Config = def.TypeScript;
    }

    [RelayCommand]
    private async Task CheckServersAsync() => await Task.WhenAll(Servers.Select(server => server.CheckAsync()));

    [RelayCommand]
    private async Task CheckGitAsync()
    {
        var path = CustomGitPath;
        var found = await Task.Run(() => SettingsHelper.CanLocateExecutable(string.IsNullOrWhiteSpace(path) ? "git" : path));
        if (path == CustomGitPath)
            SetLocalizedStatus(() => AppLocalization.GetString(found ? "Settings_GitFound" : "Settings_GitMissing"), !found);
    }

    public async Task<bool> SaveAllAsync()
    {
        if (IsSaving) return false;
        if (Dark.Fields.Concat(Light.Fields).FirstOrDefault(f => f.IsInvalid) is { } invalid)
        {
            SelectedSectionIndex = 1;
            IsLightPreview = Light.Fields.Contains(invalid);
            SetLocalizedStatus(() => AppLocalization.GetString("Settings_InvalidColor"), true);
            return false;
        }

        try
        {
            IsSaving = true;
            var updated = BuildUpdatedSettings();
            var renderingChanged = updated.WindowsGpuPreference != _lastSavedSettings.WindowsGpuPreference;
            FontFamily.Parse(updated.CodeFontFamily);
            CodeFontService.Parse(updated.CodeFontFamily);
            await _storage.SaveSettingsAsync(updated);
            _applySettingsCallback(updated);
            OnPropertyChanged(nameof(EngineLabel));
            _lastSavedSettings = updated;
            RefreshChanges();
            SetLocalizedStatus(() => AppLocalization.GetString(renderingChanged ? "Settings_RenderingSaved" : "Settings_AllSaved"));
            return true;
        }
        catch (Exception ex)
        {
            SetLocalizedStatus(() => AppLocalization.Format("Settings_SaveFailed", ex.Message), true);
            return false;
        }
        finally
        {
            IsSaving = false;
        }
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
            SettingsHelper.NormalizeExecutablePath(CustomGitPath),
            new DiffColorPaletteConfig(SelectedDiffPresetOption?.Preset ?? DiffColorPreset.Soft, Dark.Colors, Light.Colors),
            new LspSettings(LspEnabled, Servers[0].Config, Servers[1].Config, Servers[2].Config, Servers[3].Config),
            _lastSavedSettings.Language, PreindexSymbols, UsePreviewTabs: UsePreviewTabs)
        {
            WindowsGpuPreference = GetRenderingPreference()
        };
    }

    private WindowsRenderingModePreference GetRenderingPreference()
    {
        var saved = _lastSavedSettings.WindowsGpuPreference;
        if (!IsWindows || SelectedRenderingOption is null) return saved;
        // 非 x64 仅显示默认和软件两档，保存其他设置时保留原来的 GPU 偏好。
        if (!SupportsGpuPreference && SelectedRenderingOption.Mode == WindowsRenderingModePreference.SystemDefault &&
            saved != WindowsRenderingModePreference.Software) return saved;
        return SelectedRenderingOption.Mode;
    }

    private async Task PersistLanguageAsync(AppSettings updated)
    {
        try
        {
            IsSaving = true;
            AppLocalization.SetLanguage(updated.Language);
            await _storage.SaveSettingsAsync(updated);
            _lastSavedSettings = updated;
            _applySettingsCallback(updated);
            OnPropertyChanged(nameof(EngineLabel));
            SetLocalizedStatus(() => AppLocalization.GetString("Settings_StatusLanguageChanged"));
        }
        catch (Exception ex)
        {
            _suppressOptionSync = true;
            SelectedLanguageOption = LanguageOptions.First(o => o.Mode == _lastSavedSettings.Language);
            _suppressOptionSync = false;
            AppLocalization.SetLanguage(_lastSavedSettings.Language);
            SetLocalizedStatus(() => AppLocalization.Format("Settings_StatusLanguageSaveFailed", ex.Message), true);
        }
        finally
        {
            IsSaving = false;
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        var currentLang = SelectedLanguageOption?.Mode ?? _lastSavedSettings.Language;
        var currentTheme = SelectedThemeOption?.Theme ?? _lastSavedSettings.Theme;
        var currentLayout = SelectedDiffLayoutOption?.Layout ?? _lastSavedSettings.DefaultDiffLayout;
        var currentPreset = SelectedDiffPresetOption?.Preset ?? DiffColorPreset.Soft;

        RebuildLocalizedOptions(currentLang, currentTheme, currentLayout, currentPreset, GetRenderingPreference());
        ReloadKeybindings();
        foreach (var field in Dark.Fields.Concat(Light.Fields)) field.RefreshLabel();
        OnPropertyChanged(nameof(EngineLabel));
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
        DiffColorPreset diffPreset,
        WindowsRenderingModePreference renderingMode)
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

            var rendering = new List<RenderingOption>
            {
                new(WindowsRenderingModePreference.SystemDefault, AppLocalization.GetString("Settings_RenderingDefault"))
            };
            if (SupportsGpuPreference)
            {
                rendering.Add(new(WindowsRenderingModePreference.HighPerformanceGpu, AppLocalization.GetString("Settings_RenderingHighPerformance")));
                rendering.Add(new(WindowsRenderingModePreference.PowerSavingGpu, AppLocalization.GetString("Settings_RenderingPowerSaving")));
            }
            rendering.Add(new(WindowsRenderingModePreference.Software, AppLocalization.GetString("Settings_RenderingSoftware")));
            RenderingOptions = rendering;
            OnPropertyChanged(nameof(RenderingOptions));
            SelectedRenderingOption = RenderingOptions.FirstOrDefault(o => o.Mode == renderingMode) ?? RenderingOptions[0];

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

    private void SetLocalizedStatus(Func<string> factory, bool error = false)
    {
        HasError = error;
        _statusFactory = factory;
        StatusMessage = factory();
    }

    private string ResolveCommandDisplayName(string commandId, string fallback) =>
        _keybindingService.GetAll()
            .FirstOrDefault(d => string.Equals(d.CommandId, commandId, StringComparison.Ordinal))
            ?.DisplayName ?? fallback;

    private void ClearConflictState()
    {
        _pendingConflictRow = null;
        _pendingConflictGesture = null;
        _conflictMessageFactory = null;
        HasConflict = false;
        ConflictMessage = string.Empty;
    }

    public bool IsGeneralSection => SelectedSectionIndex == 0;
    public bool IsEditorSection => SelectedSectionIndex == 1;
    public bool IsKeybindingsSection => SelectedSectionIndex == 2;
    public bool IsLspSection => SelectedSectionIndex == 3;

    partial void OnSelectedSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsKeybindingsSection));
        OnPropertyChanged(nameof(IsGeneralSection));
        OnPropertyChanged(nameof(IsEditorSection));
        OnPropertyChanged(nameof(IsLspSection));
    }

    [RelayCommand]
    private void SelectSection(string indexText)
    {
        if (int.TryParse(indexText, out var idx) && idx is >= 0 and <= 3)
        {
            SelectedSectionIndex = idx;
        }
    }
}
