using System.Text;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Intelligence.Dependencies.Extractors;

/// <summary>
/// 确定性单趟词法扫描器：完整提取 C/C++ #include "..." / <...> / 宏包含，
/// 以及 C++20 Modules 声明（module; / module :private; / export module / module / 分区）与
/// 导入（import / export import 主模块、分区、本地与系统头文件单元），并精准标注条件编译分支。
/// </summary>
public sealed class CppIncludeDependencyExtractor : IDependencyExtractor
{
    public const int CurrentRuleVersion = 2;

    // 防止单文件深层条件嵌套或极端大文件造成内存放大
    internal const int MaxSingleFileDeclarations = 8_192;
    internal const int MaxSingleFileModuleDeclarations = 64;
    public const int MaxCppModuleIdentifierLength = 512;
    internal const int MaxConditionDisplayDepth = 16;
    internal const int MaxConditionExpressionChars = 240;
    private const int MaxPreprocessorLogicalLineChars = 512;

    public string Id => "cpp.include";
    public int RuleVersion => CurrentRuleVersion;

    public bool CanExtract(string filePath) =>
        TreeSitterSymbolExtractor.DetectLanguage(filePath) is SupportedSyntaxLanguage.C or SupportedSyntaxLanguage.Cpp;

    public string GetCacheVariant(string filePath) =>
        TreeSitterSymbolExtractor.DetectLanguage(filePath) == SupportedSyntaxLanguage.C ? "c" : "cpp";

    public RawExtractionResult Extract(string filePath, string content, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return RawExtractionResult.Empty(Id, RuleVersion);
        }

        var langKind = TreeSitterSymbolExtractor.DetectLanguage(filePath);
        if (langKind is not (SupportedSyntaxLanguage.C or SupportedSyntaxLanguage.Cpp))
        {
            return RawExtractionResult.Empty(Id, RuleVersion);
        }

        var enableCpp20Modules = langKind == SupportedSyntaxLanguage.Cpp;
        var declarations = new List<RawDependencyDeclaration>();
        var declaredModules = new List<RawCppModuleDeclaration>();
        var conditions = new ConditionStackTracker();
        var budgetExceeded = false;

        var len = content.Length;
        var i = 0;
        var line = 1;
        var atLineStart = true;
        var atStatementStart = true;
        var braceDepth = 0;
        var inPrivateFragment = false;
        var iterCount = 0;

        while (i < len && !budgetExceeded)
        {
            if ((++iterCount & 4095) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var c = content[i];

            if (c == '\n')
            {
                i++;
                line++;
                atLineStart = true;
                continue;
            }

            if (c is ' ' or '\t' or '\r' or '\uFEFF')
            {
                i++;
                continue;
            }

            // ISO C++ Phase 2 物理行续接：反斜杠 + 换行（不改变 atLineStart / atStatementStart）
            if (TryConsumeLineSplice(content, i, out var afterSplice))
            {
                i = afterSplice;
                line++;
                continue;
            }

            // 跳过单行与多行注释（// 注释支持反斜杠续行）
            if (c == '/' && TryPeekNextLogicalChar(content, i + 1, line, out var nextCh, out var nextChPos, out var nextChLine))
            {
                if (nextCh == '/')
                {
                    (i, line) = SkipLineComment(content, nextChPos + 1, nextChLine);
                    continue;
                }

                if (nextCh == '*')
                {
                    (i, line) = SkipBlockComment(content, nextChPos + 1, nextChLine);
                    continue;
                }
            }

            // 预处理指令（支持反斜杠续行、数字分隔符、多行原始字符串、跨行 /*...*/ 块注释、条件栈与 #include；#define 等其他指令整逻辑行跳过）
            if (atLineStart && c == '#')
            {
                var directiveLine = line;
                var (nextIdx, nextLine, logicalLine) = ReadLogicalPreprocessorLine(content, i, line, ct);
                ProcessPreprocessorDirective(logicalLine, directiveLine, conditions, declarations, declaredModules, ref budgetExceeded);
                i = nextIdx;
                line = nextLine;
                atLineStart = true;
                continue;
            }

            atLineStart = false;

            // 单趟正向消费完整 C++ preprocessing number（含 0x/0b/小数/科学计数法 e+/p- 与数字分隔符 '）
            // 彻底消除数字分隔符 O(n^2) 回扫，且不误伤 u8'{' / L'a' 等前缀字符字面量
            if ((c >= '0' && c <= '9') ||
                (c == '.' && i + 1 < len && content[i + 1] >= '0' && content[i + 1] <= '9'))
            {
                (i, line) = SkipPreprocessingNumber(content, i, line, ct);
                atStatementStart = false;
                continue;
            }

            // 普通字符串字面量
            if (c == '"')
            {
                (i, line) = SkipQuotedLiteral(content, i, line, '"');
                atStatementStart = false;
                continue;
            }

            // 字符字面量
            if (c == '\'')
            {
                (i, line) = SkipQuotedLiteral(content, i, line, '\'');
                atStatementStart = false;
                continue;
            }

            if (c == '{')
            {
                braceDepth++;
                atStatementStart = false;
                i++;
                continue;
            }

            if (c == '}')
            {
                if (braceDepth > 0) braceDepth--;
                if (braceDepth == 0) atStatementStart = true;
                i++;
                continue;
            }

            if (c == ';')
            {
                if (braceDepth == 0) atStatementStart = true;
                i++;
                continue;
            }

            if (IsIdentStart(c))
            {
                var wordStart = i;
                var wordLine = line;
                var (wordText, wordEnd, wordEndLine) = ReadLogicalIdentifier(content, wordStart, wordLine);

                // 带编码前缀或无前缀的 C++ 原始字符串：R"(...)" / LR"(...)" / uR"(...)" / UR"(...)" / u8R"(...)"
                // 原始字符串内部不做 Phase 2 行续接拼接
                if (wordEnd < len && content[wordEnd] == '"' && IsRawStringPrefixIdentifier(wordText))
                {
                    if (TrySkipRawString(content, wordEnd - 1, wordEndLine, out var rawEnd, out var rawLine))
                    {
                        i = rawEnd;
                        line = rawLine;
                        atStatementStart = false;
                        continue;
                    }
                }

                if (enableCpp20Modules && braceDepth == 0 && atStatementStart)
                {
                    if (string.Equals(wordText, "export", StringComparison.Ordinal))
                    {
                        var (afterExport, afterExportLine) = SkipTrivia(content, wordEnd, wordEndLine);
                        if (afterExport < len && IsIdentStart(content[afterExport]))
                        {
                            var (nextWord, nextWordEnd, nextWordLine) = ReadLogicalIdentifier(content, afterExport, afterExportLine);
                            if (string.Equals(nextWord, "module", StringComparison.Ordinal) &&
                                TryParseModuleDeclaration(
                                    content,
                                    wordStart,
                                    wordLine,
                                    nextWordEnd,
                                    nextWordLine,
                                    isExported: true,
                                    inPrivateFragment,
                                    conditions,
                                    declaredModules,
                                    declarations,
                                    ref budgetExceeded,
                                    out var stmtEnd,
                                    out var stmtLine))
                            {
                                i = stmtEnd;
                                line = stmtLine;
                                atStatementStart = true;
                                continue;
                            }

                            if (string.Equals(nextWord, "import", StringComparison.Ordinal) &&
                                TryParseImportDeclaration(
                                    content,
                                    wordStart,
                                    wordLine,
                                    nextWordEnd,
                                    nextWordLine,
                                    isReExport: true,
                                    conditions,
                                    declaredModules,
                                    declarations,
                                    ref budgetExceeded,
                                    out var impEnd,
                                    out var impLine))
                            {
                                i = impEnd;
                                line = impLine;
                                atStatementStart = true;
                                continue;
                            }
                        }
                    }
                    else if (string.Equals(wordText, "module", StringComparison.Ordinal))
                    {
                        if (TryParseModuleDeclaration(
                                content,
                                wordStart,
                                wordLine,
                                wordEnd,
                                wordEndLine,
                                isExported: false,
                                inPrivateFragment,
                                conditions,
                                declaredModules,
                                declarations,
                                ref budgetExceeded,
                                out var stmtEnd,
                                out var stmtLine,
                                out var enteredPrivate))
                        {
                            if (enteredPrivate)
                            {
                                inPrivateFragment = true;
                            }

                            i = stmtEnd;
                            line = stmtLine;
                            atStatementStart = true;
                            continue;
                        }
                    }
                    else if (string.Equals(wordText, "import", StringComparison.Ordinal))
                    {
                        if (TryParseImportDeclaration(
                                content,
                                wordStart,
                                wordLine,
                                wordEnd,
                                wordEndLine,
                                isReExport: false,
                                conditions,
                                declaredModules,
                                declarations,
                                ref budgetExceeded,
                                out var impEnd,
                                out var impLine))
                        {
                            i = impEnd;
                            line = impLine;
                            atStatementStart = true;
                            continue;
                        }
                    }
                }

                i = wordEnd;
                line = wordEndLine;
                atStatementStart = false;
                continue;
            }

            atStatementStart = false;
            i++;
        }

        if (budgetExceeded)
        {
            var rawFile = filePath.Length <= 160 ? filePath : filePath[..160];
            declarations.Add(new RawDependencyDeclaration(
                DependencyReferenceKind.CppInclude,
                DependencyLayer.Verified,
                rawFile,
                string.Empty,
                line,
                UnresolvedHint: UnresolvedReason.BudgetExceeded,
                UnresolvedDetail: $"Single-file declaration, module, or identifier limit reached ({MaxSingleFileDeclarations} decls / {MaxSingleFileModuleDeclarations} modules / {MaxCppModuleIdentifierLength} chars)"));
        }

        var estimatedBytes = EstimateResultBytes(declarations, declaredModules);
        return new RawExtractionResult(
            Id,
            RuleVersion,
            declarations,
            [],
            HasSyntaxErrors: false,
            EstimatedBytes: estimatedBytes,
            DeclaredCppModule: declaredModules.Count > 0 ? declaredModules[0] : null,
            DeclaredCppModules: declaredModules.Count > 0 ? declaredModules : null);
    }

    private static int EstimateResultBytes(
        List<RawDependencyDeclaration> declarations,
        List<RawCppModuleDeclaration> declaredModules)
    {
        long total = 128;
        var seenConditionStrings = new HashSet<string>(ReferenceEqualityComparer.Instance);

        foreach (var d in declarations)
        {
            total += 128 + d.RawText.Length * 2L + d.Specifier.Length * 2L;
            if (!string.IsNullOrEmpty(d.UnresolvedDetail))
            {
                total += 24 + d.UnresolvedDetail.Length * 2L;
            }

            if (d.ConditionExpression is { Length: > 0 } cond && seenConditionStrings.Add(cond))
            {
                total += 32 + cond.Length * 2L;
            }
        }

        foreach (var m in declaredModules)
        {
            total += 96 + m.ModuleName.Length * 2L + (m.PartitionName?.Length ?? 0) * 2L + m.RawText.Length * 2L;
            if (m.ConditionExpression is { Length: > 0 } cond && seenConditionStrings.Add(cond))
            {
                total += 32 + cond.Length * 2L;
            }
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    private static bool TryAddDeclaration(
        List<RawDependencyDeclaration> declarations,
        List<RawCppModuleDeclaration> declaredModules,
        RawDependencyDeclaration item,
        ref bool budgetExceeded)
    {
        if (declarations.Count + declaredModules.Count >= MaxSingleFileDeclarations)
        {
            budgetExceeded = true;
            return false;
        }

        declarations.Add(item);
        return true;
    }

    private static bool TryAddModuleDeclaration(
        List<RawCppModuleDeclaration> declaredModules,
        List<RawDependencyDeclaration> declarations,
        RawCppModuleDeclaration item,
        ref bool budgetExceeded)
    {
        if (declaredModules.Count >= MaxSingleFileModuleDeclarations ||
            declarations.Count + declaredModules.Count >= MaxSingleFileDeclarations)
        {
            budgetExceeded = true;
            return false;
        }

        declaredModules.Add(item);
        return true;
    }

    private static bool TryParseModuleDeclaration(
        string content,
        int stmtStart,
        int stmtLine,
        int afterModuleKwPos,
        int afterModuleKwLine,
        bool isExported,
        bool inPrivateFragment,
        ConditionStackTracker conditions,
        List<RawCppModuleDeclaration> declaredModules,
        List<RawDependencyDeclaration> declarations,
        ref bool budgetExceeded,
        out int endPos,
        out int endLine) =>
        TryParseModuleDeclaration(
            content, stmtStart, stmtLine, afterModuleKwPos, afterModuleKwLine,
            isExported, inPrivateFragment, conditions,
            declaredModules, declarations, ref budgetExceeded,
            out endPos, out endLine, out _);

    private static bool TryParseModuleDeclaration(
        string content,
        int stmtStart,
        int stmtLine,
        int afterModuleKwPos,
        int afterModuleKwLine,
        bool isExported,
        bool inPrivateFragment,
        ConditionStackTracker conditions,
        List<RawCppModuleDeclaration> declaredModules,
        List<RawDependencyDeclaration> declarations,
        ref bool budgetExceeded,
        out int endPos,
        out int endLine,
        out bool enteredPrivateFragment)
    {
        endPos = stmtStart;
        endLine = stmtLine;
        enteredPrivateFragment = false;

        var len = content.Length;
        var (p, l) = SkipTrivia(content, afterModuleKwPos, afterModuleKwLine);
        if (p >= len) return false;

        // 1. 全局模块片段：module;
        if (!isExported && content[p] == ';')
        {
            endPos = p + 1;
            endLine = l;
            return true;
        }

        // 2. 私有模块片段：module :private;
        if (!isExported && content[p] == ':')
        {
            var (pPriv, lPriv) = SkipTrivia(content, p + 1, l);
            if (pPriv < len && IsIdentStart(content[pPriv]))
            {
                var (privWord, privEnd, privLine) = ReadLogicalIdentifier(content, pPriv, lPriv);
                if (string.Equals(privWord, "private", StringComparison.Ordinal))
                {
                    var (pSemi, lSemi) = SkipTrivia(content, privEnd, privLine);
                    if (pSemi < len && content[pSemi] == ';')
                    {
                        enteredPrivateFragment = true;
                        endPos = pSemi + 1;
                        endLine = lSemi;
                        return true;
                    }
                }
            }

            return false;
        }

        // 3. 具名模块声明：(export)? module A.B (:P.Q)? ([[attr]])* ;
        if (!TryReadDottedIdentifier(content, p, l, MaxCppModuleIdentifierLength, out var moduleName, out p, out l, out var identExceeded))
        {
            if (identExceeded)
            {
                budgetExceeded = true;
                endPos = p;
                endLine = l;
                return true;
            }

            return false;
        }

        string? partitionName = null;
        (p, l) = SkipTrivia(content, p, l);
        if (p < len && content[p] == ':')
        {
            // 排除 :: 作用域操作符（如 module::foo()）
            if (TryPeekNextLogicalChar(content, p + 1, l, out var afterColon, out _, out _) && afterColon == ':')
            {
                return false;
            }

            (p, l) = SkipTrivia(content, p + 1, l);
            if (!TryReadDottedIdentifier(content, p, l, MaxCppModuleIdentifierLength, out partitionName, out p, out l, out var partExceeded))
            {
                if (partExceeded)
                {
                    budgetExceeded = true;
                    endPos = p;
                    endLine = l;
                    return true;
                }

                return false;
            }
        }

        if (!TrySkipAttributesAndSemicolon(content, p, l, out var semiEnd, out var semiLine))
        {
            return false;
        }

        var rawText = CompactSingleLine(content, stmtStart, semiEnd);
        var isConditional = conditions.HasConditions;
        var condExpr = conditions.GetExpression();

        // 在非私有模块片段内记录所有模块声明（含多分支 #if/#else 下的多个候选所有者），受单文件上限约束
        if (!inPrivateFragment)
        {
            if (!TryAddModuleDeclaration(
                    declaredModules,
                    declarations,
                    new RawCppModuleDeclaration(
                        moduleName,
                        partitionName,
                        isExported,
                        stmtLine,
                        rawText,
                        isConditional,
                        condExpr),
                    ref budgetExceeded))
            {
                endPos = semiEnd;
                endLine = semiLine;
                return true;
            }
        }

        // 模块实现单元（无 export 且无分区：module foo.bar;）隐式依赖主模块接口 export module foo.bar;
        // 内部实现分区（module foo.bar:part;）绝不自动反向连边主模块，避免与主模块 import :part; 产生虚假环。
        if (!inPrivateFragment && !isExported && partitionName is null)
        {
            TryAddDeclaration(
                declarations,
                declaredModules,
                new RawDependencyDeclaration(
                    DependencyReferenceKind.CppModuleImplementationOf,
                    DependencyLayer.Verified,
                    rawText,
                    moduleName,
                    stmtLine,
                    isConditional,
                    condExpr),
                ref budgetExceeded);
        }

        endPos = semiEnd;
        endLine = semiLine;
        return true;
    }

    private static bool TryParseImportDeclaration(
        string content,
        int stmtStart,
        int stmtLine,
        int afterImportKwPos,
        int afterImportKwLine,
        bool isReExport,
        ConditionStackTracker conditions,
        List<RawCppModuleDeclaration> declaredModules,
        List<RawDependencyDeclaration> declarations,
        ref bool budgetExceeded,
        out int endPos,
        out int endLine)
    {
        endPos = stmtStart;
        endLine = stmtLine;

        var len = content.Length;
        var (p, l) = SkipTrivia(content, afterImportKwPos, afterImportKwLine);
        if (p >= len) return false;

        var isConditional = conditions.HasConditions;
        var condExpr = conditions.GetExpression();

        // 1. 本地头文件单元：import "local.hpp";
        if (content[p] == '"')
        {
            var quoteStart = p;
            var (afterQuote, afterLine) = SkipQuotedLiteral(content, p, l, '"');
            if (afterQuote <= quoteStart + 1 || content[afterQuote - 1] != '"')
            {
                return false;
            }

            if (!TrySkipAttributesAndSemicolon(content, afterQuote, afterLine, out var semiEnd, out var semiLine))
            {
                return false;
            }

            var inner = UnspliceString(content.Substring(quoteStart + 1, afterQuote - quoteStart - 2)).Trim().Replace('\\', '/');
            var rawText = CompactSingleLine(content, stmtStart, semiEnd);
            TryAddDeclaration(
                declarations,
                declaredModules,
                new RawDependencyDeclaration(
                    DependencyReferenceKind.CppHeaderUnitImport,
                    DependencyLayer.Verified,
                    rawText,
                    inner,
                    stmtLine,
                    isConditional,
                    condExpr,
                    IsReExport: isReExport),
                ref budgetExceeded);
            endPos = semiEnd;
            endLine = semiLine;
            return true;
        }

        // 2. 系统头文件单元：import <vector>;
        if (content[p] == '<')
        {
            var close = content.IndexOf('>', p + 1);
            if (close < 0) return false;
            for (var k = p + 1; k < close; k++)
            {
                if (content[k] is '\n' or '\r' or ';') return false;
            }

            if (!TrySkipAttributesAndSemicolon(content, close + 1, l, out var semiEnd, out var semiLine))
            {
                return false;
            }

            var inner = content.Substring(p + 1, close - p - 1).Trim();
            var rawText = CompactSingleLine(content, stmtStart, semiEnd);
            TryAddDeclaration(
                declarations,
                declaredModules,
                new RawDependencyDeclaration(
                    DependencyReferenceKind.CppHeaderUnitImport,
                    DependencyLayer.Verified,
                    rawText,
                    inner,
                    stmtLine,
                    isConditional,
                    condExpr,
                    UnresolvedHint: UnresolvedReason.External,
                    UnresolvedDetail: "System or external header unit (<...>)",
                    IsReExport: isReExport),
                ref budgetExceeded);
            endPos = semiEnd;
            endLine = semiLine;
            return true;
        }

        // 3. 同模块分区导入：import :part; / export import :sub.part;
        if (content[p] == ':')
        {
            if (TryPeekNextLogicalChar(content, p + 1, l, out var afterColon, out _, out _) && afterColon == ':')
            {
                return false;
            }

            (p, l) = SkipTrivia(content, p + 1, l);
            if (!TryReadDottedIdentifier(content, p, l, MaxCppModuleIdentifierLength, out var partitionName, out p, out l, out var partExceeded))
            {
                if (partExceeded)
                {
                    budgetExceeded = true;
                    endPos = p;
                    endLine = l;
                    return true;
                }

                return false;
            }

            if (!TrySkipAttributesAndSemicolon(content, p, l, out var semiEnd, out var semiLine))
            {
                return false;
            }

            var rawText = CompactSingleLine(content, stmtStart, semiEnd);
            TryAddDeclaration(
                declarations,
                declaredModules,
                new RawDependencyDeclaration(
                    DependencyReferenceKind.CppModulePartitionImport,
                    DependencyLayer.Verified,
                    rawText,
                    partitionName,
                    stmtLine,
                    isConditional,
                    condExpr,
                    IsReExport: isReExport),
                ref budgetExceeded);
            endPos = semiEnd;
            endLine = semiLine;
            return true;
        }

        // 4. 具名主模块导入：import foo.bar; / export import foo.bar;
        if (!TryReadDottedIdentifier(content, p, l, MaxCppModuleIdentifierLength, out var moduleName, out p, out l, out var modExceeded))
        {
            if (modExceeded)
            {
                budgetExceeded = true;
                endPos = p;
                endLine = l;
                return true;
            }

            return false;
        }

        if (!TrySkipAttributesAndSemicolon(content, p, l, out var modSemiEnd, out var modSemiLine))
        {
            return false;
        }

        var modRawText = CompactSingleLine(content, stmtStart, modSemiEnd);
        TryAddDeclaration(
            declarations,
            declaredModules,
            new RawDependencyDeclaration(
                DependencyReferenceKind.CppModuleImport,
                DependencyLayer.Verified,
                modRawText,
                moduleName,
                stmtLine,
                isConditional,
                condExpr,
                IsReExport: isReExport),
            ref budgetExceeded);
        endPos = modSemiEnd;
        endLine = modSemiLine;
        return true;
    }

    private static void ProcessPreprocessorDirective(
        string cleanedLogicalLine,
        int lineNumber,
        ConditionStackTracker conditions,
        List<RawDependencyDeclaration> declarations,
        List<RawCppModuleDeclaration> declaredModules,
        ref bool budgetExceeded)
    {
        var stripped = cleanedLogicalLine.Trim();
        if (stripped.Length == 0 || stripped[0] != '#')
        {
            return;
        }

        var p = 1;
        while (p < stripped.Length && stripped[p] is ' ' or '\t') p++;
        var nameStart = p;
        while (p < stripped.Length && IsIdentPart(stripped[p])) p++;
        if (p == nameStart)
        {
            return;
        }

        var directive = stripped[nameStart..p];
        var rest = stripped[p..].Trim();

        switch (directive)
        {
            case "if":
            case "ifdef":
            case "ifndef":
                conditions.Push(BuildConditionLabel(stripped));
                return;

            case "elif":
            case "elifdef":
            case "elifndef":
            case "else":
                conditions.ReplaceTop(directive == "else" ? "#else" : BuildConditionLabel(stripped));
                return;

            case "endif":
                conditions.Pop();
                return;

            case "include":
                ExtractIncludeDirective(stripped, rest, lineNumber, conditions, declarations, declaredModules, ref budgetExceeded);
                return;
        }
    }

    private static void ExtractIncludeDirective(
        string rawDirective,
        string rest,
        int lineNumber,
        ConditionStackTracker conditions,
        List<RawDependencyDeclaration> results,
        List<RawCppModuleDeclaration> declaredModules,
        ref bool budgetExceeded)
    {
        var rawText = FirstLine(rawDirective);
        var isConditional = conditions.HasConditions;
        var condExpr = conditions.GetExpression();

        if (string.IsNullOrEmpty(rest))
        {
            TryAddDeclaration(
                results,
                declaredModules,
                new RawDependencyDeclaration(
                    DependencyReferenceKind.CppInclude,
                    DependencyLayer.Verified,
                    rawText,
                    string.Empty,
                    lineNumber,
                    isConditional,
                    condExpr,
                    UnresolvedHint: UnresolvedReason.DynamicOrMacro,
                    UnresolvedDetail: "Unrecognized #include directive"),
                ref budgetExceeded);
            return;
        }

        if (rest[0] == '"')
        {
            var close = rest.IndexOf('"', 1);
            if (close > 0)
            {
                var inner = rest[1..close].Trim().Replace('\\', '/');
                TryAddDeclaration(
                    results,
                    declaredModules,
                    new RawDependencyDeclaration(
                        DependencyReferenceKind.CppInclude,
                        DependencyLayer.Verified,
                        rawText,
                        inner,
                        lineNumber,
                        isConditional,
                        condExpr),
                    ref budgetExceeded);
                return;
            }
        }
        else if (rest[0] == '<')
        {
            var close = rest.IndexOf('>', 1);
            if (close > 0)
            {
                var inner = rest[1..close].Trim();
                TryAddDeclaration(
                    results,
                    declaredModules,
                    new RawDependencyDeclaration(
                        DependencyReferenceKind.CppInclude,
                        DependencyLayer.Verified,
                        rawText,
                        inner,
                        lineNumber,
                        isConditional,
                        condExpr,
                        UnresolvedHint: UnresolvedReason.External,
                        UnresolvedDetail: "System or external include path (<...>)"),
                    ref budgetExceeded);
                return;
            }
        }

        TryAddDeclaration(
            results,
            declaredModules,
            new RawDependencyDeclaration(
                DependencyReferenceKind.CppInclude,
                DependencyLayer.Verified,
                rawText,
                rest,
                lineNumber,
                isConditional,
                condExpr,
                UnresolvedHint: UnresolvedReason.DynamicOrMacro,
                UnresolvedDetail: "Macro or computed #include"),
            ref budgetExceeded);
    }

    /// <summary>
    /// O(n) 零回扫读取完整预处理指令逻辑行：正确处理反斜杠续行、数字分隔符（1'000）、多行原始字符串（R"(...)"）、
    /// 字符串/字符字面量、// 续行注释与跨多行 /* ... */ 块注释，同步精确维护物理行号。
    /// </summary>
    private static (int NextIdx, int NextLine, string CleanedLogicalLine) ReadLogicalPreprocessorLine(
        string content,
        int start,
        int startLine,
        CancellationToken ct)
    {
        var sb = new StringBuilder(64);
        var i = start;
        var line = startLine;
        var len = content.Length;
        var inString = false;
        var inChar = false;
        var inAngles = false;
        // 3 态指令名识别：0=AfterHash, 1=ReadingName(由 ReadLogicalIdentifier 一次完成), 2=Done
        var directiveState = 0;
        var isIncludeDirective = false;
        var iter = 0;

        if (i < len && content[i] == '#')
        {
            sb.Append('#');
            i++;
        }

        while (i < len)
        {
            if ((++iter & 4095) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (TryConsumeLineSplice(content, i, out var afterSplice))
            {
                i = afterSplice;
                line++;
                continue;
            }

            var c = content[i];
            if (c == '\n')
            {
                i++;
                line++;
                break;
            }

            if (c == '\r')
            {
                i++;
                continue;
            }

            if (!inString && !inChar && !inAngles && c == '/' &&
                TryPeekNextLogicalChar(content, i + 1, line, out var nextCh, out var nextChPos, out var nextChLine))
            {
                if (nextCh == '/')
                {
                    (i, line) = SkipLineComment(content, nextChPos + 1, nextChLine);
                    if (i < len && content[i] == '\n')
                    {
                        i++;
                        line++;
                    }
                    break;
                }

                if (nextCh == '*')
                {
                    // 跨行块注释完整跳过（不终止当前预处理指令行，直到匹配 */ 后继续）
                    (i, line) = SkipBlockComment(content, nextChPos + 1, nextChLine);
                    if (directiveState == 2 && sb.Length < MaxPreprocessorLogicalLineChars)
                    {
                        sb.Append(' ');
                    }
                    continue;
                }
            }

            if (inString)
            {
                if (sb.Length < MaxPreprocessorLogicalLineChars || isIncludeDirective) sb.Append(c);
                i++;
                if (c == '\\' && i < len && content[i] != '\n')
                {
                    if (sb.Length < MaxPreprocessorLogicalLineChars || isIncludeDirective) sb.Append(content[i]);
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (inChar)
            {
                if (sb.Length < MaxPreprocessorLogicalLineChars) sb.Append(c);
                i++;
                if (c == '\\' && i < len && content[i] != '\n')
                {
                    if (sb.Length < MaxPreprocessorLogicalLineChars) sb.Append(content[i]);
                    i++;
                }
                else if (c == '\'')
                {
                    inChar = false;
                }
                continue;
            }

            if (inAngles)
            {
                if (sb.Length < MaxPreprocessorLogicalLineChars || isIncludeDirective) sb.Append(c);
                i++;
                if (c == '>')
                {
                    inAngles = false;
                }
                continue;
            }

            // # 之后跳过任意数量空白，O(1) 额外分配（防 8,000 空格 O(n^2) 放大）
            if (directiveState == 0 && c is ' ' or '\t')
            {
                i++;
                continue;
            }

            // 数字字面量（含 1'000 / 0xFF'AA / 0b1010'0101）：正向消费，绝不让数字分隔符误开启 inChar
            if ((c >= '0' && c <= '9') ||
                (c == '.' && TryPeekNextLogicalChar(content, i + 1, line, out var nextDigit, out _, out _) &&
                 nextDigit is >= '0' and <= '9'))
            {
                directiveState = 2;
                var numStart = i;
                var (numEnd, numLine) = SkipPreprocessingNumber(content, i, line, ct);
                if (sb.Length < MaxPreprocessorLogicalLineChars)
                {
                    var take = Math.Min(numEnd - numStart, MaxPreprocessorLogicalLineChars - sb.Length);
                    sb.Append(content, numStart, take);
                }

                i = numEnd;
                line = numLine;
                continue;
            }

            // 标识符（首个标识符即为指令名；R/LR/uR/UR/u8R 紧跟 " 时完整跳过多行原始字符串）
            if (IsIdentStart(c))
            {
                var (ident, identEnd, identLine) = ReadLogicalIdentifier(content, i, line);
                if (directiveState == 0)
                {
                    directiveState = 2;
                    isIncludeDirective = string.Equals(ident, "include", StringComparison.Ordinal);
                    if (sb.Length < MaxPreprocessorLogicalLineChars)
                    {
                        sb.Append(ident);
                    }

                    i = identEnd;
                    line = identLine;
                    continue;
                }

                if (identEnd < len && content[identEnd] == '"' && IsRawStringPrefixIdentifier(ident) &&
                    TrySkipRawString(content, identEnd - 1, identLine, out var rawEnd, out var rawLine))
                {
                    if (sb.Length < MaxPreprocessorLogicalLineChars)
                    {
                        sb.Append(' ');
                    }

                    i = rawEnd;
                    line = rawLine;
                    continue;
                }

                if (sb.Length < MaxPreprocessorLogicalLineChars || isIncludeDirective)
                {
                    sb.Append(ident);
                }

                i = identEnd;
                line = identLine;
                continue;
            }

            directiveState = 2;

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '\'')
            {
                inChar = true;
            }
            else if (c == '<' && isIncludeDirective)
            {
                inAngles = true;
            }

            if (sb.Length < MaxPreprocessorLogicalLineChars || isIncludeDirective)
            {
                sb.Append(c);
            }

            i++;
        }

        return (i, line, sb.ToString());
    }

    private static bool TryReadDottedIdentifier(
        string content,
        int start,
        int startLine,
        int maxTotalLength,
        out string identifier,
        out int endPos,
        out int endLine,
        out bool exceededLengthLimit)
    {
        identifier = string.Empty;
        endPos = start;
        endLine = startLine;
        exceededLengthLimit = false;

        var len = content.Length;
        var (p, l) = SkipTrivia(content, start, startLine);
        if (p >= len || !IsIdentStart(content[p]))
        {
            return false;
        }

        var sb = new StringBuilder();
        while (true)
        {
            var dotOverhead = sb.Length > 0 ? 1 : 0;
            var remaining = maxTotalLength - sb.Length - dotOverhead;
            if (remaining <= 0)
            {
                exceededLengthLimit = true;
                endPos = p;
                endLine = l;
                return false;
            }

            var (seg, segEnd, segLine, segExceeded) = ReadLogicalIdentifierBounded(content, p, l, remaining);
            if (segExceeded)
            {
                exceededLengthLimit = true;
                endPos = segEnd;
                endLine = segLine;
                return false;
            }

            if (seg.Length == 0)
            {
                return false;
            }

            if (dotOverhead > 0) sb.Append('.');
            sb.Append(seg);
            p = segEnd;
            l = segLine;

            var (nextP, nextL) = SkipTrivia(content, p, l);
            if (nextP < len && content[nextP] == '.')
            {
                // 排除 ... 变参符号
                if (TryPeekNextLogicalChar(content, nextP + 1, nextL, out var afterDot, out _, out _) && afterDot == '.')
                {
                    return false;
                }

                (p, l) = SkipTrivia(content, nextP + 1, nextL);
                if (p >= len || !IsIdentStart(content[p]))
                {
                    return false;
                }

                continue;
            }

            endPos = p;
            endLine = l;
            identifier = sb.ToString();
            return true;
        }
    }

    private static bool TrySkipAttributesAndSemicolon(
        string content,
        int start,
        int startLine,
        out int endPos,
        out int endLine)
    {
        var len = content.Length;
        var (p, l) = SkipTrivia(content, start, startLine);

        while (p < len && content[p] == '[' &&
               TryPeekNextLogicalChar(content, p + 1, l, out var secondBracket, out var secondPos, out var secondLine) &&
               secondBracket == '[')
        {
            p = secondPos + 1;
            l = secondLine;
            var bracketDepth = 2;
            while (p < len && bracketDepth > 0)
            {
                if (TryConsumeLineSplice(content, p, out var afterSplice))
                {
                    p = afterSplice;
                    l++;
                    continue;
                }

                var ch = content[p];
                if (ch == '\n')
                {
                    p++;
                    l++;
                    continue;
                }

                if (ch == '/' && TryPeekNextLogicalChar(content, p + 1, l, out var nextCh, out var nextPos, out var nextLine))
                {
                    if (nextCh == '/')
                    {
                        (p, l) = SkipLineComment(content, nextPos + 1, nextLine);
                        continue;
                    }

                    if (nextCh == '*')
                    {
                        (p, l) = SkipBlockComment(content, nextPos + 1, nextLine);
                        continue;
                    }
                }

                if (ch >= '0' && ch <= '9')
                {
                    (p, l) = SkipPreprocessingNumber(content, p, l, CancellationToken.None);
                    continue;
                }

                if (ch == '"')
                {
                    (p, l) = SkipQuotedLiteral(content, p, l, '"');
                    continue;
                }

                if (ch == '\'')
                {
                    (p, l) = SkipQuotedLiteral(content, p, l, '\'');
                    continue;
                }

                if (IsIdentStart(ch))
                {
                    var (ident, identEnd, identLine) = ReadLogicalIdentifier(content, p, l);
                    if (identEnd < len && content[identEnd] == '"' && IsRawStringPrefixIdentifier(ident) &&
                        TrySkipRawString(content, identEnd - 1, identLine, out var rawEnd, out var rawLine))
                    {
                        p = rawEnd;
                        l = rawLine;
                        continue;
                    }

                    p = identEnd;
                    l = identLine;
                    continue;
                }

                if (ch == '[') bracketDepth++;
                else if (ch == ']') bracketDepth--;
                p++;
            }

            if (bracketDepth != 0)
            {
                endPos = start;
                endLine = startLine;
                return false;
            }

            (p, l) = SkipTrivia(content, p, l);
        }

        if (p < len && content[p] == ';')
        {
            endPos = p + 1;
            endLine = l;
            return true;
        }

        endPos = start;
        endLine = startLine;
        return false;
    }

    private static (string Identifier, int EndPos, int EndLine) ReadLogicalIdentifier(
        string content,
        int start,
        int startLine)
    {
        var len = content.Length;
        var p = start;
        var l = startLine;
        StringBuilder? sb = null;

        while (p < len)
        {
            if (IsIdentPart(content[p]))
            {
                sb?.Append(content[p]);
                p++;
                continue;
            }

            if (TryConsumeLineSplice(content, p, out var afterSplice))
            {
                sb ??= new StringBuilder(content.Substring(start, p - start));
                p = afterSplice;
                l++;
                continue;
            }

            break;
        }

        return (sb is null ? content.Substring(start, p - start) : sb.ToString(), p, l);
    }

    private static (string Identifier, int EndPos, int EndLine, bool ExceededLimit) ReadLogicalIdentifierBounded(
        string content,
        int start,
        int startLine,
        int maxLength)
    {
        var len = content.Length;
        var p = start;
        var l = startLine;
        var charCount = 0;
        StringBuilder? sb = null;

        while (p < len)
        {
            if (IsIdentPart(content[p]))
            {
                charCount++;
                if (charCount > maxLength)
                {
                    // 边扫边拒绝超长标识符：停止拼接，继续前移游标以跳过剩余字符并保持行号准确
                    p++;
                    while (p < len)
                    {
                        if (IsIdentPart(content[p])) { p++; continue; }
                        if (TryConsumeLineSplice(content, p, out var skipSplice)) { p = skipSplice; l++; continue; }
                        break;
                    }

                    return (string.Empty, p, l, true);
                }

                sb?.Append(content[p]);
                p++;
                continue;
            }

            if (TryConsumeLineSplice(content, p, out var afterSplice))
            {
                sb ??= new StringBuilder(content.Substring(start, p - start));
                p = afterSplice;
                l++;
                continue;
            }

            break;
        }

        return (sb is null ? content.Substring(start, p - start) : sb.ToString(), p, l, false);
    }

    private static (int Pos, int Line) SkipTrivia(string content, int start, int startLine)
    {
        var p = start;
        var l = startLine;
        var len = content.Length;

        while (p < len)
        {
            var c = content[p];
            if (c == '\n')
            {
                p++;
                l++;
                continue;
            }

            if (c is ' ' or '\t' or '\r' or '\uFEFF')
            {
                p++;
                continue;
            }

            if (TryConsumeLineSplice(content, p, out var afterSplice))
            {
                p = afterSplice;
                l++;
                continue;
            }

            if (c == '/' && TryPeekNextLogicalChar(content, p + 1, l, out var nextCh, out var nextPos, out var nextLine))
            {
                if (nextCh == '/')
                {
                    (p, l) = SkipLineComment(content, nextPos + 1, nextLine);
                    continue;
                }

                if (nextCh == '*')
                {
                    (p, l) = SkipBlockComment(content, nextPos + 1, nextLine);
                    continue;
                }
            }

            break;
        }

        return (p, l);
    }

    private static (int Pos, int Line) SkipLineComment(string content, int startAfterSlashes, int startLine)
    {
        var p = startAfterSlashes;
        var l = startLine;
        var len = content.Length;

        while (p < len)
        {
            if (TryConsumeLineSplice(content, p, out var afterSplice))
            {
                p = afterSplice;
                l++;
                continue;
            }

            if (content[p] == '\n')
            {
                return (p, l);
            }

            p++;
        }

        return (len, l);
    }

    private static (int Pos, int Line) SkipBlockComment(string content, int startAfterStar, int startLine)
    {
        var p = startAfterStar;
        var l = startLine;
        var len = content.Length;

        while (p < len)
        {
            if (content[p] == '\n')
            {
                l++;
                p++;
                continue;
            }

            if (content[p] == '*' &&
                TryPeekNextLogicalChar(content, p + 1, l, out var slash, out var slashPos, out var slashLine) &&
                slash == '/')
            {
                return (slashPos + 1, slashLine);
            }

            p++;
        }

        return (len, l);
    }

    private static (int Pos, int Line) SkipPreprocessingNumber(
        string content,
        int start,
        int startLine,
        CancellationToken ct)
    {
        var p = start;
        var l = startLine;
        var len = content.Length;
        var iter = 0;

        if (p < len && content[p] == '.')
        {
            p++;
        }

        while (p < len)
        {
            if ((++iter & 4095) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (TryConsumeLineSplice(content, p, out var afterSplice))
            {
                p = afterSplice;
                l++;
                continue;
            }

            var ch = content[p];
            if (IsIdentPart(ch) || ch == '.')
            {
                p++;
                if (ch is 'e' or 'E' or 'p' or 'P' &&
                    TryPeekNextLogicalChar(content, p, l, out var sign, out var signPos, out var signLine) &&
                    sign is '+' or '-')
                {
                    p = signPos + 1;
                    l = signLine;
                }

                continue;
            }

            // C++14 数字分隔符 ' 仅当紧跟字母或数字时属于同一 pp-number
            if (ch == '\'' &&
                TryPeekNextLogicalChar(content, p + 1, l, out var nextCh, out var nextPos, out var nextLine) &&
                IsIdentPart(nextCh))
            {
                p = nextPos + 1;
                l = nextLine;
                continue;
            }

            break;
        }

        return (p, l);
    }

    private static (int Pos, int Line) SkipQuotedLiteral(string content, int start, int startLine, char quote)
    {
        var p = start + 1;
        var l = startLine;
        var len = content.Length;

        while (p < len)
        {
            if (TryConsumeLineSplice(content, p, out var afterSplice))
            {
                p = afterSplice;
                l++;
                continue;
            }

            var ch = content[p++];
            if (ch == '\n')
            {
                l++;
                break;
            }

            if (ch == '\\' && p < len)
            {
                if (content[p] == '\n') l++;
                else if (content[p] == '\r' && p + 1 < len && content[p + 1] == '\n')
                {
                    p++;
                    l++;
                }

                p++;
                continue;
            }

            if (ch == quote)
            {
                break;
            }
        }

        return (p, l);
    }

    private static bool TrySkipRawString(string content, int rIndex, int startLine, out int endPos, out int endLine)
    {
        endPos = rIndex;
        endLine = startLine;

        var openParen = content.IndexOf('(', rIndex + 2);
        if (openParen < 0 || openParen - (rIndex + 2) > 16)
        {
            return false;
        }

        var delim = content.Substring(rIndex + 2, openParen - (rIndex + 2));
        for (var k = 0; k < delim.Length; k++)
        {
            var ch = delim[k];
            if (ch is '\n' or '\r' or ' ' or '\t' or '\\' or '(' or ')')
            {
                return false;
            }
        }

        var closing = $"){delim}\"";
        var closeIdx = content.IndexOf(closing, openParen + 1, StringComparison.Ordinal);
        var targetEnd = closeIdx >= 0 ? closeIdx + closing.Length : content.Length;
        var l = startLine;
        for (var k = openParen + 1; k < targetEnd; k++)
        {
            if (content[k] == '\n') l++;
        }

        endPos = targetEnd;
        endLine = l;
        return true;
    }

    private static bool TryConsumeLineSplice(string content, int index, out int nextIndex)
    {
        var len = content.Length;
        if (index < len && content[index] == '\\')
        {
            if (index + 1 < len && content[index + 1] == '\n')
            {
                nextIndex = index + 2;
                return true;
            }

            if (index + 2 < len && content[index + 1] == '\r' && content[index + 2] == '\n')
            {
                nextIndex = index + 3;
                return true;
            }
        }

        nextIndex = index;
        return false;
    }

    private static bool TryPeekNextLogicalChar(
        string content,
        int index,
        int line,
        out char ch,
        out int charPos,
        out int charLine)
    {
        var p = index;
        var l = line;
        while (TryConsumeLineSplice(content, p, out var next))
        {
            p = next;
            l++;
        }

        if (p < content.Length)
        {
            ch = content[p];
            charPos = p;
            charLine = l;
            return true;
        }

        ch = '\0';
        charPos = p;
        charLine = l;
        return false;
    }

    private static string UnspliceString(string text) =>
        text.Contains('\\', StringComparison.Ordinal)
            ? text.Replace("\\\r\n", string.Empty, StringComparison.Ordinal)
                  .Replace("\\\n", string.Empty, StringComparison.Ordinal)
            : text;

    private static bool IsRawStringPrefixIdentifier(string word) =>
        word is "R" or "LR" or "uR" or "UR" or "u8R";

    private static string CompactSingleLine(string content, int start, int endExclusive)
    {
        var sb = new StringBuilder(Math.Min(128, Math.Max(16, endExclusive - start)));
        var prevSpace = false;
        var k = start;
        while (k < endExclusive && sb.Length < 160)
        {
            if (TryConsumeLineSplice(content, k, out var afterSplice))
            {
                k = afterSplice;
                continue;
            }

            var ch = content[k++];
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        return sb.ToString().Trim();
    }

    private static string BuildConditionLabel(string strippedLine)
    {
        var first = FirstLine(strippedLine);
        return first.Length <= 80 ? first : first[..80];
    }

    private static string FirstLine(string text)
    {
        var idx = text.IndexOfAny(['\r', '\n']);
        return (idx >= 0 ? text[..idx] : text).Trim();
    }

    private static bool IsIdentStart(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';

    private static bool IsIdentPart(char c) =>
        IsIdentStart(c) || (c >= '0' && c <= '9');

    /// <summary>
    /// 按变更惰性缓存并复用拼接后的条件编译表达式字符串，防止深层 #if 嵌套放大内存分配。
    /// </summary>
    private sealed class ConditionStackTracker
    {
        private readonly List<string> _frames = [];
        private string? _cachedExpression;
        private bool _dirty;

        public bool HasConditions => _frames.Count > 0;

        public void Push(string label)
        {
            _frames.Add(label);
            _dirty = true;
        }

        public void ReplaceTop(string label)
        {
            if (_frames.Count > 0)
            {
                _frames[^1] = label;
            }
            else
            {
                _frames.Add(label);
            }

            _dirty = true;
        }

        public void Pop()
        {
            if (_frames.Count > 0)
            {
                _frames.RemoveAt(_frames.Count - 1);
                _dirty = true;
            }
        }

        public string? GetExpression()
        {
            if (_frames.Count == 0)
            {
                _cachedExpression = null;
                _dirty = false;
                return null;
            }

            if (!_dirty)
            {
                return _cachedExpression;
            }

            var sb = new StringBuilder(Math.Min(MaxConditionExpressionChars + 8, _frames.Count * 24));
            if (_frames.Count <= MaxConditionDisplayDepth)
            {
                for (var idx = 0; idx < _frames.Count; idx++)
                {
                    if (idx > 0) sb.Append(" && ");
                    sb.Append(_frames[idx]);
                    if (sb.Length > MaxConditionExpressionChars) break;
                }
            }
            else
            {
                // 超出 16 层时保留最外 4 层与最内 12 层
                const int outerKeep = 4;
                const int innerKeep = MaxConditionDisplayDepth - outerKeep;
                for (var idx = 0; idx < outerKeep; idx++)
                {
                    if (idx > 0) sb.Append(" && ");
                    sb.Append(_frames[idx]);
                }

                sb.Append(" && ... && ");
                var startInner = _frames.Count - innerKeep;
                for (var idx = startInner; idx < _frames.Count; idx++)
                {
                    if (idx > startInner) sb.Append(" && ");
                    sb.Append(_frames[idx]);
                    if (sb.Length > MaxConditionExpressionChars) break;
                }
            }

            var joined = sb.ToString();
            if (joined.Length > MaxConditionExpressionChars)
            {
                joined = string.Concat(joined.AsSpan(0, MaxConditionExpressionChars - 3), "...");
            }

            _cachedExpression = joined;
            _dirty = false;
            return _cachedExpression;
        }
    }
}
