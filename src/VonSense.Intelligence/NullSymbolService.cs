using VonSense.Core.Interfaces;
using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.Intelligence;

/// <summary>
/// 占位符号服务，保留用于降级或无 Git 场景测试。
/// </summary>
public sealed class NullSymbolService : ISymbolService
{
    public Task EnsureIndexedAsync(string repoPath, ReviewTarget target, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task<IReadOnlyList<SymbolLocation>> FindDefinitionsAsync(
        string repoPath,
        ReviewTarget target,
        string filePath,
        int lineNumber,
        int column,
        string symbolName,
        CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<SymbolLocation>>([]);
    }

    public Task<IReadOnlyList<SymbolLocation>> SearchSymbolsAsync(
        string repoPath,
        ReviewTarget target,
        string query,
        int maxResults = 50,
        CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<SymbolLocation>>([]);
    }

    public string ActiveEngineLabel => AppLocalization.GetString("Symbol_EngineDisabled");

    public void ConfigureLsp(LspSettings settings)
    {
    }

    public void InvalidateWorkingTree(string repoPath)
    {
    }
}
