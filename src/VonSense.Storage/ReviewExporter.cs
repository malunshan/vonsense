using System.Text;
using VonSense.Core.Models;

namespace VonSense.Storage;

public static class ReviewExporter
{
    public static string ExportMarkdown(
        string repoName,
        ReviewTarget target,
        IReadOnlyList<ReviewComment> comments,
        Func<ReviewComment, string?> snippetResolver)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Code Review 报告 — {repoName}");
        sb.AppendLine();
        sb.AppendLine($"- **审查范围**：{target.DisplayTitle}");
        sb.AppendLine($"- **生成时间**：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- **批注总数**：{comments.Count}");
        sb.AppendLine();

        if (comments.Count == 0)
        {
            sb.AppendLine("> 当前审查范围暂无批注。");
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
                var sideTag = c.Side == DiffSide.Left ? "（旧版）" : string.Empty;
                sb.AppendLine($"### [{FormatSeverity(c.Severity)}] {lineRange}{sideTag}");
                sb.AppendLine();

                var snippet = snippetResolver(c);
                if (!string.IsNullOrWhiteSpace(snippet))
                {
                    sb.AppendLine($"```{lang}");
                    sb.AppendLine(snippet.TrimEnd('\r', '\n'));
                    sb.AppendLine("```");
                    sb.AppendLine();
                }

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
        Func<ReviewComment, string?> snippetResolver)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"请根据以下在项目 **{repoName}**（分支 `{branchName}`，审查范围 `{target.DisplayTitle}`）中记录的 Code Review 意见，逐条检查并修复对应代码问题。");
        sb.AppendLine();
        sb.AppendLine("修复要求：");
        sb.AppendLine("1. 优先处理标记为 `[Bug]` 的问题，其次处理 `[建议]`、`[疑问]` 与 `[细节]`。");
        sb.AppendLine("2. 保持现有接口兼容与代码风格一致；对 `[疑问]` 项请评估是否存在潜在逻辑缺陷，若有请直接修正并简要说明。");
        sb.AppendLine("3. 修改完成后请验证相关构建与测试。");
        sb.AppendLine();
        sb.AppendLine("## 待处理 Review 清单");
        sb.AppendLine();

        if (comments.Count == 0)
        {
            sb.AppendLine("（当前暂无批注）");
            return sb.ToString();
        }

        var idx = 1;
        foreach (var c in comments.OrderBy(SeverityPriority).ThenBy(x => x.FilePath, StringComparer.Ordinal).ThenBy(x => x.StartLine))
        {
            var range = c.StartLine == c.EndLine ? $"{c.StartLine}" : $"{c.StartLine}-{c.EndLine}";
            var sideNote = c.Side == DiffSide.Left ? "（参考旧版位置）" : string.Empty;
            sb.AppendLine($"### {idx++}. [{FormatSeverity(c.Severity)}] `{c.FilePath}:{range}`{sideNote}");
            sb.AppendLine();
            sb.AppendLine($"- **审查意见**：{c.Body.Trim()}");

            var snippet = snippetResolver(c);
            if (!string.IsNullOrWhiteSpace(snippet))
            {
                var lang = InferMarkdownFenceLanguage(c.FilePath);
                sb.AppendLine("- **对应代码片段**：");
                sb.AppendLine($"```{lang}");
                sb.AppendLine(snippet.TrimEnd('\r', '\n'));
                sb.AppendLine("```");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string FormatSeverity(ReviewSeverity severity) => severity switch
    {
        ReviewSeverity.Bug => "Bug",
        ReviewSeverity.Suggestion => "建议",
        ReviewSeverity.Question => "疑问",
        ReviewSeverity.Nit => "细节",
        _ => "建议"
    };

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
