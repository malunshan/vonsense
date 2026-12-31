using VonSense.TreeSitter;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Intelligence.Dependencies.Extractors;

/// <summary>
/// 使用 Tree-sitter C# 提取真实命名空间声明与普通 using 指令，作为独立虚线候选层输出。
/// global / static / 别名 / 条件编译内的 using 单列说明；局部语法错误时保留已识别的合法声明并标覆盖不全。
/// </summary>
public sealed class CSharpUsingCandidateExtractor : ISharedSyntaxExtractor
{
    public const int CurrentRuleVersion = 1;

    public string Id => "csharp.using";
    public int RuleVersion => CurrentRuleVersion;

    public bool CanExtract(string filePath) =>
        TreeSitterSymbolExtractor.DetectLanguage(filePath) == SupportedSyntaxLanguage.CSharp;

    public RawExtractionResult Extract(string filePath, string content, CancellationToken ct = default) =>
        ExtractCore(filePath, content, false, out _, ct);

    public RawExtractionResult ExtractWithFacts(string filePath, string content, out ContentFacts facts, CancellationToken ct) =>
        ExtractCore(filePath, content, true, out facts, ct);

    private RawExtractionResult ExtractCore(string filePath, string content, bool analyze, out ContentFacts facts, CancellationToken ct)
    {
        facts = new([], false);
        if (string.IsNullOrWhiteSpace(content))
        {
            return RawExtractionResult.Empty(Id, RuleVersion);
        }

        var tsLanguage = TreeSitterSymbolExtractor.TryGetLanguage(SupportedSyntaxLanguage.CSharp);
        if (tsLanguage is null)
        {
            return RawExtractionResult.Empty(Id, RuleVersion);
        }

        var declarations = new List<RawDependencyDeclaration>();
        var namespaces = new List<RawNamespaceDefinition>();
        int? firstSyntaxErrorLine = null;

        try
        {
            var lineConditions = ComputeLinePreprocessorConditions(content);

            using var parser = new TsParser(tsLanguage);
            using var tree = parser.Parse(content);
            if (tree?.RootNode is not { } root)
            {
                return RawExtractionResult.Empty(Id, RuleVersion);
            }

            firstSyntaxErrorLine = TreeSitterSymbolExtractor.FindFirstRealSyntaxErrorLine(root, SupportedSyntaxLanguage.CSharp, content);
            if (analyze)
            {
                try { facts = Signals.SyntaxSignalWalker.Walk(root, SupportedSyntaxLanguage.CSharp, ct, content, firstSyntaxErrorLine.HasValue); }
                catch (Exception ex) when (ex is not OperationCanceledException) { facts = new([], true); }
            }
            WalkNode(root, namespacePrefix: null, lineConditions, declarations, namespaces, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            firstSyntaxErrorLine = 1;
        }

        return new RawExtractionResult(
            Id,
            RuleVersion,
            declarations,
            namespaces,
            HasSyntaxErrors: firstSyntaxErrorLine.HasValue,
            EstimatedBytes: 128 +
                            declarations.Sum(d => 128 + d.RawText.Length * 2 + d.Specifier.Length * 2) +
                            namespaces.Sum(n => 48 + n.NamespaceName.Length * 2))
        {
            FirstSyntaxErrorLine = firstSyntaxErrorLine
        };
    }

    private static void WalkNode(
        TsNode node,
        string? namespacePrefix,
        string?[] lineConditions,
        List<RawDependencyDeclaration> declarations,
        List<RawNamespaceDefinition> namespaces,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (node.Type is "namespace_declaration" or "file_scoped_namespace_declaration")
        {
            var nameNode = node.GetChildForField("name");
            var name = nameNode?.Text.Trim();
            if (!string.IsNullOrWhiteSpace(name))
            {
                var fullNs = string.IsNullOrEmpty(namespacePrefix) ? name : $"{namespacePrefix}.{name}";
                namespaces.Add(new RawNamespaceDefinition(fullNs, node.StartPosition.Row + 1));

                foreach (var child in node.NamedChildren)
                {
                    WalkNode(child, fullNs, lineConditions, declarations, namespaces, ct);
                }

                return;
            }
        }
        else if (node.Type == "using_directive")
        {
            ExtractUsingDirective(node, lineConditions, declarations);
            return;
        }

        foreach (var child in node.NamedChildren)
        {
            WalkNode(child, namespacePrefix, lineConditions, declarations, namespaces, ct);
        }
    }

    private static void ExtractUsingDirective(
        TsNode node,
        string?[] lineConditions,
        List<RawDependencyDeclaration> declarations)
    {
        var lineIndex = node.StartPosition.Row;
        var lineNumber = lineIndex + 1;
        var raw = FirstLine(node.Text);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var condExpr = lineIndex >= 0 && lineIndex < lineConditions.Length ? lineConditions[lineIndex] : null;
        var isConditional = !string.IsNullOrEmpty(condExpr);

        var trimmed = raw.Trim();
        var isGlobal = trimmed.StartsWith("global ", StringComparison.Ordinal);
        var afterGlobal = isGlobal ? trimmed["global ".Length..].TrimStart() : trimmed;
        var isStatic = afterGlobal.StartsWith("using static ", StringComparison.Ordinal);
        var isAlias = node.NamedChildren.Any(c => c.Type == "name_equals") || trimmed.Contains('=');

        var targetName = ExtractNamespaceFromUsing(node, afterGlobal);

        if (isGlobal || isStatic || isAlias || isConditional)
        {
            var detail = isGlobal ? "global using"
                : isStatic ? "static using"
                : isAlias ? "alias using"
                : "conditional using";

            declarations.Add(new RawDependencyDeclaration(
                DependencyReferenceKind.CSharpUsingCandidate,
                DependencyLayer.Candidate,
                raw,
                targetName,
                lineNumber,
                IsConditional: isConditional,
                ConditionExpression: condExpr,
                UnresolvedHint: UnresolvedReason.ConditionalOrVariable,
                UnresolvedDetail: detail));
            return;
        }

        if (string.IsNullOrWhiteSpace(targetName))
        {
            return;
        }

        declarations.Add(new RawDependencyDeclaration(
            DependencyReferenceKind.CSharpUsingCandidate,
            DependencyLayer.Candidate,
            raw,
            targetName,
            lineNumber));
    }

    private static string ExtractNamespaceFromUsing(TsNode node, string afterGlobal)
    {
        var target = node.NamedChildren.LastOrDefault(c => c.Type is "qualified_name" or "identifier" or "alias_qualified_name");
        if (!target.IsNull && !string.IsNullOrWhiteSpace(target.Text))
        {
            return target.Text.Trim();
        }

        var text = afterGlobal;
        if (text.StartsWith("using ", StringComparison.Ordinal))
        {
            text = text["using ".Length..].Trim();
        }

        if (text.StartsWith("static ", StringComparison.Ordinal))
        {
            text = text["static ".Length..].Trim();
        }

        return text.TrimEnd(';').Trim();
    }

    private static string?[] ComputeLinePreprocessorConditions(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var result = new string?[lines.Length];
        var stack = new Stack<string>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("#if", StringComparison.Ordinal) &&
                (trimmed.Length == 3 || char.IsWhiteSpace(trimmed[3]) || trimmed[3] == '('))
            {
                stack.Push(trimmed.Length <= 80 ? trimmed : trimmed[..80]);
            }
            else if (trimmed.StartsWith("#elif", StringComparison.Ordinal) && stack.Count > 0)
            {
                stack.Pop();
                stack.Push(trimmed.Length <= 80 ? trimmed : trimmed[..80]);
            }
            else if (trimmed.StartsWith("#else", StringComparison.Ordinal) && stack.Count > 0)
            {
                var prev = stack.Pop();
                stack.Push($"#else ({prev})");
            }
            else if (trimmed.StartsWith("#endif", StringComparison.Ordinal) && stack.Count > 0)
            {
                stack.Pop();
            }

            if (stack.Count > 0)
            {
                result[i] = string.Join(" && ", stack.Reverse());
            }
        }

        return result;
    }

    private static string FirstLine(string text)
    {
        var idx = text.IndexOfAny(['\r', '\n']);
        return (idx >= 0 ? text[..idx] : text).Trim();
    }
}
