using VonSense.TreeSitter;
using VonSense.Core.Models;

namespace VonSense.Intelligence.Signals;

public static class SyntaxSignalWalker
{
    public static ContentFacts Analyze(string path, string text, CancellationToken ct = default)
    {
        var kind = TreeSitterSymbolExtractor.DetectLanguage(path);
        if (!TreeSitterSymbolExtractor.SupportsSignals(kind) ||
            TreeSitterSymbolExtractor.TryGetLanguage(kind) is not { } lang) return new([], true);
        using var parser = new TsParser(lang);
        using var tree = parser.Parse(TreeSitterSymbolExtractor.PrepareSourceForParsing(kind, text));
        return tree?.RootNode is { } root ? Walk(root, kind, ct, text) : new([], true);
    }

    internal static ContentFacts Walk(TsNode root, SupportedSyntaxLanguage language, CancellationToken ct,
        string source = "", bool? syntaxError = null)
    {
        var items = new List<SignalEvidence>();
        var types = new HashSet<string>(StringComparer.Ordinal);
        var deferred = new List<(string RequiredType, SignalEvidence Evidence)>();
        var deferredCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        int visited = 0, score = 1, depth = 0, maxDepth = 0, longest = 0;
        bool isPartial = syntaxError ?? TreeSitterSymbolExtractor.HasRealSyntaxError(root, language, source);
        var python = language == SupportedSyntaxLanguage.Python ? new PythonSignalRules() : null;
        void Add(SignalEvidence e)
        {
            if (items.Count < 32) items.Add(e);
            else
            {
                isPartial = true;
                if (e.Strong && !items.Any(x => x.Kind == e.Kind && x.Risk == e.Risk && x.Strong)) items[^1] = e;
            }
        }
        void Visit(TsNode node, int level, bool locked, bool alternative)
        {
            if (++visited > 200000 || level > 256) { isPartial = true; return; }
            if ((visited & 255) == 1) ct.ThrowIfCancellationRequested();
            var t = node.Type;
            if (python != null && t == "string")
            {
                foreach (var part in node.NamedChildren)
                    if (part.Type == "interpolation") Visit(part, level + 1, locked, false);
                return;
            }
            if (t is "comment" or "ERROR" or "string_literal" or "verbatim_string_literal" or "raw_string_literal"
                or "character_literal" or "char_literal" or "string" or "string_fragment" or "string_content" or "preproc_arg") return;
            var line = node.StartPosition.Row + 1;
            var fn = t is "function_definition" or "lambda_expression" or "method_declaration" or "constructor_declaration"
                or "destructor_declaration" or "operator_declaration" or "conversion_operator_declaration" or "accessor_declaration"
                or "local_function_statement" or "anonymous_method_expression" or "function_declaration" or "function_expression"
                or "generator_function_declaration" or "generator_function" or "arrow_function" or "method_definition";
            fn |= python != null && t == "lambda";
            var outerPython = python;
            if (fn && python != null) python = new PythonSignalRules();
            var saved = (score, depth);
            if (fn) { score = 1; depth = 0; locked = false; }
            if (python != null ? PythonSignalRules.Entry(node) : EntryRules.Matches(node, language))
                Add(new(SignalKind.Entry, "", line, "Auto", Detail: t));
            if (t is "identifier" or "type_identifier" && node.Text is "SemaphoreSlim" or "ReaderWriterLockSlim") types.Add(node.Text);
            if (t == "system_lib_string" && node.Text == "<fcntl.h>") types.Add("fcntl.h");
            var risk = python?.Risk(node) ?? RiskRules.Match(node, types, locked, language);
            if (t == "qualified_identifier" && node.Text.Split('<',2)[0] is "std::lock_guard" or "std::thread" or "std::jthread" or "std::unique_lock" or "std::scoped_lock")
                risk = RiskKind.Concurrency;
            if (risk != RiskKind.None || t == "lock_statement")
            {
                var detail = node.GetChildForField("function")?.Text ?? t;
                Add(new(SignalKind.Risk, "", line, "Risk", Risk: risk == RiskKind.None ? RiskKind.Concurrency : risk,
                    Detail: detail[..Math.Min(96, detail.Length)], Strong: risk != RiskKind.None));
            }
            else if (python == null && RiskRules.MatchDeferred(node, language) is { } pending)
            {
                var count = deferredCounts.GetValueOrDefault(pending.RequiredType);
                if (count < 32)
                {
                    deferredCounts[pending.RequiredType] = count + 1;
                    var detail = node.GetChildForField("function")?.Text ?? t;
                    deferred.Add((pending.RequiredType, new(SignalKind.Risk, "", line, "Risk", Risk: pending.Risk,
                        Detail: detail[..Math.Min(96, detail.Length)], Strong: true)));
                }
            }
            var branch = t is "if_statement" or "for_statement" or "while_statement" or "do_statement" or "foreach_statement"
                or "for_range_loop" or "for_in_statement" or "conditional_expression" or "ternary_expression" or "catch_clause";
            if (branch || python != null && PythonSignalRules.Decision(node) || t is "switch_case" or "when_clause" or "catch_filter_clause" ||
                t == "binary_expression" && node.GetChildForField("operator")?.Text is "&&" or "||" ||
                t == "case_statement" && node.GetChildForField("value") != null ||
                t == "switch_expression_arm" && node.NamedChildren.FirstOrDefault()?.Type != "discard") score++;
            if (t == "switch_section")
                score += node.Children.Count(c => c.Type is "case" or "case_switch_label" or "case_pattern_switch_label");
            var nested = (branch || t is "switch_statement" or "switch_expression" ||
                python != null && t is "except_clause" or "case_clause") && !alternative;
            if (nested) maxDepth = Math.Max(maxDepth, ++depth);
            foreach (var child in node.NamedChildren)
            {
                if (visited > 200000) break;
                Visit(child, level + 1, locked || t == "lock_statement", t == "if_statement" && child.Type == "if_statement");
            }
            if (nested) depth--;
            if (fn || level == 0)
            {
                var end = node.EndPosition.Row + (node.EndPosition.Column == 0 ? 0 : 1);
                if (fn) longest = Math.Max(longest, end - line + 1);
                if (score >= 20) Add(new(SignalKind.Complexity, "", line, "Complexity", end, score, Strong: score >= 30));
                python = outerPython;
                (score, depth) = saved;
            }
        }
        Visit(root, 0, false, false);
        foreach (var (requiredType, ev) in deferred)
        {
            if (types.Contains(requiredType)) Add(ev);
        }
        if (items.Any(e => e.Kind == SignalKind.Complexity))
            Add(new(SignalKind.Complexity, "", 1, "Metrics", longest, maxDepth, Strong: false));
        return new(items, isPartial);
    }
}
