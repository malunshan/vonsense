using System.Collections.Concurrent;
using TreeSitter;
using VonSense.Core.Interfaces;

namespace VonSense.Intelligence;

public enum SupportedSyntaxLanguage
{
    None,
    C,
    Cpp,
    CSharp,
    Python,
    TypeScript,
    Tsx,
    JavaScript
}

public static class TreeSitterSymbolExtractor
{
    private const int MaxFileSizeBytes = 512 * 1024;
    private static readonly ConcurrentDictionary<SupportedSyntaxLanguage, Language?> LanguageCache = new();

    public static SupportedSyntaxLanguage DetectLanguage(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".c" => SupportedSyntaxLanguage.C,
            ".h" or ".cpp" or ".cc" or ".cxx" or ".c++" or ".hpp" or ".hh" or ".hxx" or ".h++" or ".ipp"
                or ".cppm" or ".ixx" or ".ccm" or ".cxxm" or ".c++m" or ".mpp" or ".mxx" or ".inl" or ".tpp" => SupportedSyntaxLanguage.Cpp,
            ".cs" => SupportedSyntaxLanguage.CSharp,
            ".py" => SupportedSyntaxLanguage.Python,
            ".ts" or ".mts" or ".cts" => SupportedSyntaxLanguage.TypeScript,
            ".tsx" => SupportedSyntaxLanguage.Tsx,
            ".js" or ".jsx" or ".mjs" or ".cjs" => SupportedSyntaxLanguage.JavaScript,
            _ => SupportedSyntaxLanguage.None
        };
    }

    public static IReadOnlyList<SymbolLocation> ExtractSymbols(string filePath, string sourceCode)
    {
        if (string.IsNullOrEmpty(sourceCode) || sourceCode.Length > MaxFileSizeBytes)
        {
            return [];
        }

        var langKind = DetectLanguage(filePath);
        if (langKind == SupportedSyntaxLanguage.None)
        {
            return [];
        }

        try
        {
            var tsLanguage = GetOrLoadLanguage(langKind);
            if (tsLanguage is null) return [];

            var parseText = PrepareSourceForParsing(langKind, sourceCode);

            var originalLines = sourceCode.Split('\n');

            using var parser = new Parser(tsLanguage);
            using var tree = parser.Parse(parseText);
            if (tree?.RootNode is not { } root)
            {
                return [];
            }

            var results = new List<SymbolLocation>();
            WalkNode(root, langKind, filePath, originalLines, results);
            return results;
        }
        catch
        {
            return [];
        }
    }

    private static Language? GetOrLoadLanguage(SupportedSyntaxLanguage kind)
    {
        return LanguageCache.GetOrAdd(kind, k =>
        {
            string[] candidates = k switch
            {
                SupportedSyntaxLanguage.C => ["C", "c"],
                SupportedSyntaxLanguage.Cpp => ["CPP", "C++", "cpp"],
                SupportedSyntaxLanguage.CSharp => ["C_Sharp", "C#", "c-sharp", "c_sharp"],
                SupportedSyntaxLanguage.Python => ["Python", "python"],
                SupportedSyntaxLanguage.TypeScript => ["TypeScript", "typescript"],
                SupportedSyntaxLanguage.Tsx => ["TSX", "tsx", "TypeScript"],
                SupportedSyntaxLanguage.JavaScript => ["JavaScript", "javascript"],
                _ => []
            };

            foreach (var alias in candidates)
            {
                try
                {
                    return new Language(alias);
                }
                catch
                {
                    // 继续尝试下一个别名
                }
            }

            return null;
        });
    }

    private static void WalkNode(
        Node node,
        SupportedSyntaxLanguage lang,
        string filePath,
        string[] originalLines,
        List<SymbolLocation> results)
    {
        switch (lang)
        {
            case SupportedSyntaxLanguage.C:
            case SupportedSyntaxLanguage.Cpp:
                TryExtractCppSymbol(node, filePath, originalLines, results);
                break;
            case SupportedSyntaxLanguage.CSharp:
                TryExtractCSharpSymbol(node, filePath, originalLines, results);
                break;
            case SupportedSyntaxLanguage.Python:
                TryExtractPythonSymbol(node, filePath, originalLines, results);
                break;
            case SupportedSyntaxLanguage.TypeScript:
            case SupportedSyntaxLanguage.Tsx:
            case SupportedSyntaxLanguage.JavaScript:
                TryExtractTypeScriptSymbol(node, filePath, originalLines, results);
                break;
        }

        foreach (var child in node.NamedChildren)
        {
            WalkNode(child, lang, filePath, originalLines, results);
        }
    }

    private static void TryExtractCppSymbol(Node node, string filePath, string[] originalLines, List<SymbolLocation> results)
    {
        switch (node.Type)
        {
            case "function_definition":
            {
                var declarator = node.GetChildForField("declarator");
                var ident = UnwrapCppDeclaratorName(declarator);
                AddIfValid(ident, node, filePath, originalLines, results);
                break;
            }
            case "declaration":
            case "field_declaration":
            {
                // 提取自由函数原型与类/结构体成员函数原型，忽略普通变量或字段声明
                var declarator = node.GetChildForField("declarator");
                if (ContainsNodeType(declarator, "function_declarator"))
                {
                    var ident = UnwrapCppDeclaratorName(declarator);
                    AddIfValid(ident, node, filePath, originalLines, results);
                }

                break;
            }
            case "class_specifier":
            case "struct_specifier":
            case "enum_specifier":
            {
                if (node.GetChildForField("body") is not null)
                {
                    var nameNode = node.GetChildForField("name");
                    AddIfValid(nameNode, node, filePath, originalLines, results);
                }

                break;
            }
            case "namespace_definition":
            {
                var nameNode = node.GetChildForField("name");
                if (nameNode is { Type: "nested_namespace_specifier" })
                {
                    nameNode = nameNode.NamedChildren.LastOrDefault();
                }

                AddIfValid(nameNode, node, filePath, originalLines, results);
                break;
            }
            case "concept_definition":
            case "alias_declaration":
            case "preproc_def":
            case "preproc_function_def":
            {
                AddIfValid(node.GetChildForField("name"), node, filePath, originalLines, results);
                break;
            }
            case "type_definition":
            {
                var declarator = node.GetChildForField("declarator");
                var ident = UnwrapCppDeclaratorName(declarator);
                AddIfValid(ident, node, filePath, originalLines, results);
                break;
            }
        }
    }

    private static void TryExtractCSharpSymbol(Node node, string filePath, string[] originalLines, List<SymbolLocation> results)
    {
        switch (node.Type)
        {
            case "class_declaration":
            case "struct_declaration":
            case "interface_declaration":
            case "enum_declaration":
            case "record_declaration":
            case "delegate_declaration":
            case "method_declaration":
            case "constructor_declaration":
            case "property_declaration":
                AddIfValid(node.GetChildForField("name"), node, filePath, originalLines, results);
                break;
        }
    }

    private static void TryExtractPythonSymbol(Node node, string filePath, string[] originalLines, List<SymbolLocation> results)
    {
        switch (node.Type)
        {
            case "function_definition":
            case "class_definition":
                AddIfValid(node.GetChildForField("name"), node, filePath, originalLines, results);
                break;
        }
    }

    private static void TryExtractTypeScriptSymbol(Node node, string filePath, string[] originalLines, List<SymbolLocation> results)
    {
        switch (node.Type)
        {
            case "function_declaration":
            case "generator_function_declaration":
            case "class_declaration":
            case "interface_declaration":
            case "type_alias_declaration":
            case "enum_declaration":
            case "method_definition":
                AddIfValid(node.GetChildForField("name"), node, filePath, originalLines, results);
                break;
            case "variable_declarator":
            {
                var valueNode = node.GetChildForField("value");
                if (valueNode is { Type: "arrow_function" or "function_expression" or "function" })
                {
                    AddIfValid(node.GetChildForField("name"), node, filePath, originalLines, results);
                }

                break;
            }
        }
    }

    private static Node? UnwrapCppDeclaratorName(Node? node)
    {
        var current = node;
        for (var depth = 0; current is not null && depth < 12; depth++)
        {
            if (current.Type is "identifier" or "field_identifier" or "type_identifier" or "destructor_name")
            {
                return current;
            }

            if (current.Type == "qualified_identifier")
            {
                var name = current.GetChildForField("name");
                if (name is not null)
                {
                    current = name;
                    continue;
                }
            }

            var inner = current.GetChildForField("declarator");
            if (inner is not null)
            {
                current = inner;
                continue;
            }

            break;
        }

        return null;
    }

    private static bool ContainsNodeType(Node? root, string targetType)
    {
        if (root is null)
        {
            return false;
        }

        if (root.Type == targetType)
        {
            return true;
        }

        foreach (var child in root.NamedChildren)
        {
            if (ContainsNodeType(child, targetType))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddIfValid(
        Node? nameNode,
        Node declarationNode,
        string filePath,
        string[] originalLines,
        List<SymbolLocation> results)
    {
        if (nameNode is null)
        {
            return;
        }

        var rawName = nameNode.Text.Trim();
        if (string.IsNullOrEmpty(rawName) || rawName.Length > 128)
        {
            return;
        }

        var line = nameNode.StartPosition.Row + 1;
        var col = nameNode.StartPosition.Column + 1;
        var declRow = declarationNode.StartPosition.Row;
        var rawPreview = declRow >= 0 && declRow < originalLines.Length
            ? originalLines[declRow]
            : declarationNode.Text;
        var preview = ExtractFirstLinePreview(rawPreview);

        results.Add(new SymbolLocation(filePath, line, col, rawName, preview));
    }

    private static string ExtractFirstLinePreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var lineEnd = text.IndexOfAny(['\r', '\n']);
        var first = (lineEnd >= 0 ? text[..lineEnd] : text).Trim();
        return first.Length <= 100 ? first : string.Concat(first.AsSpan(0, 97), "...");
    }

    /// <summary>
    /// tree-sitter-cpp 无法解析 namespace 内的 export 声明及 #if/#ifdef 条件块内的 C++20 import，
    /// 在不改变行号与列号的前提下，对声明级 export 关键字与条件块内的 import/export import 语句做等长遮罩。
    /// </summary>
    private static string SanitizeCppModuleExports(string source)
    {
        var sb = new System.Text.StringBuilder(source.Length + 32);
        var len = source.Length;
        var i = 0;
        var atLineStart = true;
        var atStatementStart = true;
        var braceDepth = 0;
        var preprocIfDepth = 0;

        while (i < len)
        {
            var c = source[i];

            if (c == '/' && TryPeekNextLogicalChar(source, i + 1, out var nextSlashCh, out var nextSlashPos))
            {
                if (nextSlashCh == '/')
                {
                    var end = SkipLineCommentEnd(source, nextSlashPos + 1);
                    sb.Append(source, i, end - i);
                    i = end;
                    continue;
                }

                if (nextSlashCh == '*')
                {
                    var end = SkipBlockCommentEnd(source, nextSlashPos + 1);
                    sb.Append(source, i, end - i);
                    i = end;
                    continue;
                }
            }

            if (c == '\n')
            {
                sb.Append(c);
                i++;
                atLineStart = true;
                continue;
            }

            if (c is ' ' or '\t' or '\r' or '\uFEFF')
            {
                sb.Append(c);
                i++;
                continue;
            }

            if (TryConsumeLineSplice(source, i, out var afterSplice))
            {
                sb.Append(source, i, afterSplice - i);
                i = afterSplice;
                continue;
            }

            if (atLineStart && c == '#')
            {
                var lineEnd = ScanPreprocessorLineEnd(source, i, sb);
                var directive = ExtractPreprocessorDirectiveName(source, i, lineEnd);
                if (directive is "if" or "ifdef" or "ifndef")
                {
                    preprocIfDepth++;
                }
                else if (directive == "endif" && preprocIfDepth > 0)
                {
                    preprocIfDepth--;
                }

                i = lineEnd;
                atLineStart = lineEnd < len && source[lineEnd] == '\n';
                continue;
            }

            atLineStart = false;

            // 单趟正向消费完整 C++ preprocessing number（含数字分隔符 '），避免 O(n^2) 回扫与 u8'{' 误判
            if ((c >= '0' && c <= '9') ||
                (c == '.' && i + 1 < len && source[i + 1] >= '0' && source[i + 1] <= '9'))
            {
                var numEnd = SkipPreprocessingNumberEnd(source, i);
                sb.Append(source, i, numEnd - i);
                i = numEnd;
                atStatementStart = false;
                continue;
            }

            if (c == '"')
            {
                var end = ScanQuotedLiteral(source, i, c);
                sb.Append(source, i, end - i);
                i = end;
                atStatementStart = false;
                continue;
            }

            if (c == '\'')
            {
                var end = ScanQuotedLiteral(source, i, c);
                sb.Append(source, i, end - i);
                i = end;
                atStatementStart = false;
                continue;
            }

            if (c == '{')
            {
                braceDepth++;
                atStatementStart = false;
                sb.Append(c);
                i++;
                continue;
            }

            if (c == '}')
            {
                if (braceDepth > 0) braceDepth--;
                if (braceDepth == 0) atStatementStart = true;
                sb.Append(c);
                i++;
                continue;
            }

            if (c == ';')
            {
                if (braceDepth == 0) atStatementStart = true;
                sb.Append(c);
                i++;
                continue;
            }

            if (IsIdentStart(c))
            {
                var end = i + 1;
                while (end < len && IsIdentPart(source[end]))
                {
                    end++;
                }

                var wordLen = end - i;
                var word = source.AsSpan(i, wordLen);
                if (end < len && source[end] == '"' && IsRawStringPrefixIdentifier(word))
                {
                    var openParen = source.IndexOf('(', end + 1);
                    if (openParen >= 0 && openParen - (end + 1) <= 16)
                    {
                        var delim = source.Substring(end + 1, openParen - (end + 1));
                        if (!delim.Contains('\n') && !delim.Contains('\r') && !delim.Contains(' ') && !delim.Contains('\t') && !delim.Contains('\\'))
                        {
                            var closing = $"){delim}\"";
                            var closeIdx = source.IndexOf(closing, openParen + 1, StringComparison.Ordinal);
                            var rawEnd = closeIdx >= 0 ? closeIdx + closing.Length : len;
                            sb.Append(source, i, rawEnd - i);
                            i = rawEnd;
                            atStatementStart = false;
                            continue;
                        }
                    }
                }

                if (preprocIfDepth > 0 && braceDepth == 0 && atStatementStart &&
                    ((wordLen == 6 && string.CompareOrdinal(source, i, "import", 0, 6) == 0) ||
                     (wordLen == 6 && string.CompareOrdinal(source, i, "export", 0, 6) == 0 &&
                      IsKeywordAt(source, SkipWhitespaceAndComments(source, end), "import"))))
                {
                    if (TryFindConditionalImportEnd(source, i, out var stmtEnd))
                    {
                        AppendMaskedPreservingNewlines(sb, source, i, stmtEnd);
                        i = stmtEnd;
                        atStatementStart = true;
                        continue;
                    }
                }

                if (wordLen == 6 && string.CompareOrdinal(source, i, "export", 0, 6) == 0)
                {
                    var nextIdx = SkipWhitespaceAndComments(source, end);
                    if (nextIdx < len && source[nextIdx] == '{')
                    {
                        sb.Append("namespace");
                    }
                    else if (IsKeywordAt(source, nextIdx, "module") || IsKeywordAt(source, nextIdx, "import"))
                    {
                        sb.Append("export");
                    }
                    else
                    {
                        sb.Append("      ");
                    }
                }
                else
                {
                    sb.Append(source, i, wordLen);
                }

                atStatementStart = false;
                i = end;
                continue;
            }

            atStatementStart = false;
            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static int ScanPreprocessorLineEnd(string s, int start, System.Text.StringBuilder output)
    {
        var i = start;
        var len = s.Length;
        var inString = false;
        var inChar = false;

        while (i < len)
        {
            if (TryConsumeLineSplice(s, i, out var afterSplice))
            {
                output.Append(s, i, afterSplice - i);
                i = afterSplice;
                continue;
            }

            var c = s[i];
            if (c == '\n')
            {
                return i;
            }

            if (!inString && !inChar && c == '/' && TryPeekNextLogicalChar(s, i + 1, out var nextCh, out var nextPos))
            {
                if (nextCh == '/')
                {
                    var end = SkipLineCommentEnd(s, nextPos + 1);
                    output.Append(s, i, end - i);
                    return end;
                }

                if (nextCh == '*')
                {
                    // 跨行块注释延续扫描直至匹配 */，绝不把块注释内的内容泄漏到主循环
                    var end = SkipBlockCommentEnd(s, nextPos + 1);
                    output.Append(s, i, end - i);
                    i = end;
                    continue;
                }
            }

            if (inString)
            {
                if (c == '\\' && i + 1 < len && s[i + 1] != '\n')
                {
                    output.Append(s, i, 2);
                    i += 2;
                    continue;
                }

                if (c == '"') inString = false;
                output.Append(c);
                i++;
                continue;
            }

            if (inChar)
            {
                if (c == '\\' && i + 1 < len && s[i + 1] != '\n')
                {
                    output.Append(s, i, 2);
                    i += 2;
                    continue;
                }

                if (c == '\'') inChar = false;
                output.Append(c);
                i++;
                continue;
            }

            // 预处理行内的数字字面量（含 1'000 / 0xFF'AA）：正向跳过，绝不让数字分隔符误触发 inChar
            if ((c >= '0' && c <= '9') ||
                (c == '.' && TryPeekNextLogicalChar(s, i + 1, out var nextDigit, out _) && nextDigit is >= '0' and <= '9'))
            {
                var end = SkipPreprocessingNumberEnd(s, i);
                output.Append(s, i, end - i);
                i = end;
                continue;
            }

            // 预处理行内的多行原始字符串（R"(...)" / LR"(...)" / uR"(...)" / UR"(...)" / u8R"(...)"）
            if (IsIdentStart(c))
            {
                var idEnd = i + 1;
                while (idEnd < len && IsIdentPart(s[idEnd])) idEnd++;
                var idWord = s.AsSpan(i, idEnd - i);
                if (idEnd < len && s[idEnd] == '"' && IsRawStringPrefixIdentifier(idWord))
                {
                    var openParen = s.IndexOf('(', idEnd + 1);
                    if (openParen >= 0 && openParen - (idEnd + 1) <= 16)
                    {
                        var delim = s.Substring(idEnd + 1, openParen - (idEnd + 1));
                        if (!delim.Contains('\n') && !delim.Contains('\r') && !delim.Contains(' ') && !delim.Contains('\t') && !delim.Contains('\\'))
                        {
                            var closing = $"){delim}\"";
                            var closeIdx = s.IndexOf(closing, openParen + 1, StringComparison.Ordinal);
                            var rawEnd = closeIdx >= 0 ? closeIdx + closing.Length : len;
                            var spansMultipleLines = s.IndexOf('\n', i, rawEnd - i) >= 0;
                            if (spansMultipleLines && rawEnd - i >= 4)
                            {
                                // tree-sitter-cpp 的 preproc_def 不支持跨行原始字符串，替换为等长保换行块注释避免误析内部文本
                                output.Append("/*");
                                AppendMaskedPreservingNewlines(output, s, i + 2, rawEnd - 2);
                                output.Append("*/");
                            }
                            else
                            {
                                output.Append(s, i, rawEnd - i);
                            }

                            i = rawEnd;
                            continue;
                        }
                    }
                }

                output.Append(s, i, idEnd - i);
                i = idEnd;
                continue;
            }

            if (c == '"') inString = true;
            else if (c == '\'') inChar = true;
            output.Append(c);
            i++;
        }

        return len;
    }

    private static string ExtractPreprocessorDirectiveName(string s, int start, int lineEnd)
    {
        var p = start + 1;
        while (p < lineEnd)
        {
            if (s[p] is ' ' or '\t')
            {
                p++;
                continue;
            }

            if (TryConsumeLineSplice(s, p, out var next))
            {
                p = next;
                continue;
            }

            if (s[p] == '/' && TryPeekNextLogicalChar(s, p + 1, out var nextCh, out var nextPos) && nextCh == '*')
            {
                p = SkipBlockCommentEnd(s, nextPos + 1);
                continue;
            }

            break;
        }

        var sb = new System.Text.StringBuilder(12);
        while (p < lineEnd)
        {
            if (IsIdentPart(s[p]))
            {
                sb.Append(s[p++]);
                continue;
            }

            if (TryConsumeLineSplice(s, p, out var next))
            {
                p = next;
                continue;
            }

            break;
        }

        return sb.ToString();
    }

    private static bool TryConsumeLineSplice(string s, int index, out int nextIndex)
    {
        var len = s.Length;
        if (index < len && s[index] == '\\')
        {
            if (index + 1 < len && s[index + 1] == '\n')
            {
                nextIndex = index + 2;
                return true;
            }

            if (index + 2 < len && s[index + 1] == '\r' && s[index + 2] == '\n')
            {
                nextIndex = index + 3;
                return true;
            }
        }

        nextIndex = index;
        return false;
    }

    private static bool TryPeekNextLogicalChar(string s, int index, out char ch, out int charPos)
    {
        var p = index;
        while (TryConsumeLineSplice(s, p, out var next))
        {
            p = next;
        }

        if (p < s.Length)
        {
            ch = s[p];
            charPos = p;
            return true;
        }

        ch = '\0';
        charPos = p;
        return false;
    }

    private static int SkipLineCommentEnd(string s, int startAfterSlashes)
    {
        var p = startAfterSlashes;
        var len = s.Length;
        while (p < len)
        {
            if (TryConsumeLineSplice(s, p, out var next))
            {
                p = next;
                continue;
            }

            if (s[p] == '\n')
            {
                return p;
            }

            p++;
        }

        return len;
    }

    private static int SkipBlockCommentEnd(string s, int startAfterStar)
    {
        var p = startAfterStar;
        var len = s.Length;
        while (p < len)
        {
            if (s[p] == '*' && TryPeekNextLogicalChar(s, p + 1, out var slash, out var slashPos) && slash == '/')
            {
                return slashPos + 1;
            }

            p++;
        }

        return len;
    }

    private static int SkipPreprocessingNumberEnd(string s, int start)
    {
        var p = start;
        var len = s.Length;
        if (p < len && s[p] == '.') p++;
        while (p < len)
        {
            if (TryConsumeLineSplice(s, p, out var next))
            {
                p = next;
                continue;
            }

            var ch = s[p];
            if (IsIdentPart(ch) || ch == '.')
            {
                p++;
                if (ch is 'e' or 'E' or 'p' or 'P' &&
                    TryPeekNextLogicalChar(s, p, out var sign, out var signPos) &&
                    sign is '+' or '-')
                {
                    p = signPos + 1;
                }
                continue;
            }

            if (ch == '\'' && TryPeekNextLogicalChar(s, p + 1, out var nextCh, out var nextPos) && IsIdentPart(nextCh))
            {
                p = nextPos + 1;
                continue;
            }

            break;
        }

        return p;
    }

    private static bool TryFindConditionalImportEnd(string s, int start, out int endExclusive)
    {
        endExclusive = start;
        var len = s.Length;
        var p = start;
        if (IsKeywordAt(s, p, "export"))
        {
            p = SkipWhitespaceAndComments(s, p + 6);
        }

        if (!IsKeywordAt(s, p, "import"))
        {
            return false;
        }

        p = SkipWhitespaceAndComments(s, p + 6);
        if (p >= len) return false;

        if (s[p] == '"')
        {
            p = ScanQuotedLiteral(s, p, '"');
        }
        else if (s[p] == '<')
        {
            var close = s.IndexOf('>', p + 1);
            if (close < 0) return false;
            for (var k = p + 1; k < close; k++)
            {
                if (s[k] is '\n' or ';') return false;
            }

            p = close + 1;
        }
        else
        {
            if (s[p] == ':')
            {
                p = SkipWhitespaceAndComments(s, p + 1);
            }

            if (p >= len || !IsIdentStart(s[p])) return false;
            while (true)
            {
                while (p < len)
                {
                    if (IsIdentPart(s[p])) { p++; continue; }
                    if (TryConsumeLineSplice(s, p, out var afterSp)) { p = afterSp; continue; }
                    break;
                }
                var next = SkipWhitespaceAndComments(s, p);
                if (next < len && s[next] == '.')
                {
                    p = SkipWhitespaceAndComments(s, next + 1);
                    if (p >= len || !IsIdentStart(s[p])) return false;
                    continue;
                }

                p = next;
                break;
            }
        }

        // 跳过可选 [[...]] 属性列表：正确处理引号字符串、注释、原始字符串与嵌套方括号
        while (true)
        {
            p = SkipWhitespaceAndComments(s, p);
            if (p < len && s[p] == '[' &&
                TryPeekNextLogicalChar(s, p + 1, out var secondB, out var secondPos) &&
                secondB == '[')
            {
                p = secondPos + 1;
                var depth = 2;
                while (p < len && depth > 0)
                {
                    if (TryConsumeLineSplice(s, p, out var next))
                    {
                        p = next;
                        continue;
                    }

                    var ch = s[p];
                    if (ch == '/' && TryPeekNextLogicalChar(s, p + 1, out var nc, out var np))
                    {
                        if (nc == '/')
                        {
                            p = SkipLineCommentEnd(s, np + 1);
                            continue;
                        }

                        if (nc == '*')
                        {
                            p = SkipBlockCommentEnd(s, np + 1);
                            continue;
                        }
                    }

                    if (ch >= '0' && ch <= '9')
                    {
                        p = SkipPreprocessingNumberEnd(s, p);
                        continue;
                    }

                    if (ch == '"')
                    {
                        p = ScanQuotedLiteral(s, p, '"');
                        continue;
                    }

                    if (ch == '\'')
                    {
                        p = ScanQuotedLiteral(s, p, '\'');
                        continue;
                    }

                    if (IsIdentStart(ch))
                    {
                        var idEnd = p + 1;
                        while (idEnd < len && IsIdentPart(s[idEnd])) idEnd++;
                        var idWord = s.AsSpan(p, idEnd - p);
                        if (idEnd < len && s[idEnd] == '"' && IsRawStringPrefixIdentifier(idWord))
                        {
                            var openParen = s.IndexOf('(', idEnd + 1);
                            if (openParen >= 0 && openParen - (idEnd + 1) <= 16)
                            {
                                var delim = s.Substring(idEnd + 1, openParen - (idEnd + 1));
                                if (!delim.Contains('\n') && !delim.Contains('\r') && !delim.Contains(' ') && !delim.Contains('\t') && !delim.Contains('\\'))
                                {
                                    var closing = $"){delim}\"";
                                    var closeIdx = s.IndexOf(closing, openParen + 1, StringComparison.Ordinal);
                                    p = closeIdx >= 0 ? closeIdx + closing.Length : len;
                                    continue;
                                }
                            }
                        }

                        p = idEnd;
                        continue;
                    }

                    if (ch == '[') depth++;
                    else if (ch == ']') depth--;
                    p++;
                }

                if (depth != 0) return false;
                continue;
            }

            break;
        }

        if (p < len && s[p] == ';')
        {
            endExclusive = p + 1;
            return true;
        }

        return false;
    }

    private static void AppendMaskedPreservingNewlines(System.Text.StringBuilder sb, string source, int start, int endExclusive)
    {
        for (var k = start; k < endExclusive; k++)
        {
            var ch = source[k];
            sb.Append(ch is '\r' or '\n' ? ch : ' ');
        }
    }

    private static bool IsRawStringPrefixIdentifier(ReadOnlySpan<char> word) =>
        word.SequenceEqual("R") ||
        word.SequenceEqual("LR") ||
        word.SequenceEqual("uR") ||
        word.SequenceEqual("UR") ||
        word.SequenceEqual("u8R");

    private static int ScanQuotedLiteral(string s, int start, char quote)
    {
        var i = start + 1;
        while (i < s.Length)
        {
            var ch = s[i++];
            if (ch == '\\' && i < s.Length)
            {
                if (s[i] == '\r' && i + 1 < s.Length && s[i + 1] == '\n')
                {
                    i += 2;
                    continue;
                }

                i++;
                continue;
            }

            if (ch == quote || ch == '\n')
            {
                break;
            }
        }

        return i;
    }

    private static int SkipWhitespaceAndComments(string s, int i)
    {
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c) || c == '\uFEFF')
            {
                i++;
                continue;
            }

            if (TryConsumeLineSplice(s, i, out var afterSplice))
            {
                i = afterSplice;
                continue;
            }

            if (c == '/' && TryPeekNextLogicalChar(s, i + 1, out var nextCh, out var nextPos))
            {
                if (nextCh == '/')
                {
                    var end = SkipLineCommentEnd(s, nextPos + 1);
                    i = end < s.Length ? end + 1 : s.Length;
                    continue;
                }

                if (nextCh == '*')
                {
                    i = SkipBlockCommentEnd(s, nextPos + 1);
                    continue;
                }
            }

            break;
        }

        return i;
    }

    private static bool IsKeywordAt(string s, int index, string keyword)
    {
        if (index + keyword.Length > s.Length)
        {
            return false;
        }

        if (string.CompareOrdinal(s, index, keyword, 0, keyword.Length) != 0)
        {
            return false;
        }

        var after = index + keyword.Length;
        return after >= s.Length || !IsIdentPart(s[after]);
    }

    private static bool IsIdentStart(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';

    private static bool IsIdentPart(char c) =>
        IsIdentStart(c) || (c >= '0' && c <= '9');

    internal static bool SupportsSignals(SupportedSyntaxLanguage kind) =>
        kind != SupportedSyntaxLanguage.None;

    internal static Language? TryGetLanguage(SupportedSyntaxLanguage kind) => GetOrLoadLanguage(kind);

    internal static string PrepareSourceForParsing(SupportedSyntaxLanguage kind, string sourceCode) =>
        kind == SupportedSyntaxLanguage.Cpp &&
        (sourceCode.Contains("export", StringComparison.Ordinal) ||
         (sourceCode.Contains('#') && sourceCode.Contains("import", StringComparison.Ordinal)))
            ? SanitizeCppModuleExports(sourceCode)
            : sourceCode;

    internal static bool HasRealSyntaxError(Node root, SupportedSyntaxLanguage language, string source) =>
        FindFirstRealSyntaxErrorLine(root, language, source).HasValue;

    internal static int? FindFirstRealSyntaxErrorLine(Node root, SupportedSyntaxLanguage language, string source)
    {
        if (!root.HasError) return null;

        var pending = new Stack<Node>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            // A whole-file ERROR can wrap more precise errors (e.g. unsafe C# casts).
            if (node.IsMissing || (node.IsError && !ReferenceEquals(node, root)))
                return Math.Max(1, node.StartPosition.Row + 1);
            var children = node.Children;
            // The bundled grammar hides MISSING _identifier_token inside a zero-width
            // identifier. The wrapper has HasError but does not expose IsMissing.
            if (language == SupportedSyntaxLanguage.CSharp &&
                node.Type == "element_binding_expression" && node.EndIndex == node.StartIndex + 2 &&
                node.EndIndex <= source.Length && source.AsSpan(node.StartIndex, 2).SequenceEqual("[]") &&
                children is [{ Type: "[", HasError: false }, { Type: "argument", HasError: true, IsError: false, IsMissing: false } argument,
                             { Type: "]", HasError: false }] &&
                argument.Children is [{ Type: "identifier", HasError: true, IsError: false, Children.Count: 0 } id] &&
                id.StartIndex == node.StartIndex + 1 && id.EndIndex == id.StartIndex &&
                argument.StartIndex == id.StartIndex && argument.EndIndex == id.EndIndex)
                continue;

            var before = pending.Count;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                var child = children[i];
                if (child.HasError || child.IsError || child.IsMissing) pending.Push(child);
            }
            if (pending.Count == before) return Math.Max(1, node.StartPosition.Row + 1);
        }
        return root.IsError ? Math.Max(1, root.StartPosition.Row + 1) : null;
    }
}
