using System.Text.Json;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Intelligence.Dependencies.Extractors;

/// <summary>
/// 限量 JSON 解析 package.json，仅提取显式的仓内 file: 与 workspace: 依赖。
/// 工作区 workspaces 成员资格本身绝不构成依赖边。
/// </summary>
public sealed class PackageJsonDependencyExtractor : IDependencyExtractor
{
    public const int CurrentRuleVersion = 1;

    private static readonly string[] DependencySections =
    [
        "dependencies",
        "devDependencies",
        "peerDependencies",
        "optionalDependencies"
    ];

    public string Id => "js.packagejson";
    public int RuleVersion => CurrentRuleVersion;

    public bool CanExtract(string filePath) =>
        string.Equals(Path.GetFileName(filePath), "package.json", StringComparison.OrdinalIgnoreCase);

    public RawExtractionResult Extract(string filePath, string content, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return RawExtractionResult.Empty(Id, RuleVersion);
        }

        var declarations = new List<RawDependencyDeclaration>();
        string? packageName = null;
        var hasSyntaxError = false;
        var lines = content.Replace("\r\n", "\n").Split('\n');

        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 32
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return RawExtractionResult.Empty(Id, RuleVersion);
            }

            if (doc.RootElement.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
            {
                packageName = nameProp.GetString()?.Trim();
            }

            foreach (var section in DependencySections)
            {
                ct.ThrowIfCancellationRequested();
                if (!doc.RootElement.TryGetProperty(section, out var sectionElem) ||
                    sectionElem.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var sectionStartLine = FindSectionStartLine(lines, section);
                foreach (var dep in sectionElem.EnumerateObject())
                {
                    ct.ThrowIfCancellationRequested();
                    if (dep.Value.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var depName = dep.Name.Trim();
                    var depVal = dep.Value.GetString()?.Trim() ?? string.Empty;
                    if (depVal.Length == 0)
                    {
                        continue;
                    }

                    var lineNumber = FindPropertyLine(lines, sectionStartLine, depName, depVal);
                    var rawText = $"\"{depName}\": \"{depVal}\"";

                    if (depVal.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    {
                        var relPath = depVal["file:".Length..].Trim().Replace('\\', '/');
                        var hasWildcard = relPath.Contains('*') || relPath.Contains('?');
                        declarations.Add(new RawDependencyDeclaration(
                            DependencyReferenceKind.PackageFile,
                            DependencyLayer.Verified,
                            rawText,
                            relPath,
                            lineNumber,
                            UnresolvedHint: hasWildcard ? UnresolvedReason.Ambiguous : null,
                            UnresolvedDetail: hasWildcard ? "Wildcard file: reference" : null));
                    }
                    else if (depVal.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase))
                    {
                        var spec = depVal["workspace:".Length..].Trim();
                        var hasWildcardName = depName.Contains('*') || depName.Contains('?');
                        // 支持 workspace:* / workspace:^ / workspace:~ / workspace:1.2.3（指向 depName 包名）
                        // 以及 workspace:../pkg（显式相对路径）
                        var isRelativeSpec = spec.StartsWith("./", StringComparison.Ordinal) ||
                                             spec.StartsWith("../", StringComparison.Ordinal) ||
                                             spec.StartsWith(".\\", StringComparison.Ordinal) ||
                                             spec.StartsWith("..\\", StringComparison.Ordinal);
                        var targetSpec = isRelativeSpec ? $"path:{spec.Replace('\\', '/')}" : $"pkg:{depName}";

                        declarations.Add(new RawDependencyDeclaration(
                            DependencyReferenceKind.PackageWorkspace,
                            DependencyLayer.Verified,
                            rawText,
                            targetSpec,
                            lineNumber,
                            UnresolvedHint: hasWildcardName ? UnresolvedReason.Ambiguous : null,
                            UnresolvedDetail: hasWildcardName ? "Wildcard workspace dependency" : null));
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (JsonException)
        {
            hasSyntaxError = true;
        }

        return new RawExtractionResult(
            Id,
            RuleVersion,
            declarations,
            [],
            PackageName: packageName,
            HasSyntaxErrors: hasSyntaxError,
            EstimatedBytes: 128 + (packageName?.Length ?? 0) * 2 + declarations.Sum(d => 128 + d.RawText.Length * 2));
    }

    private static int FindSectionStartLine(string[] lines, string sectionName)
    {
        var token = $"\"{sectionName}\"";
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(token, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return 0;
    }

    private static int FindPropertyLine(string[] lines, int startIndex, string key, string value)
    {
        var keyToken = $"\"{key}\"";
        for (var i = startIndex; i < lines.Length; i++)
        {
            if (lines[i].Contains(keyToken, StringComparison.Ordinal) &&
                lines[i].Contains(value, StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(keyToken, StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        return 1;
    }
}
