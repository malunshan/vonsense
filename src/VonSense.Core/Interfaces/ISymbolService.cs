using VonSense.Core.Models;

namespace VonSense.Core.Interfaces;

public sealed record SymbolLocation(
    string FilePath,
    int LineNumber,
    int Column,
    string SymbolName,
    string SignaturePreview);

/// <summary>
/// 符号索引与跨文件跳转接口（M1 占位，M2 由 VonSense.TreeSitter 实现，M3 增强 LSP）。
/// </summary>
public interface ISymbolService
{
    Task EnsureIndexedAsync(
        string repoPath,
        ReviewTarget target,
        CancellationToken ct = default);

    Task<IReadOnlyList<SymbolLocation>> FindDefinitionsAsync(
        string repoPath,
        ReviewTarget target,
        string filePath,
        int lineNumber,
        int column,
        string symbolName,
        CancellationToken ct = default);

    Task<IReadOnlyList<SymbolLocation>> SearchSymbolsAsync(
        string repoPath,
        ReviewTarget target,
        string query,
        int maxResults = 50,
        CancellationToken ct = default);

    void InvalidateWorkingTree(string repoPath);

    void ReleaseRepository(string repoPath) { }

    string ActiveEngineLabel => "Tree-sitter";

    void ConfigureLsp(LspSettings settings) { }
}
