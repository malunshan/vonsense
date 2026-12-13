using Avalonia.Controls;
using Avalonia.Interactivity;
using VonSense.App.Services;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.Views;

public sealed record ReviewCommentDraft(
    ReviewCommentRange Range,
    ReviewSeverity Severity,
    string Body);

public partial class ReviewCommentDialog : Window
{
    private ReviewCommentRange _range = new(1, 1, DiffSide.Right);

    public ReviewCommentDialog()
    {
        InitializeComponent();
    }

    public ReviewCommentDraft? ResultDraft { get; private set; }

    public void Initialize(
        string filePath,
        ReviewCommentRange range,
        ReviewSeverity severity = ReviewSeverity.Suggestion,
        string initialBody = "")
    {
        _range = range;
        var sideText = AppLocalization.GetString(range.Selection?.Spans.Any(s => s.Side != range.Side) == true
            ? "Comment_MixedSides"
            : range.Side == DiffSide.Left ? "Comment_SideLeft" : "Comment_SideRight");
        FileInfoText.Text = $"{filePath}  ·  {sideText}";

        StartLineInput.Value = Math.Max(1, range.StartLine);
        EndLineInput.Value = Math.Max(range.StartLine, range.EndLine);
        if (range.Selection is { } selection)
        {
            SelectionPreview.IsVisible = true;
            SelectedCode.Text = selection.Text;
            StartLineInput.ValueChanged += (_, _) => UpdatePreview();
            EndLineInput.ValueChanged += (_, _) => UpdatePreview();
        }
        BodyBox.Text = initialBody;

        SevBug.IsChecked = severity == ReviewSeverity.Bug;
        SevSuggestion.IsChecked = severity == ReviewSeverity.Suggestion;
        SevQuestion.IsChecked = severity == ReviewSeverity.Question;
        SevNit.IsChecked = severity == ReviewSeverity.Nit;

        Opened += (_, _) => BodyBox.Focus();
    }

    private ReviewCommentRange CurrentRange()
    {
        var start = (int)(StartLineInput.Value ?? 1);
        var end = (int)(EndLineInput.Value ?? start);
        return _range.WithLines(Math.Min(start, end), Math.Max(start, end));
    }

    private void UpdatePreview()
    {
        SelectionPreview.IsVisible = CurrentRange().Selection is not null;
        RangeChangedHint.IsVisible = !SelectionPreview.IsVisible;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        ResultDraft = null;
        Close();
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        var body = (BodyBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(body))
        {
            BodyBox.Focus();
            return;
        }

        var sev = SevBug.IsChecked == true ? ReviewSeverity.Bug
            : SevQuestion.IsChecked == true ? ReviewSeverity.Question
            : SevNit.IsChecked == true ? ReviewSeverity.Nit
            : ReviewSeverity.Suggestion;

        ResultDraft = new ReviewCommentDraft(CurrentRange(), sev, body);
        Close();
    }

    public void ApplySafeBounds(Window? owner)
        => WindowSizingService.ApplyDialogBounds(this, owner, 480, _range.Selection is null ? 420 : 600,
            360, 300, sizeToContentHeight: true);
}
