using System.Windows.Input;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using VonSense.Core.Models;

namespace VonSense.App.ViewModels;

public sealed partial class FileChangeItemViewModel : ObservableObject
{
    private readonly Func<FileChangeItemViewModel, bool, Task>? _onReviewedToggled;
    private bool _suppressNotify;

    public FileChangeItemViewModel(
        FileChangeItem model,
        ICommand? primaryActionCommand,
        ICommand? discardCommand,
        bool isReviewed = false,
        Func<FileChangeItemViewModel, bool, Task>? onReviewedToggled = null)
    {
        Model = model;
        PrimaryActionCommand = primaryActionCommand;
        DiscardCommand = discardCommand;
        _isReviewed = isReviewed;
        _onReviewedToggled = onReviewedToggled;
    }

    public FileChangeItem Model { get; }
    public string Path => Model.Path;
    public string DisplayName => Model.DisplayName;
    public string DirectoryPath => Model.DirectoryPath;
    public string StatusBadge => Model.StatusBadge;
    public bool IsStaged => Model.IsStaged;
    public bool CanDiscard => !Model.IsStaged;
    public string PrimaryActionLabel => Model.IsStaged ? "−" : "+";
    public string PrimaryActionTip => Model.IsStaged ? "取消暂存" : "暂存文件";

    [ObservableProperty]
    private bool _isReviewed;

    public void SetReviewedSilently(bool value)
    {
        _suppressNotify = true;
        try
        {
            IsReviewed = value;
        }
        finally
        {
            _suppressNotify = false;
        }
    }

    partial void OnIsReviewedChanged(bool value)
    {
        if (!_suppressNotify && _onReviewedToggled is not null)
        {
            _ = _onReviewedToggled(this, value);
        }
    }

    public string StatSummary
    {
        get
        {
            if (Model.Additions == 0 && Model.Deletions == 0)
            {
                return string.Empty;
            }

            return $"+{Model.Additions} -{Model.Deletions}";
        }
    }

    public ICommand? PrimaryActionCommand { get; }
    public ICommand? DiscardCommand { get; }
}

public sealed class CommitItemViewModel(GitCommit model)
{
    public GitCommit Model { get; } = model;
    public string Sha => Model.Sha;
    public string ShortSha => Model.ShortSha;
    public string Subject => Model.Subject;
    public string AuthorName => Model.AuthorName;
    public string RelativeDate => FormatRelative(Model.AuthorDate);
    public string DecorationsText => Model.Decorations.Count > 0 ? string.Join(", ", Model.Decorations) : string.Empty;
    public bool HasDecorations => Model.Decorations.Count > 0;
    public Thickness LaneMargin => new(Math.Min(4, Model.GraphColumn) * 12.0, 0, 0, 0);

    private static string FormatRelative(DateTimeOffset dt)
    {
        var span = DateTimeOffset.Now - dt;
        if (span.TotalMinutes < 1) return "刚刚";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes}分钟前";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours}小时前";
        if (span.TotalDays < 30) return $"{(int)span.TotalDays}天前";
        return dt.LocalDateTime.ToString("yyyy-MM-dd");
    }
}

public sealed partial class KeybindingRowViewModel : ObservableObject
{
    public KeybindingRowViewModel(
        KeybindingDefinition definition,
        string displayGesture,
        Action<KeybindingRowViewModel, string> onRecorded,
        Action<KeybindingRowViewModel> onReset)
    {
        CommandId = definition.CommandId;
        DisplayName = definition.DisplayName;
        Category = definition.Category;
        DefaultGesture = definition.DefaultGesture;
        _currentGesture = definition.CurrentGesture;
        _displayGesture = displayGesture;
        _onRecorded = onRecorded;
        _onReset = onReset;
    }

    private readonly Action<KeybindingRowViewModel, string> _onRecorded;
    private readonly Action<KeybindingRowViewModel> _onReset;

    public string CommandId { get; }
    public string DisplayName { get; }
    public string Category { get; }
    public string DefaultGesture { get; }

    [ObservableProperty]
    private string _currentGesture;

    [ObservableProperty]
    private string _displayGesture;

    public bool IsCustomized => !string.Equals(CurrentGesture, DefaultGesture, StringComparison.OrdinalIgnoreCase);

    public void SubmitGesture(string canonicalGesture) => _onRecorded(this, canonicalGesture);
    public void RequestReset() => _onReset(this);

    partial void OnCurrentGestureChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomized));
    }
}

public sealed class ReviewCommentItemViewModel(ReviewComment model)
{
    public ReviewComment Model { get; } = model;
    public string Id => Model.Id;
    public string FilePath => Model.FilePath;
    public string FileName => System.IO.Path.GetFileName(Model.FilePath);
    public string Body => Model.Body;
    public string LineRangeText => Model.StartLine == Model.EndLine
        ? $"L{Model.StartLine}"
        : $"L{Model.StartLine}-L{Model.EndLine}";

    public string SeverityLabel => Model.Severity switch
    {
        ReviewSeverity.Bug => "Bug",
        ReviewSeverity.Suggestion => "建议",
        ReviewSeverity.Question => "疑问",
        ReviewSeverity.Nit => "细节",
        _ => "建议"
    };

    public Avalonia.Media.IBrush SeverityBrush => Model.Severity switch
    {
        ReviewSeverity.Bug => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#EF5350")),
        ReviewSeverity.Suggestion => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#4F9CF9")),
        ReviewSeverity.Question => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#F5A623")),
        ReviewSeverity.Nit => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#6E7681")),
        _ => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#4F9CF9"))
    };
}

public sealed class StashItemViewModel(
    GitStash model,
    ICommand applyCommand,
    ICommand popCommand,
    ICommand dropCommand)
{
    public GitStash Model { get; } = model;
    public string RefName => Model.RefName;
    public string BranchName => string.IsNullOrEmpty(Model.BranchName) ? "HEAD" : Model.BranchName;
    public string Message => Model.Message;
    public string RelativeTime => Model.CreatedAt.LocalDateTime.ToString("MM-dd HH:mm");
    public ICommand ApplyCommand { get; } = applyCommand;
    public ICommand PopCommand { get; } = popCommand;
    public ICommand DropCommand { get; } = dropCommand;
}

public sealed partial class RepoTabViewModel(string repoPath, string displayName) : ObservableObject
{
    public string RepoPath { get; } = repoPath;
    public string DisplayName { get; } = displayName;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private string _currentBranch = string.Empty;

    [ObservableProperty]
    private string _branchAheadBehind = string.Empty;

    public SidebarMode Mode { get; set; } = SidebarMode.WorkingTree;
    public NavigationHistory NavHistory { get; } = new();
    public List<CodeTabViewModel> OpenTabs { get; set; } = [];
    public CodeTabViewModel? ActiveTab { get; set; }
    public CodeViewMode CurrentViewMode { get; set; } = CodeViewMode.Diff;
    public string LogSearchQuery { get; set; } = string.Empty;
    public string? CompareBaseRef { get; set; }
    public string? CompareTargetRef { get; set; }
    public bool CompareThreeDot { get; set; } = true;
    public List<BlameTrailEntry> BlameTrail { get; } = [];
    public string? OverrideBlameRevision { get; set; }
    public string? OverrideBlameFilePath { get; set; }
}
