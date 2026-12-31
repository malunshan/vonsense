using TreeSitter;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Intelligence.Dependencies.Extractors;

/// <summary>
/// 使用 Tree-sitter JS/TS/TSX 提取静态 import / export from / 字面量 require。
/// 标注 type-only，并识别别名、动态导入与被局部遮蔽的 require。
/// </summary>
public sealed class JsTsImportDependencyExtractor : ISharedSyntaxExtractor
{
    public const int CurrentRuleVersion = 1;

    public string Id => "jsts.import";
    public int RuleVersion => CurrentRuleVersion;

    public bool CanExtract(string filePath) =>
        TreeSitterSymbolExtractor.DetectLanguage(filePath) is
            SupportedSyntaxLanguage.TypeScript or SupportedSyntaxLanguage.Tsx or SupportedSyntaxLanguage.JavaScript;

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

        var langKind = TreeSitterSymbolExtractor.DetectLanguage(filePath);
        if (langKind is not (SupportedSyntaxLanguage.TypeScript or SupportedSyntaxLanguage.Tsx or SupportedSyntaxLanguage.JavaScript))
        {
            return RawExtractionResult.Empty(Id, RuleVersion);
        }

        var tsLanguage = TreeSitterSymbolExtractor.TryGetLanguage(langKind);
        if (tsLanguage is null)
        {
            return RawExtractionResult.Empty(Id, RuleVersion);
        }

        var declarations = new List<RawDependencyDeclaration>();
        int? firstSyntaxErrorLine = null;

        try
        {
            using var parser = new Parser(tsLanguage);
            using var tree = parser.Parse(content);
            if (tree?.RootNode is not { } root)
            {
                return RawExtractionResult.Empty(Id, RuleVersion);
            }

            firstSyntaxErrorLine = TreeSitterSymbolExtractor.FindFirstRealSyntaxErrorLine(root, langKind, content);
            if (analyze)
            {
                try { facts = Signals.SyntaxSignalWalker.Walk(root, langKind, ct, content, firstSyntaxErrorLine.HasValue); }
                catch (Exception ex) when (ex is not OperationCanceledException) { facts = new([], true); }
            }
            var scopes = new Stack<HashSet<string>>();
            scopes.Push(new HashSet<string>(StringComparer.Ordinal));
            CollectHoistedBindings(root, scopes.Peek());
            WalkNode(root, scopes, declarations, ct);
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
            [],
            HasSyntaxErrors: firstSyntaxErrorLine.HasValue,
            EstimatedBytes: 128 + declarations.Sum(d => 128 + d.RawText.Length * 2 + d.Specifier.Length * 2))
        {
            FirstSyntaxErrorLine = firstSyntaxErrorLine
        };
    }

    private static void WalkNode(
        Node node,
        Stack<HashSet<string>> scopes,
        List<RawDependencyDeclaration> results,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        switch (node.Type)
        {
            case "import_statement":
                ExtractImportStatement(node, results);
                return;

            case "export_statement":
                ExtractExportStatement(node, results);
                // 导出语句内部可能仍包含函数/表达式，继续检查子节点但不重复提取 export_statement
                break;

            case "call_expression":
                ExtractCallExpression(node, scopes, results);
                break;
        }

        var createsScope = node.Type is
            "function_declaration" or "generator_function_declaration" or
            "function_expression" or "function" or "arrow_function" or
            "method_definition" or "statement_block" or "catch_clause";

        if (createsScope)
        {
            var local = new HashSet<string>(StringComparer.Ordinal);
            CollectParametersAndBlockBindings(node, local);
            scopes.Push(local);
            try
            {
                foreach (var child in node.NamedChildren)
                {
                    WalkNode(child, scopes, results, ct);
                }
            }
            finally
            {
                scopes.Pop();
            }

            return;
        }

        foreach (var child in node.NamedChildren)
        {
            WalkNode(child, scopes, results, ct);
        }
    }

    private static void ExtractImportStatement(Node node, List<RawDependencyDeclaration> results)
    {
        var sourceNode = node.GetChildForField("source");
        if (sourceNode is null)
        {
            return;
        }

        var spec = UnquoteString(sourceNode.Text);
        if (spec is null)
        {
            return;
        }

        var raw = FirstLine(node.Text);
        var isTypeOnly = IsTypeOnlyImportOrExport(node, raw);
        AddSpecifierDeclaration(DependencyReferenceKind.JsTsImport, raw, spec, node.StartPosition.Row + 1, isTypeOnly, results);
    }

    private static void ExtractExportStatement(Node node, List<RawDependencyDeclaration> results)
    {
        var sourceNode = node.GetChildForField("source");
        if (sourceNode is null)
        {
            return;
        }

        var spec = UnquoteString(sourceNode.Text);
        if (spec is null)
        {
            return;
        }

        var raw = FirstLine(node.Text);
        var isTypeOnly = IsTypeOnlyImportOrExport(node, raw);
        AddSpecifierDeclaration(DependencyReferenceKind.JsTsExportFrom, raw, spec, node.StartPosition.Row + 1, isTypeOnly, results);
    }

    private static void ExtractCallExpression(
        Node node,
        Stack<HashSet<string>> scopes,
        List<RawDependencyDeclaration> results)
    {
        var funcNode = node.GetChildForField("function");
        var argsNode = node.GetChildForField("arguments");
        if (funcNode is null || argsNode is null)
        {
            return;
        }

        var raw = FirstLine(node.Text);
        var line = node.StartPosition.Row + 1;

        if (funcNode.Type == "import")
        {
            var argText = argsNode.NamedChildren.FirstOrDefault()?.Text ?? string.Empty;
            results.Add(new RawDependencyDeclaration(
                DependencyReferenceKind.JsTsImport,
                DependencyLayer.Verified,
                raw,
                UnquoteString(argText) ?? argText,
                line,
                UnresolvedHint: UnresolvedReason.DynamicOrMacro,
                UnresolvedDetail: "Dynamic import()"));
            return;
        }

        if (funcNode.Type == "identifier" && string.Equals(funcNode.Text, "require", StringComparison.Ordinal))
        {
            if (IsIdentifierShadowed("require", scopes))
            {
                results.Add(new RawDependencyDeclaration(
                    DependencyReferenceKind.JsTsRequire,
                    DependencyLayer.Verified,
                    raw,
                    string.Empty,
                    line,
                    UnresolvedHint: UnresolvedReason.DynamicOrMacro,
                    UnresolvedDetail: "Shadowed local require()"));
                return;
            }

            var firstArg = argsNode.NamedChildren.FirstOrDefault();
            if (firstArg is null)
            {
                return;
            }

            var literal = TryExtractStaticString(firstArg);
            if (literal is null)
            {
                results.Add(new RawDependencyDeclaration(
                    DependencyReferenceKind.JsTsRequire,
                    DependencyLayer.Verified,
                    raw,
                    firstArg.Text.Trim(),
                    line,
                    UnresolvedHint: UnresolvedReason.DynamicOrMacro,
                    UnresolvedDetail: "Dynamic require() path"));
                return;
            }

            AddSpecifierDeclaration(DependencyReferenceKind.JsTsRequire, raw, literal, line, isTypeOnly: false, results);
        }
    }

    private static void AddSpecifierDeclaration(
        DependencyReferenceKind kind,
        string raw,
        string specifier,
        int line,
        bool isTypeOnly,
        List<RawDependencyDeclaration> results)
    {
        var trimmed = specifier.Trim();
        if (trimmed.StartsWith("./", StringComparison.Ordinal) ||
            trimmed.StartsWith("../", StringComparison.Ordinal) ||
            trimmed == "." || trimmed == "..")
        {
            results.Add(new RawDependencyDeclaration(
                kind,
                DependencyLayer.Verified,
                raw,
                trimmed.Replace('\\', '/'),
                line,
                IsTypeOnly: isTypeOnly));
            return;
        }

        // 常见路径别名（@/, ~/, #/）标为待解析别名，普通 npm 裸包名标外部依赖
        var looksLikeAlias = trimmed.StartsWith("@/", StringComparison.Ordinal) ||
                             trimmed.StartsWith("~/", StringComparison.Ordinal) ||
                             trimmed.StartsWith("#", StringComparison.Ordinal) ||
                             trimmed.StartsWith("/", StringComparison.Ordinal);

        results.Add(new RawDependencyDeclaration(
            kind,
            DependencyLayer.Verified,
            raw,
            trimmed,
            line,
            IsTypeOnly: isTypeOnly,
            UnresolvedHint: looksLikeAlias ? UnresolvedReason.NotFound : UnresolvedReason.External,
            UnresolvedDetail: looksLikeAlias ? "Path alias or non-relative specifier" : "External package specifier"));
    }

    private static bool IsTypeOnlyImportOrExport(Node node, string rawFirstLine)
    {
        if (rawFirstLine.StartsWith("import type ", StringComparison.Ordinal) ||
            rawFirstLine.StartsWith("import type{", StringComparison.Ordinal) ||
            rawFirstLine.StartsWith("export type ", StringComparison.Ordinal) ||
            rawFirstLine.StartsWith("export type{", StringComparison.Ordinal))
        {
            return true;
        }

        // 检查是否所有具名导入均带 type 修饰（如 import { type Foo, type Bar } from './x'）
        var namedSpecifiers = CollectDescendants(node, "import_specifier");
        if (namedSpecifiers.Count > 0)
        {
            var hasDefaultOrNamespace = node.NamedChildren.Any(c =>
                c.Type == "import_clause" && c.NamedChildren.Any(cc => cc.Type is "identifier" or "namespace_import"));
            if (!hasDefaultOrNamespace && namedSpecifiers.All(s => s.Text.TrimStart().StartsWith("type ", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static List<Node> CollectDescendants(Node root, string typeName)
    {
        var list = new List<Node>();
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var curr = stack.Pop();
            if (curr.Type == typeName)
            {
                list.Add(curr);
            }

            foreach (var c in curr.NamedChildren)
            {
                stack.Push(c);
            }
        }

        return list;
    }

    private static void CollectHoistedBindings(Node block, HashSet<string> target)
    {
        foreach (var child in block.NamedChildren)
        {
            CollectStatementBindings(child, target);
        }
    }

    private static void CollectParametersAndBlockBindings(Node scopeNode, HashSet<string> target)
    {
        if (scopeNode.GetChildForField("parameters") is { } parameters)
        {
            CollectPatternIdentifiers(parameters, target);
        }

        if (scopeNode.GetChildForField("parameter") is { } singleParam)
        {
            CollectPatternIdentifiers(singleParam, target);
        }

        if (scopeNode.Type is "function_declaration" or "generator_function_declaration" or "function_expression")
        {
            if (scopeNode.GetChildForField("name") is { Type: "identifier" } fnName)
            {
                target.Add(fnName.Text);
            }
        }

        if (scopeNode.Type == "statement_block")
        {
            foreach (var child in scopeNode.NamedChildren)
            {
                CollectStatementBindings(child, target);
            }
        }
    }

    private static void CollectStatementBindings(Node stmt, HashSet<string> target)
    {
        switch (stmt.Type)
        {
            case "lexical_declaration":
            case "variable_declaration":
                foreach (var decl in stmt.NamedChildren)
                {
                    if (decl.Type == "variable_declarator" && decl.GetChildForField("name") is { } name)
                    {
                        CollectPatternIdentifiers(name, target);
                    }
                }
                break;

            case "function_declaration":
            case "generator_function_declaration":
                if (stmt.GetChildForField("name") is { Type: "identifier" } fnName)
                {
                    target.Add(fnName.Text);
                }
                break;

            case "import_statement":
                foreach (var spec in CollectDescendants(stmt, "identifier"))
                {
                    if (spec.Parent?.Type is "import_clause" or "import_specifier" or "namespace_import")
                    {
                        target.Add(spec.Text);
                    }
                }
                break;
        }
    }

    private static void CollectPatternIdentifiers(Node node, HashSet<string> target)
    {
        if (node.Type is "identifier" or "shorthand_property_identifier_pattern")
        {
            target.Add(node.Text);
            return;
        }

        foreach (var child in node.NamedChildren)
        {
            if (child.Type is "type_annotation" or "default_value")
            {
                continue;
            }

            CollectPatternIdentifiers(child, target);
        }
    }

    private static bool IsIdentifierShadowed(string name, Stack<HashSet<string>> scopes)
    {
        foreach (var scope in scopes)
        {
            if (scope.Contains(name))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryExtractStaticString(Node node)
    {
        if (node.Type == "string")
        {
            return UnquoteString(node.Text);
        }

        if (node.Type == "template_string" && !node.NamedChildren.Any(c => c.Type == "template_substitution"))
        {
            var text = node.Text.Trim();
            return text.Length >= 2 && text[0] == '`' && text[^1] == '`' ? text[1..^1] : null;
        }

        return null;
    }

    private static string? UnquoteString(string text)
    {
        var t = text.Trim();
        if (t.Length >= 2 && ((t[0] == '\'' && t[^1] == '\'') || (t[0] == '"' && t[^1] == '"')))
        {
            return t[1..^1];
        }

        return null;
    }

    private static string FirstLine(string text)
    {
        var idx = text.IndexOfAny(['\r', '\n']);
        return (idx >= 0 ? text[..idx] : text).Trim();
    }
    public string GetCacheVariant(string filePath) => TreeSitterSymbolExtractor.DetectLanguage(filePath).ToString();
}
