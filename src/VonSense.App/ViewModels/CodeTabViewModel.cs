using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed partial class CodeTabViewModel : ObservableObject
{
    [ObservableProperty]
    private ReviewTarget _target;

    [ObservableProperty]
    private FileChangeItem _file;

    [ObservableProperty]
    private CodeViewMode _viewMode;

    [ObservableProperty]
    private int _lineNumber = 1;

    [ObservableProperty]
    private DiffSide _side = DiffSide.Right;

    [ObservableProperty]
    private bool _isPreview;

    [ObservableProperty]
    private bool _isActive;

    public CodeTabViewModel(
        ReviewTarget target,
        FileChangeItem file,
        CodeViewMode viewMode,
        int lineNumber = 1,
        DiffSide side = DiffSide.Right,
        bool isPreview = false)
    {
        _target = target;
        _file = file;
        _viewMode = viewMode;
        _lineNumber = lineNumber;
        _side = side;
        _isPreview = isPreview;
    }

    public string Title => File.DisplayName;
    public string FullPath => File.Path;
    public string TargetDisplayTitle => Target.DisplayTitle;
    public FontStyle TabFontStyle => IsPreview ? FontStyle.Italic : FontStyle.Normal;

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(TargetDisplayTitle));
    }

    partial void OnTargetChanged(ReviewTarget value)
    {
        OnPropertyChanged(nameof(TargetDisplayTitle));
    }

    partial void OnFileChanged(FileChangeItem value)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(FullPath));
    }

    partial void OnIsPreviewChanged(bool value)
    {
        OnPropertyChanged(nameof(TabFontStyle));
    }
}
