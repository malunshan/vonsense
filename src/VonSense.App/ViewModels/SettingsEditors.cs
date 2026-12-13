using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using VonSense.Core.Helpers;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed record FontPreset(string Family)
{
    public string Name => Family.Split(',')[0];
}

public sealed partial class ColorField(string labelKey, string initial, Action changed) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInvalid), nameof(Swatch))]
    private string _value = initial;

    public string Label => AppLocalization.GetString(labelKey);
    public bool IsInvalid => !Color.TryParse(Value.Trim(), out _);
    public IBrush Swatch => Color.TryParse(Value.Trim(), out var c) ? new SolidColorBrush(c) : Brushes.Transparent;
    partial void OnValueChanged(string value) => changed();
    public void RefreshLabel() => OnPropertyChanged(nameof(Label));
}

public sealed class PaletteEditor(DiffThemeColors colors, Action changed)
{
    public ColorField AddedLine { get; } = new("Settings_AddedLine", colors.AddedBg, changed);
    public ColorField AddedWord { get; } = new("Settings_AddedWord", colors.AddedWordBg, changed);
    public ColorField DeletedLine { get; } = new("Settings_DeletedLine", colors.DeletedBg, changed);
    public ColorField DeletedWord { get; } = new("Settings_DeletedWord", colors.DeletedWordBg, changed);

    public IEnumerable<ColorField> Fields => [AddedLine, AddedWord, DeletedLine, DeletedWord];

    public DiffThemeColors Colors
    {
        get => new(AddedLine.Value.Trim(), AddedWord.Value.Trim(), DeletedLine.Value.Trim(), DeletedWord.Value.Trim());
        set
        {
            AddedLine.Value = value.AddedBg;
            AddedWord.Value = value.AddedWordBg;
            DeletedLine.Value = value.DeletedBg;
            DeletedWord.Value = value.DeletedWordBg;
        }
    }
}

public sealed partial class ServerEditor(string language, LspServerConfig initial, Action changed) : ObservableObject
{
    public string Language { get; } = language;

    [ObservableProperty] private string _command = initial.Command;
    [ObservableProperty] private string _arguments = initial.Arguments;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFound), nameof(IsMissing))]
    private bool? _found;

    public bool IsFound => Found == true;
    public bool IsMissing => Found == false;

    public LspServerConfig Config
    {
        get => new(SettingsHelper.NormalizeExecutablePath(Command), (Arguments ?? string.Empty).Trim());
        set
        {
            Command = value.Command;
            Arguments = value.Arguments;
        }
    }

    partial void OnCommandChanged(string value)
    {
        Found = null;
        changed();
    }

    partial void OnArgumentsChanged(string value) => changed();

    public async Task CheckAsync()
    {
        var command = Command;
        var result = await Task.Run(() => SettingsHelper.CanLocateExecutable(command));
        if (command == Command) Found = result;
    }
}
