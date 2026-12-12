using Avalonia.Controls;
using Avalonia.Interactivity;
using VonSense.App.Services;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.App.Views;

public sealed record ReviewCommentDraft(
    int StartLine,
    int EndLine,
    ReviewSeverity Severity,
    string Body);

public partial class ReviewCommentDialog : Window
{
    public ReviewCommentDialog()
    {
        InitializeComponent();
    }

    public ReviewCommentDraft? ResultDraft { get; private set; }

    public void Initialize(
        string filePath,
        DiffSide side,
        int startLine,
        int endLine,
        ReviewSeverity severity = ReviewSeverity.Suggestion,
        string initialBody = "")
    {
        var sideText = side == DiffSide.Left
            ? AppLocalization.GetString("Comment_SideLeft")
            : AppLocalization.GetString("Comment_SideRight");
        FileInfoText.Text = $"{filePath}  ·  {sideText}";

        StartLineInput.Value = Math.Max(1, startLine);
        EndLineInput.Value = Math.Max(startLine, endLine);
        BodyBox.Text = initialBody;

        SevBug.IsChecked = severity == ReviewSeverity.Bug;
        SevSuggestion.IsChecked = severity == ReviewSeverity.Suggestion;
        SevQuestion.IsChecked = severity == ReviewSeverity.Question;
        SevNit.IsChecked = severity == ReviewSeverity.Nit;

        Opened += (_, _) => BodyBox.Focus();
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

        var s = (int)(StartLineInput.Value ?? 1);
        var end = (int)(EndLineInput.Value ?? s);
        if (end < s)
        {
            (s, end) = (end, s);
        }

        var sev = SevBug.IsChecked == true ? ReviewSeverity.Bug
            : SevQuestion.IsChecked == true ? ReviewSeverity.Question
            : SevNit.IsChecked == true ? ReviewSeverity.Nit
            : ReviewSeverity.Suggestion;

        ResultDraft = new ReviewCommentDraft(s, end, sev, body);
        Close();
    }

    public void ApplySafeBounds(Window? owner)
        => WindowSizingService.ApplyDialogBounds(this, owner, 480, 420, 360, 300, sizeToContentHeight: true);
}
