using VonSense.TreeSitter;
using VonSense.Core.Models;

namespace VonSense.Intelligence.Signals;

internal sealed class PythonSignalRules
{
    private readonly Dictionary<string, RiskKind> _handles = new(StringComparer.Ordinal);

    public static bool Entry(TsNode node)
    {
        if (node.Type == "if_statement" && node.Parent?.Type == "module" &&
            node.GetChildForField("condition") is { Type: "comparison_operator" } condition)
        {
            var parts = condition.Children;
            return parts.Count == 3 && parts[0].Text == "__name__" && parts[1].Type == "==" &&
                parts[2].Text is "'__main__'" or "\"__main__\"";
        }
        if (node.Type != "decorator" || node.NamedChildren.FirstOrDefault() is not { } expression) return false;
        var target = expression.Type == "call" ? expression.GetChildForField("function") : expression;
        return target?.Text is "app.route" or "bp.route" or "click.command" or "cli.command"
            or "app.get" or "app.post" or "app.put" or "app.delete" or "app.patch"
            or "router.get" or "router.post" or "router.put" or "router.delete" or "router.patch";
    }

    public static bool Decision(TsNode node) => node.Type switch
    {
        "elif_clause" or "except_clause" => true,
        "boolean_operator" => node.GetChildForField("operator")?.Text is "and" or "or",
        "case_clause" => node.NamedChildren.FirstOrDefault()?.Text != "_" ||
                         node.NamedChildren.Any(n => n.Type == "if_clause"),
        _ => false
    };

    private static bool Concurrent(string? name) => name is
        "threading.Thread" or "threading.Lock" or "threading.RLock" or "threading.Semaphore"
        or "threading.BoundedSemaphore" or "threading.Condition" or "multiprocessing.Process"
        or "multiprocessing.Lock" or "multiprocessing.Pool" or "asyncio.Lock" or "asyncio.Semaphore"
        or "ThreadPoolExecutor" or "ProcessPoolExecutor"
        or "concurrent.futures.ThreadPoolExecutor" or "concurrent.futures.ProcessPoolExecutor";

    public RiskKind Risk(TsNode node)
    {
        if (node.Type == "assignment" && node.GetChildForField("left") is { Type: "identifier" } variable)
        {
            var rhs = node.GetChildForField("right");
            var factory = rhs is { Type: "call" } call ? call.GetChildForField("function")?.Text : null;
            if (Concurrent(factory)) _handles[variable.Text] = RiskKind.Concurrency;
            else if (factory is "open" or "io.open" or "socket.socket") _handles[variable.Text] = RiskKind.Resource;
            else _handles.Remove(variable.Text);
        }
        if (node.Type != "call" || node.GetChildForField("function") is not { } function) return RiskKind.None;
        var name = function.Text;
        if (Concurrent(name)) return RiskKind.Concurrency;
        if (name is "os.open" or "os.close" or "ctypes.CDLL" or "ctypes.WinDLL") return RiskKind.Resource;
        if (name is "mmap.mmap" or "socket.socket" && node.Parent?.Type is not ("with_item" or "as_pattern"))
            return RiskKind.Resource;
        if (name is "session.begin" or "session.commit" or "session.rollback" or "conn.commit" or
            "conn.rollback" or "transaction.atomic") return RiskKind.Transaction;
        if (name is "cursor.execute" or "conn.execute" &&
            node.GetChildForField("arguments")?.NamedChildren.FirstOrDefault() is { Type: "string" } literal &&
            TransactionSql(literal)) return RiskKind.Transaction;
        if (function.Type == "attribute" && function.GetChildForField("object") is { } receiver)
        {
            var method = function.GetChildForField("attribute")?.Text;
            var handle = _handles.GetValueOrDefault(receiver.Text);
            if (method is "start" or "acquire" or "release" &&
                (handle == RiskKind.Concurrency || Concurrent(receiver.Text))) return RiskKind.Concurrency;
            if (method == "close" && (handle == RiskKind.Resource ||
                receiver.Type == "call" && receiver.GetChildForField("function")?.Text is "open" or "io.open"))
                return RiskKind.Resource;
        }
        return RiskKind.None;
    }

    private static bool TransactionSql(TsNode literal)
    {
        var text = literal.Text;
        if (text.Length < 2 || text[0] is not ('\'' or '"') || text[^1] != text[0]) return false;
        var tokens = text.Trim('\'', '"').Split([' ', '\t', '\n', '\r', ';'], 3, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length > 0 && (tokens[0].ToUpperInvariant() is "BEGIN" or "COMMIT" or "ROLLBACK" ||
            tokens.Length > 1 && tokens[0].Equals("START", StringComparison.OrdinalIgnoreCase) &&
            tokens[1].Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase));
    }
}
