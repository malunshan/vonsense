using TreeSitter;

namespace VonSense.Intelligence.Signals;

internal static class EntryRules
{
    public static bool Matches(Node node, SupportedSyntaxLanguage language)
    {
        switch (node.Type)
        {
            case "global_statement": return true;
            case "hash_bang_line": return node.Text.Contains("node", StringComparison.Ordinal);
            case "method_declaration":
                var name = node.GetChildForField("name")?.Text;
                if (name is not ("Main" or "OnFrameworkInitializationCompleted"))
                    return node.NamedChildren.Any(c => c.Type == "attribute_list" &&
                        c.NamedChildren.Any(a => a.Type == "attribute" && IsHttpRouteAttribute(a)));
                var modifiers = node.NamedChildren.Where(n => n.Type == "modifier").Select(n => n.Text);
                if (name == "OnFrameworkInitializationCompleted") return modifiers.Contains("override");
                return modifiers.Contains("static")
                    && node.GetChildForField("type_parameters") == null
                    && !node.NamedChildren.Any(c => c.Type == "type_parameter_list")
                    && node.GetChildForField("returns")?.Text is "void" or "int" or "Task" or "Task<int>"
                    && node.GetChildForField("parameters") is { } args
                    && (!args.NamedChildren.Any() || args.NamedChildren.Count() == 1 && args.Text.Contains("string[]"));
            case "function_definition":
                if (language is not (SupportedSyntaxLanguage.C or SupportedSyntaxLanguage.Cpp)) return false;
                if (!IsTopLevelNativeFunction(node)) return false;
                return ExtractNativeFunctionName(node.GetChildForField("declarator")) is "main" or "wmain" or "WinMain" or "wWinMain";
            case "binary_expression":
                return node.GetChildForField("left")?.Text == "require.main" && node.GetChildForField("right")?.Text == "module"
                    && node.GetChildForField("operator")?.Text == "===";
            case "call_expression":
            case "invocation_expression":
                var call = node.GetChildForField("function")?.Text;
                if (language == SupportedSyntaxLanguage.CSharp)
                    return call is "app.MapGet" or "app.MapPost" or "app.MapPut" or "app.MapDelete" or "app.MapPatch";
                if (language is SupportedSyntaxLanguage.C or SupportedSyntaxLanguage.Cpp) return false;
                return call is "router.get" or "router.post" or "router.put" or "router.delete" or "app.get" or "app.post"
                    || call != null && (call.StartsWith("createRoot(") && call.EndsWith(".render") ||
                        call.StartsWith("createApp(") && call.EndsWith(".mount"));
            default: return false;
        }
    }

    private static bool IsHttpRouteAttribute(Node attribute)
    {
        var nameNode = attribute.GetChildForField("name") ?? attribute.NamedChildren.FirstOrDefault();
        if (nameNode is null) return false;
        var raw = nameNode.Text;
        var dot = raw.LastIndexOf('.');
        var name = dot >= 0 ? raw[(dot + 1)..] : raw;
        return name is "HttpGet" or "HttpPost" or "HttpPut" or "HttpDelete" or "HttpPatch"
            or "HttpGetAttribute" or "HttpPostAttribute" or "HttpPutAttribute" or "HttpDeleteAttribute" or "HttpPatchAttribute";
    }

    private static bool IsTopLevelNativeFunction(Node node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            switch (parent.Type)
            {
                case "translation_unit":
                case "linkage_specification":
                case "preproc_if":
                case "preproc_ifdef":
                case "preproc_else":
                case "preproc_elif":
                    continue;
                case "declaration_list":
                    if (parent.Parent?.Type == "linkage_specification") continue;
                    return false;
                default:
                    return false;
            }
        }
        return true;
    }

    private static string? ExtractNativeFunctionName(Node? declarator)
    {
        while (declarator is not null)
        {
            if (declarator.Type is "function_declarator" or "parenthesized_declarator")
            {
                declarator = declarator.GetChildForField("declarator") ?? declarator.NamedChildren.FirstOrDefault();
                continue;
            }
            if (declarator.Type == "identifier") return declarator.Text;
            if (declarator.Type == "qualified_identifier" && !declarator.Text.Contains("::", StringComparison.Ordinal))
            {
                var nameNode = declarator.GetChildForField("name") ?? declarator.NamedChildren.LastOrDefault();
                return nameNode?.Type == "identifier" ? nameNode.Text : null;
            }
            return null;
        }
        return null;
    }
}
