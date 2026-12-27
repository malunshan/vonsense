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
    // 仅单文件发布时由宿主提供。识别语言和筛选路径均不触发原生库加载。
    internal static Action<SupportedSyntaxLanguage>? PrepareNativeLanguage { get; set; }

    public static SupportedSyntaxLanguage DetectLanguage(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".c" => SupportedSyntaxLanguage.C,
            ".h" or ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hh" or ".hxx" or ".ipp"
                or ".cppm" or ".ixx" or ".ccm" or ".cxxm" or ".c++m" or ".mpp" or ".inl" or ".tpp" => SupportedSyntaxLanguage.Cpp,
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

            var parseText = langKind == SupportedSyntaxLanguage.Cpp &&
                            sourceCode.Contains("export", StringComparison.Ordinal)
                ? SanitizeCppModuleExports(sourceCode)
                : sourceCode;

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
            PrepareNativeLanguage?.Invoke(k);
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
    /// tree-sitter-cpp 无法解析 export class/namespace/template/func 等 C++20 导出声明，
    /// 在不改变行号与列号的前提下，仅对非 export module/import 的声明级 export 关键字做无损遮罩。
    /// </summary>
    private static string SanitizeCppModuleExports(string source)
    {
        var sb = new System.Text.StringBuilder(source.Length + 32);
        var len = source.Length;
        var i = 0;

        while (i < len)
        {
            var c = source[i];

            if (c == '/' && i + 1 < len)
            {
                if (source[i + 1] == '/')
                {
                    var end = source.IndexOf('\n', i);
                    if (end < 0) end = len;
                    sb.Append(source, i, end - i);
                    i = end;
                    continue;
                }

                if (source[i + 1] == '*')
                {
                    var close = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    var end = close >= 0 ? close + 2 : len;
                    sb.Append(source, i, end - i);
                    i = end;
                    continue;
                }
            }

            if (c == 'R' && i + 1 < len && source[i + 1] == '"' && IsRawStringPrefix(source, i))
            {
                var openParen = source.IndexOf('(', i + 2);
                if (openParen >= 0 && openParen - (i + 2) <= 16)
                {
                    var delim = source.Substring(i + 2, openParen - (i + 2));
                    if (!delim.Contains('\n') && !delim.Contains(' ') && !delim.Contains('\\'))
                    {
                        var closing = $"){delim}\"";
                        var closeIdx = source.IndexOf(closing, openParen + 1, StringComparison.Ordinal);
                        var end = closeIdx >= 0 ? closeIdx + closing.Length : len;
                        sb.Append(source, i, end - i);
                        i = end;
                        continue;
                    }
                }
            }

            if (c == '"' || c == '\'')
            {
                var end = ScanQuotedLiteral(source, i, c);
                sb.Append(source, i, end - i);
                i = end;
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

                i = end;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static bool IsRawStringPrefix(string s, int rIndex)
    {
        if (rIndex == 0) return true;
        var prev = s[rIndex - 1];
        if (!IsIdentPart(prev)) return true;
        if (prev is 'L' or 'u' or 'U')
        {
            return rIndex == 1 || !IsIdentPart(s[rIndex - 2]);
        }

        if (prev == '8' && rIndex >= 2 && s[rIndex - 2] == 'u')
        {
            return rIndex == 2 || !IsIdentPart(s[rIndex - 3]);
        }

        return false;
    }

    private static int ScanQuotedLiteral(string s, int start, char quote)
    {
        var i = start + 1;
        while (i < s.Length)
        {
            var ch = s[i++];
            if (ch == '\\' && i < s.Length)
            {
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
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < s.Length)
            {
                if (s[i + 1] == '/')
                {
                    var nl = s.IndexOf('\n', i);
                    i = nl >= 0 ? nl + 1 : s.Length;
                    continue;
                }

                if (s[i + 1] == '*')
                {
                    var close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = close >= 0 ? close + 2 : s.Length;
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

    internal static Language? TryGetLanguage(SupportedSyntaxLanguage kind) => GetOrLoadLanguage(kind);

    internal static string PrepareSourceForParsing(SupportedSyntaxLanguage kind, string sourceCode) =>
        kind == SupportedSyntaxLanguage.Cpp && sourceCode.Contains("export", StringComparison.Ordinal)
            ? SanitizeCppModuleExports(sourceCode)
            : sourceCode;
}
