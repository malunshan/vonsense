using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence;
using VonSense.Intelligence.Lsp;
using Xunit;

namespace VonSense.Tests;

public sealed class LspClientTests : IDisposable
{
    private readonly string _tempRoot;

    public LspClientTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"vonsense-lsp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task LspJsonRpcClient_HandlesMultiByteUtf8FramingAndLocationLink()
    {
        var c2s = new Pipe();
        var s2c = new Pipe();

        var repoRoot = _tempRoot;
        var targetFile = Path.Combine(repoRoot, "src", "core.cppm");
        var targetUri = new Uri(targetFile).AbsoluteUri;
        var sent = new List<JsonElement>();

        // 模拟远端 LSP 服务端（包含中文通知，验证 Content-Length 严格按字节数解包）
        var serverTask = Task.Run(async () =>
        {
            var reader = c2s.Reader.AsStream();
            var writer = s2c.Writer.AsStream();

            while (true)
            {
                var reqJson = await ReadFramedMessageAsync(reader);
                if (reqJson is null)
                {
                    break;
                }

                using var doc = JsonDocument.Parse(reqJson);
                var root = doc.RootElement;
                sent.Add(root.Clone());
                if (!root.TryGetProperty("id", out var idProp))
                {
                    continue;
                }

                var id = idProp.GetInt32();
                var method = root.GetProperty("method").GetString();

                // 先插一条带中文的 server telemetry 通知，验证客户端能精确跳过通知字节流
                await WriteFramedMessageAsync(writer, JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    method = "window/logMessage",
                    @params = new { type = 3, message = "索引完成：包含中文与多字节符号 🚀" }
                }));

                if (method == "initialize")
                {
                    await WriteFramedMessageAsync(writer, JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new { capabilities = new { definitionProvider = true } }
                    }));
                }
                else if (method == "textDocument/definition")
                {
                    await WriteFramedMessageAsync(writer, JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new[]
                        {
                            new
                            {
                                targetUri,
                                targetRange = new
                                {
                                    start = new { line = 4, character = 10 },
                                    end = new { line = 4, character = 18 }
                                },
                                targetSelectionRange = new
                                {
                                    start = new { line = 4, character = 12 },
                                    end = new { line = 4, character = 18 }
                                }
                            }
                        }
                    }));
                    break;
                }
            }

            await s2c.Writer.CompleteAsync();
        });

        await using var client = new LspJsonRpcClient(c2s.Writer.AsStream(), s2c.Reader.AsStream());
        await client.InitializeAsync(repoRoot);

        var sourceFile = Path.Combine(repoRoot, "src", "main.cpp");
        await client.DidOpenOrChangeAsync(sourceFile, "cpp", "// 中文注释\nint x = compute();");
        await client.DidOpenOrChangeAsync(sourceFile, "cpp", "// 修改 🚀\nint x = compute();");
        var defs = await client.RequestDefinitionAsync(sourceFile, lineOneBased: 2, columnOneBased: 9, "compute", repoRoot);

        Assert.Single(defs);
        Assert.Equal("src/core.cppm", defs[0].FilePath);
        Assert.Equal(5, defs[0].LineNumber);
        Assert.Equal(13, defs[0].Column);

        await c2s.Writer.CompleteAsync();
        await serverTask;

        Assert.Equal(new[] { "initialize", "initialized", "textDocument/didOpen", "textDocument/didChange", "textDocument/definition" },
            sent.Select(m => m.GetProperty("method").GetString()));
        Assert.All(sent, m => Assert.Equal("2.0", m.GetProperty("jsonrpc").GetString()));
        Assert.True(sent[0].GetProperty("params").GetProperty("capabilities").GetProperty("textDocument")
            .GetProperty("definition").GetProperty("linkSupport").GetBoolean());
        Assert.Empty(sent[1].GetProperty("params").EnumerateObject());
        Assert.DoesNotContain(sent.Skip(1).Take(3), m => m.TryGetProperty("id", out _));
        var opened = sent[2].GetProperty("params").GetProperty("textDocument");
        Assert.Equal(new Uri(sourceFile).AbsoluteUri, opened.GetProperty("uri").GetString());
        Assert.Equal("cpp", opened.GetProperty("languageId").GetString());
        Assert.Equal(1, opened.GetProperty("version").GetInt32());
        var changed = sent[3].GetProperty("params");
        Assert.Equal(2, changed.GetProperty("textDocument").GetProperty("version").GetInt32());
        Assert.Equal("// 修改 🚀\nint x = compute();", changed.GetProperty("contentChanges")[0].GetProperty("text").GetString());
        var position = sent[4].GetProperty("params").GetProperty("position");
        Assert.Equal(1, position.GetProperty("line").GetInt32());
        Assert.Equal(8, position.GetProperty("character").GetInt32());
    }

    [Fact]
    public async Task HybridSymbolService_FallsBackToTreeSitterWhenLspCommandInvalid()
    {
        var repoDir = Path.Combine(_tempRoot, "cppm-repo");
        Directory.CreateDirectory(repoDir);
        RunGit(repoDir, "init");
        RunGit(repoDir, "config", "user.name", "Tester");
        RunGit(repoDir, "config", "user.email", "t@local");

        File.WriteAllText(
            Path.Combine(repoDir, "math.cppm"),
            "export module math;\nexport int MultiplyValues(int a, int b) { return a * b; }\n");
        File.WriteAllText(
            Path.Combine(repoDir, "app.cpp"),
            "import math;\nint run() { return MultiplyValues(2, 3); }\n");
        RunGit(repoDir, "add", "-A");
        RunGit(repoDir, "commit", "-m", "add cppm");

        using var hybrid = new HybridSymbolService(new GitService());
        hybrid.ConfigureLsp(new LspSettings(
            Enabled: true,
            Cpp: new LspServerConfig("nonexistent-clangd-vonsense-test", ""),
            CSharp: LspSettings.Default.CSharp,
            Python: LspSettings.Default.Python,
            TypeScript: LspSettings.Default.TypeScript));

        var hits = await hybrid.FindDefinitionsAsync(
            repoDir,
            new WorkingTreeTarget(false),
            "app.cpp",
            lineNumber: 2,
            column: 20,
            symbolName: "MultiplyValues");

        Assert.NotEmpty(hits);
        Assert.Contains(hits, h => h.FilePath == "math.cppm" && h.LineNumber == 2);
    }

    private static async Task WriteFramedMessageAsync(Stream stream, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await stream.WriteAsync(header);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static async Task<string?> ReadFramedMessageAsync(Stream stream)
    {
        var headerBytes = new List<byte>();
        var b = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(b);
            if (n == 0) return null;
            headerBytes.Add(b[0]);
            var cnt = headerBytes.Count;
            if (cnt >= 4 &&
                headerBytes[cnt - 4] == '\r' &&
                headerBytes[cnt - 3] == '\n' &&
                headerBytes[cnt - 2] == '\r' &&
                headerBytes[cnt - 1] == '\n')
            {
                break;
            }
        }

        var header = Encoding.ASCII.GetString(headerBytes.ToArray());
        var len = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(l => int.Parse(l["Content-Length:".Length..].Trim()))
            .First();
        var body = new byte[len];
        await stream.ReadExactlyAsync(body);
        return Encoding.UTF8.GetString(body);
    }

    private static void RunGit(string workDir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }
}
