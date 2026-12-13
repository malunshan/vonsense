using System.Globalization;
using System.Text;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.Storage;

public static class ReviewExporter
{
    public static string ExportMarkdown(
        string repoName,
        ReviewTarget target,
        IReadOnlyList<ReviewComment> comments,
        Func<ReviewComment, string?> snippetResolver,
        CultureInfo? culture = null)
    {
        var targetCulture = culture ?? AppLocalization.CurrentCulture;
        var sb = new StringBuilder();
        sb.AppendLine(AppLocalization.FormatForCulture(targetCulture, "Export_MdTitle", repoName));
        sb.AppendLine();
        sb.AppendLine(AppLocalization.FormatForCulture(targetCulture, "Export_MdScope", target.GetDisplayTitle(targetCulture)));
        sb.AppendLine(AppLocalization.FormatForCulture(targetCulture, "Export_MdGeneratedAt", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", targetCulture)));
        sb.AppendLine(AppLocalization.FormatForCulture(targetCulture, "Export_MdTotalComments", comments.Count));
        sb.AppendLine();

        if (comments.Count == 0)
        {
            sb.AppendLine(AppLocalization.GetString("Export_MdNoComments", targetCulture));
            return sb.ToString();
        }

        foreach (var group in comments.GroupBy(c => c.FilePath).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.AppendLine($"## `{group.Key}`");
            sb.AppendLine();

            var lang = InferMarkdownFenceLanguage(group.Key);
            foreach (var c in group.OrderBy(x => x.StartLine))
            {
                var lineRange = FormatLineRange(c);
                var sideTag = c.Side == DiffSide.Left
                    ? AppLocalization.GetString("Export_MdOldSideTag", targetCulture)
                    : string.Empty;
                sb.AppendLine($"### [{FormatSeverity(c.Severity, targetCulture)}] {lineRange}{sideTag}");
                sb.AppendLine();

                AppendCode(sb, c, snippetResolver(c), lang, targetCulture, isPrompt: false);

                sb.AppendLine(c.Body.Trim());
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    public static string ExportAiFixPrompt(
        string repoName,
        string branchName,
        ReviewTarget target,
        IReadOnlyList<ReviewComment> comments,
        Func<ReviewComment, string?> snippetResolver,
        CultureInfo? culture = null)
    {
        var targetCulture = culture ?? AppLocalization.CurrentCulture;
        var bugLabel = FormatSeverity(ReviewSeverity.Bug, targetCulture);
        var suggestionLabel = FormatSeverity(ReviewSeverity.Suggestion, targetCulture);
        var questionLabel = FormatSeverity(ReviewSeverity.Question, targetCulture);
        var nitLabel = FormatSeverity(ReviewSeverity.Nit, targetCulture);

        var sb = new StringBuilder();
        sb.AppendLine(AppLocalization.FormatForCulture(
            targetCulture,
            "Export_PromptIntro",
            repoName,
            branchName,
            target.GetDisplayTitle(targetCulture)));
        sb.AppendLine();
        sb.AppendLine(AppLocalization.GetString("Export_PromptRequirementsTitle", targetCulture));
        sb.AppendLine(AppLocalization.FormatForCulture(
            targetCulture,
            "Export_PromptReq1",
            bugLabel,
            suggestionLabel,
            questionLabel,
            nitLabel));
        sb.AppendLine(AppLocalization.FormatForCulture(targetCulture, "Export_PromptReq2", questionLabel));
        sb.AppendLine(AppLocalization.GetString("Export_PromptReq3", targetCulture));
        sb.AppendLine();
        sb.AppendLine(AppLocalization.GetString("Export_PromptListHeading", targetCulture));
        sb.AppendLine();

        if (comments.Count == 0)
        {
            sb.AppendLine(AppLocalization.GetString("Export_PromptEmpty", targetCulture));
            return sb.ToString();
        }

        var idx = 1;
        foreach (var c in comments.OrderBy(SeverityPriority).ThenBy(x => x.FilePath, StringComparer.Ordinal).ThenBy(x => x.StartLine))
        {
            var range = c.StartLine == c.EndLine ? $"{c.StartLine}" : $"{c.StartLine}-{c.EndLine}";
            var sideNote = c.Side == DiffSide.Left
                ? AppLocalization.GetString("Export_PromptOldSideNote", targetCulture)
                : string.Empty;
            sb.AppendLine($"### {idx++}. [{FormatSeverity(c.Severity, targetCulture)}] `{c.FilePath}:{range}`{sideNote}");
            sb.AppendLine();
            sb.AppendLine(AppLocalization.FormatForCulture(targetCulture, "Export_PromptCommentLabel", c.Body.Trim()));
            sb.AppendLine();

            AppendCode(sb, c, snippetResolver(c), InferMarkdownFenceLanguage(c.FilePath), targetCulture, isPrompt: true);
        }

        return sb.ToString();
    }

    public static string FormatSeverity(ReviewSeverity severity, CultureInfo? culture = null) =>
        AppLocalization.FormatSeverity(severity, culture);

    private static void AppendCode(StringBuilder sb, ReviewComment comment, string? snippet,
        string language, CultureInfo culture, bool isPrompt)
    {
        if (comment.Selection is { } selection)
        {
            sb.AppendLine(AppLocalization.GetString("Export_OriginalSelection", culture));
            AppendBlock(selection.Text);
        }

        if (string.IsNullOrWhiteSpace(snippet) || snippet == comment.Selection?.Text) return;
        if (comment.Selection is not null)
            sb.AppendLine(AppLocalization.GetString("Export_CurrentLines", culture));
        else if (isPrompt)
            sb.AppendLine(AppLocalization.GetString("Export_PromptSnippetLabel", culture));
        AppendBlock(snippet.TrimEnd('\r', '\n'));

        void AppendBlock(string code)
        {
            // 选中的 Markdown 可能本身包含代码围栏。
            int run = 0, width = 3;
            foreach (var ch in code)
            {
                run = ch == '`' ? run + 1 : 0;
                width = Math.Max(width, run + 1);
            }
            var fence = new string('`', width);
            sb.AppendLine(fence + language);
            sb.AppendLine(code);
            sb.AppendLine(fence);
            sb.AppendLine();
        }
    }

    private static int SeverityPriority(ReviewComment c) => c.Severity switch
    {
        ReviewSeverity.Bug => 0,
        ReviewSeverity.Suggestion => 1,
        ReviewSeverity.Question => 2,
        ReviewSeverity.Nit => 3,
        _ => 4
    };

    private static string FormatLineRange(ReviewComment c) =>
        c.StartLine == c.EndLine ? $"L{c.StartLine}" : $"L{c.StartLine}-L{c.EndLine}";

    private static string InferMarkdownFenceLanguage(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".cs" => "csharp",
            ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hxx" or ".hh"
                or ".cppm" or ".ixx" or ".ccm" or ".cxxm" or ".c++m" or ".mpp" or ".inl" or ".tpp" => "cpp",
            ".c" or ".h" => "c",
            ".py" => "python",
            ".ts" or ".tsx" => "typescript",
            ".js" or ".jsx" or ".mjs" => "javascript",
            ".json" => "json",
            ".xml" or ".axaml" or ".csproj" => "xml",
            _ => string.Empty
        };
    }
}
