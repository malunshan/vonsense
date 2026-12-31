using VonSense.Core.Models;

namespace VonSense.Core.Interfaces;

public sealed record RawDependencyDeclaration(
    DependencyReferenceKind Kind,
    DependencyLayer Layer,
    string RawText,
    string Specifier,
    int LineNumber,
    bool IsConditional = false,
    string? ConditionExpression = null,
    bool IsTypeOnly = false,
    UnresolvedReason? UnresolvedHint = null,
    string? UnresolvedDetail = null,
    bool IsReExport = false);

public sealed record RawNamespaceDefinition(
    string NamespaceName,
    int LineNumber);

public sealed record RawCppModuleDeclaration(
    string ModuleName,
    string? PartitionName,
    bool IsExported,
    int LineNumber,
    string RawText,
    bool IsConditional = false,
    string? ConditionExpression = null);

public sealed record RawExtractionResult(
    string ExtractorId,
    int RuleVersion,
    IReadOnlyList<RawDependencyDeclaration> Declarations,
    IReadOnlyList<RawNamespaceDefinition> DeclaredNamespaces,
    string? PackageName = null,
    bool HasSyntaxErrors = false,
    int EstimatedBytes = 0,
    RawCppModuleDeclaration? DeclaredCppModule = null,
    IReadOnlyList<RawCppModuleDeclaration>? DeclaredCppModules = null)
{
    /// <summary>First parser error in the original source, one-based when known.</summary>
    public int? FirstSyntaxErrorLine { get; init; }

    public static RawExtractionResult Empty(string extractorId, int ruleVersion) =>
        new(extractorId, ruleVersion, [], [], null, false, 64, null, null);
}

public interface IDependencyExtractor
{
    string Id { get; }

    int RuleVersion { get; }

    bool CanExtract(string filePath);

    RawExtractionResult Extract(string filePath, string content, CancellationToken ct = default);

    string GetCacheVariant(string filePath) => string.Empty;
}

public interface ISharedSyntaxExtractor : IDependencyExtractor
{
    RawExtractionResult ExtractWithFacts(string path, string content, out ContentFacts facts, CancellationToken ct);
}
