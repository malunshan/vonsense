using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Localization;

namespace VonSense.Intelligence.Lsp;

/// <summary>
/// 基于 stdio + Content-Length（严格按 UTF-8 字节长度解析）的轻量级 LSP JSON-RPC 2.0 客户端。
/// </summary>
public sealed class LspJsonRpcClient : IAsyncDisposable, IDisposable
{
    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly Action? _onDispose;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<string, int> _openedDocVersions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _readerCts = new();
    private readonly Task _readerTask;
    private int _nextId;
    private int _disposed;

    public bool IsClosed => Volatile.Read(ref _disposed) != 0 || _readerTask.IsCompleted;

    public LspJsonRpcClient(Stream stdinStream, Stream stdoutStream, Action? onDispose = null)
    {
        _stdin = stdinStream ?? throw new ArgumentNullException(nameof(stdinStream));
        _stdout = stdoutStream ?? throw new ArgumentNullException(nameof(stdoutStream));
        _onDispose = onDispose;
        _readerTask = Task.Run(() => ReadLoopAsync(_readerCts.Token));
    }

    public static async Task<LspJsonRpcClient> StartProcessAsync(
        string command,
        string arguments,
        string rootPath,
        CancellationToken ct = default)
    {
        var normalized = SettingsHelper.NormalizeExecutablePath(command);
        var resolved = SettingsHelper.LocateExecutable(normalized) ?? normalized;
        var psi = new ProcessStartInfo
        {
            FileName = resolved,
            Arguments = arguments ?? string.Empty,
            WorkingDirectory = rootPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException(AppLocalization.Format("Lsp_ProcessStartFailed", command));
        }

        // 排空 stderr，防止子进程输出日志写满缓冲区导致阻塞
        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is not null)
                {
                }
            }
            catch
            {
            }
        }, CancellationToken.None);

        var client = new LspJsonRpcClient(
            process.StandardInput.BaseStream,
            process.StandardOutput.BaseStream,
            () =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            });

        try
        {
            await client.InitializeAsync(rootPath, ct).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task InitializeAsync(string rootPath, CancellationToken ct = default)
    {
        var fullRoot = Path.GetFullPath(rootPath);
        var rootUri = new Uri(fullRoot).AbsoluteUri;
        var initParams = new JsonObject
        {
            ["processId"] = Environment.ProcessId,
            ["rootPath"] = fullRoot,
            ["rootUri"] = rootUri,
            ["capabilities"] = new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["definition"] = new JsonObject { ["dynamicRegistration"] = false, ["linkSupport"] = true },
                    ["synchronization"] = new JsonObject { ["didSave"] = false, ["willSave"] = false }
                }
            }
        };

        await SendRequestAsync("initialize", initParams, ct).ConfigureAwait(false);
        await SendNotificationAsync("initialized", new JsonObject(), ct).ConfigureAwait(false);
    }

    public async Task DidOpenOrChangeAsync(string filePath, string languageId, string text, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        var uri = new Uri(fullPath).AbsoluteUri;

        if (_openedDocVersions.TryGetValue(uri, out var version))
        {
            var nextVer = version + 1;
            _openedDocVersions[uri] = nextVer;
            await SendNotificationAsync(
                "textDocument/didChange",
                new JsonObject
                {
                    ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = nextVer },
                    ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text })
                },
                ct).ConfigureAwait(false);
        }
        else
        {
            _openedDocVersions[uri] = 1;
            await SendNotificationAsync(
                "textDocument/didOpen",
                new JsonObject
                {
                    ["textDocument"] = new JsonObject
                    {
                        ["uri"] = uri,
                        ["languageId"] = languageId,
                        ["version"] = 1,
                        ["text"] = text
                    }
                },
                ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<SymbolLocation>> RequestDefinitionAsync(
        string filePath,
        int lineOneBased,
        int columnOneBased,
        string symbolName,
        string? repoRootPath = null,
        CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        var uri = new Uri(fullPath).AbsoluteUri;
        var result = await SendRequestAsync(
            "textDocument/definition",
            new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject
                {
                    ["line"] = Math.Max(0, lineOneBased - 1),
                    ["character"] = Math.Max(0, columnOneBased - 1)
                }
            },
            ct).ConfigureAwait(false);

        return ParseDefinitionResponse(result, symbolName, repoRootPath);
    }

    [RequiresUnreferencedCode("Use the JsonNode overload for trimmed applications.")]
    [RequiresDynamicCode("Use the JsonNode overload for Native AOT.")]
    public Task<JsonElement> SendRequestAsync(string method, object? @params, CancellationToken ct = default)
        => SendRequestAsync(method, JsonSerializer.SerializeToNode(@params), ct);

    public async Task<JsonElement> SendRequestAsync(string method, JsonNode? @params, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(id, out var pendingTcs))
            {
                pendingTcs.TrySetCanceled(ct);
            }
        });

        try
        {
            await SendPayloadAsync(method, @params, id, ct).ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    [RequiresUnreferencedCode("Use the JsonNode overload for trimmed applications.")]
    [RequiresDynamicCode("Use the JsonNode overload for Native AOT.")]
    public Task SendNotificationAsync(string method, object? @params, CancellationToken ct = default)
        => SendNotificationAsync(method, JsonSerializer.SerializeToNode(@params), ct);

    public Task SendNotificationAsync(string method, JsonNode? @params, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return SendPayloadAsync(method, @params, null, ct);
    }

    public static IReadOnlyList<SymbolLocation> ParseDefinitionResponse(
        JsonElement result,
        string symbolName,
        string? repoRootPath = null)
    {
        if (result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return [];
        }

        var list = new List<SymbolLocation>();
        if (result.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in result.EnumerateArray())
            {
                if (TryParseLocationItem(item, symbolName, repoRootPath, out var loc))
                {
                    list.Add(loc);
                }
            }
        }
        else if (result.ValueKind == JsonValueKind.Object)
        {
            if (TryParseLocationItem(result, symbolName, repoRootPath, out var loc))
            {
                list.Add(loc);
            }
        }

        return list;
    }

    public static string MapExtensionToLanguageId(string extension) => extension.ToLowerInvariant() switch
    {
        ".c" or ".h" => "c",
        ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hh" or ".hxx"
            or ".cppm" or ".ixx" or ".ccm" or ".cxxm" or ".mpp" => "cpp",
        ".cs" => "csharp",
        ".py" => "python",
        ".ts" => "typescript",
        ".tsx" => "typescriptreact",
        ".js" => "javascript",
        ".jsx" => "javascriptreact",
        _ => "plaintext"
    };

    private static bool TryParseLocationItem(
        JsonElement item,
        string symbolName,
        string? repoRootPath,
        out SymbolLocation location)
    {
        location = default!;
        string? rawUri = null;
        JsonElement rangeElem = default;

        // 支持 LSP LocationLink（targetUri + targetSelectionRange / targetRange）和 Location（uri + range）
        if (item.TryGetProperty("targetUri", out var targetUriProp))
        {
            rawUri = targetUriProp.GetString();
            if (!item.TryGetProperty("targetSelectionRange", out rangeElem))
            {
                item.TryGetProperty("targetRange", out rangeElem);
            }
        }
        else if (item.TryGetProperty("uri", out var uriProp))
        {
            rawUri = uriProp.GetString();
            item.TryGetProperty("range", out rangeElem);
        }

        if (string.IsNullOrWhiteSpace(rawUri) || rangeElem.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!rangeElem.TryGetProperty("start", out var startProp))
        {
            return false;
        }

        var lineZero = startProp.TryGetProperty("line", out var lineProp) ? lineProp.GetInt32() : 0;
        var charZero = startProp.TryGetProperty("character", out var charProp) ? charProp.GetInt32() : 0;

        var resolvedPath = UriToPath(rawUri, repoRootPath);
        location = new SymbolLocation(
            resolvedPath,
            lineZero + 1,
            charZero + 1,
            symbolName,
            AppLocalization.Format("Lsp_JumpPreview", resolvedPath, lineZero + 1));
        return true;
    }

    private static string UriToPath(string rawUri, string? repoRootPath)
    {
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) || !uri.IsFile)
        {
            return rawUri;
        }

        var localPath = Path.GetFullPath(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(repoRootPath))
        {
            return localPath.Replace('\\', '/');
        }

        var fullRoot = Path.GetFullPath(repoRootPath);
        var rel = Path.GetRelativePath(fullRoot, localPath);
        if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
        {
            return rel.Replace('\\', '/');
        }

        return localPath.Replace('\\', '/');
    }

    private async Task SendPayloadAsync(string method, JsonNode? parameters, int? id, CancellationToken ct)
    {
        var body = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            if (id.HasValue)
            {
                writer.WriteNumber("id", id.Value);
            }
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            if (parameters is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                parameters.WriteTo(writer);
            }
            writer.WriteEndObject();
        }

        var bodyBytes = body.WrittenMemory;
        var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {bodyBytes.Length}\r\n\r\n");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stdin.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            await _stdin.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
            await _stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var contentLength = await ReadContentLengthAsync(ct).ConfigureAwait(false);
                if (contentLength <= 0)
                {
                    break;
                }

                var body = new byte[contentLength];
                await _stdout.ReadExactlyAsync(body, ct).ConfigureAwait(false);
                ProcessIncomingMessage(body);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (EndOfStreamException)
        {
        }
        catch
        {
        }
        finally
        {
            FailAllPending(new IOException(AppLocalization.GetString("Lsp_ConnectionClosed")));
        }
    }

    private async Task<int> ReadContentLengthAsync(CancellationToken ct)
    {
        var headerBuffer = new List<byte>(128);
        var singleByte = new byte[1];
        while (true)
        {
            var read = await _stdout.ReadAsync(singleByte, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return -1;
            }

            headerBuffer.Add(singleByte[0]);
            var count = headerBuffer.Count;
            if (count >= 4 &&
                headerBuffer[count - 4] == '\r' &&
                headerBuffer[count - 3] == '\n' &&
                headerBuffer[count - 2] == '\r' &&
                headerBuffer[count - 1] == '\n')
            {
                break;
            }
        }

        var headerText = Encoding.ASCII.GetString(headerBuffer.ToArray());
        foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "Content-Length:";
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = line[prefix.Length..].Trim();
                if (int.TryParse(value, out var len))
                {
                    return len;
                }
            }
        }

        return -1;
    }

    private void ProcessIncomingMessage(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number)
        {
            return;
        }

        if (!idProp.TryGetInt32(out var id) || !_pending.TryRemove(id, out var tcs))
        {
            return;
        }

        if (root.TryGetProperty("error", out var errorProp) && errorProp.ValueKind != JsonValueKind.Null)
        {
            var fallback = AppLocalization.GetString("Lsp_ErrorFallback");
            var msg = errorProp.TryGetProperty("message", out var msgProp)
                ? msgProp.GetString() ?? fallback
                : fallback;
            tcs.TrySetException(new InvalidOperationException(msg));
            return;
        }

        if (root.TryGetProperty("result", out var resultProp))
        {
            tcs.TrySetResult(resultProp.Clone());
        }
        else
        {
            using var nullDoc = JsonDocument.Parse("null");
            tcs.TrySetResult(nullDoc.RootElement.Clone());
        }
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _readerCts.Cancel();
        FailAllPending(new ObjectDisposedException(nameof(LspJsonRpcClient)));
        _onDispose?.Invoke();
        try
        {
            await _readerTask.ConfigureAwait(false);
        }
        catch
        {
        }

        _readerCts.Dispose();
        _writeLock.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _readerCts.Cancel();
        FailAllPending(new ObjectDisposedException(nameof(LspJsonRpcClient)));
        _onDispose?.Invoke();
        _readerCts.Dispose();
        _writeLock.Dispose();
    }
}
