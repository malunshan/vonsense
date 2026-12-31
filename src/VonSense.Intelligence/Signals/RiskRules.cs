using VonSense.TreeSitter;
using VonSense.Core.Models;

namespace VonSense.Intelligence.Signals;

internal static class RiskRules
{
    public static RiskKind Match(TsNode n, HashSet<string> types, bool locked, SupportedSyntaxLanguage language)
    {
        if (n.Type == "lock_statement" && locked) return RiskKind.Concurrency;
        if (n.Type is "object_creation_expression" or "new_expression")
        {
            var name = (n.GetChildForField("type") ?? n.GetChildForField("constructor"))?.Text;
            if (name is "Worker" or "SharedWorker" or "Thread") return RiskKind.Concurrency;
            if (name == "TransactionScope") return RiskKind.Transaction;
            if (n.Type == "new_expression" && n.NamedChildren.Any(c => c.Type == "new_declarator")) return RiskKind.Resource;
        }
        if (n.Type == "delete_expression" && n.Text.StartsWith("delete[]")) return RiskKind.Resource;
        if (n.Type is not ("call_expression" or "invocation_expression")) return RiskKind.None;
        var call = n.GetChildForField("function")?.Text;
        if (call == null) return RiskKind.None;
        var native = language is SupportedSyntaxLanguage.C or SupportedSyntaxLanguage.Cpp;
        if (native && call is "open" or "close" && types.Contains("fcntl.h")) return RiskKind.Resource;
        if (call is "Monitor.Enter" or "Monitor.Exit" or "Interlocked.Increment" or "Interlocked.Decrement" or
            "Interlocked.Add" or "Interlocked.CompareExchange" or "pthread_create" or "pthread_mutex_lock" or
            "Atomics.wait" or "Atomics.notify" or "Atomics.add" or "Atomics.compareExchange" ||
            locked && (call.EndsWith(".Wait") || call.StartsWith("File.")) ||
            types.Contains("SemaphoreSlim") && (call.EndsWith(".WaitAsync") || call.EndsWith(".Release")) ||
            types.Contains("ReaderWriterLockSlim") && (call.EndsWith(".EnterWriteLock") || call.EndsWith(".EnterReadLock")) ||
            call.Contains(".fetch_") || call.Contains(".compare_exchange_")) return RiskKind.Concurrency;
        if (call is "Marshal.AllocHGlobal" or "Marshal.FreeHGlobal" or "GCHandle.Alloc" or "NativeMemory.Alloc" or
            "NativeMemory.Free" or "NativeLibrary.Load" or "NativeLibrary.Free" or "ReleaseComPointer" or
            "D3DKMTCloseAdapter" or "D3DKMTOpenAdapterFromLuid" or "fs.open" or "fs.close" or "fs.openSync"
            or "fs.closeSync" or "socket.destroy" or "socket.end" or "stream.destroy" or "fileHandle.close" ||
            native && (call is "malloc" or "calloc" or "realloc" or "free" or "fopen" or "fclose" or "CreateFile" or "CloseHandle"
                || call.EndsWith("->Release"))) return RiskKind.Resource;
        if (call.EndsWith(".BeginTransaction") || call.EndsWith(".BeginTransactionAsync") ||
            call.EndsWith(".$transaction") || call is "sequelize.transaction" or "knex.transaction" or
            "queryRunner.startTransaction" or "queryRunner.commitTransaction" or "queryRunner.rollbackTransaction"
            or "tx.Commit" or "tx.Rollback" or "tx.CommitAsync" or "tx.RollbackAsync") return RiskKind.Transaction;
        if (call is "sqlite3_exec" or "PQexec" or "client.query" or "db.query")
        {
            var index = call is "sqlite3_exec" or "PQexec" ? 1 : 0;
            if (n.GetChildForField("arguments") is { } args && args.NamedChildCount > index &&
                IsSqlTransactionLiteral(args.GetNamedChild(index))) return RiskKind.Transaction;
        }
        return RiskKind.None;
    }

    public static (string RequiredType, RiskKind Risk)? MatchDeferred(TsNode n, SupportedSyntaxLanguage language)
    {
        if (n.Type is not ("call_expression" or "invocation_expression")) return null;
        var call = n.GetChildForField("function")?.Text;
        if (call is null) return null;
        if (language is SupportedSyntaxLanguage.C or SupportedSyntaxLanguage.Cpp && call is "open" or "close")
            return ("fcntl.h", RiskKind.Resource);
        if (language == SupportedSyntaxLanguage.CSharp)
        {
            if (call.EndsWith(".WaitAsync", StringComparison.Ordinal) || call.EndsWith(".Release", StringComparison.Ordinal))
                return ("SemaphoreSlim", RiskKind.Concurrency);
            if (call.EndsWith(".EnterWriteLock", StringComparison.Ordinal) || call.EndsWith(".EnterReadLock", StringComparison.Ordinal))
                return ("ReaderWriterLockSlim", RiskKind.Concurrency);
        }
        return null;
    }

    private static bool IsSqlTransactionLiteral(TsNode arg)
    {
        if (arg.Type is not ("string" or "string_literal" or "verbatim_string_literal")) return false;
        var text = arg.Text.Trim();
        if (text.StartsWith("@\"", StringComparison.Ordinal)) text = text[2..];
        var cleaned = text.Trim('"', '\'', ' ', '\t', '\r', '\n', ';');
        if (cleaned.Length == 0) return false;
        var tokens = cleaned.Split([' ', '\t', '\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;
        if (tokens[0].Equals("BEGIN", StringComparison.OrdinalIgnoreCase) ||
            tokens[0].Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
            tokens[0].Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase))
            return true;
        return tokens.Length >= 2 &&
            tokens[0].Equals("START", StringComparison.OrdinalIgnoreCase) &&
            tokens[1].Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase);
    }
}
