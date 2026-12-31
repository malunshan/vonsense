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
        int? firstSyntaxErrorLine = null;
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
        catch (JsonException ex)
        {
            firstSyntaxErrorLine = ex.LineNumber is >= 0 and < int.MaxValue ? (int)ex.LineNumber + 1 : 1;
        }

        return new RawExtractionResult(
            Id,
            RuleVersion,
            declarations,
            [],
            PackageName: packageName,
            HasSyntaxErrors: firstSyntaxErrorLine.HasValue,
            EstimatedBytes: 128 + (packageName?.Length ?? 0) * 2 + declarations.Sum(d => 128 + d.RawText.Length * 2))
        {
            FirstSyntaxErrorLine = firstSyntaxErrorLine
        };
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

    internal static ContentFacts BinFacts(string content)
    {
        var utf8 = System.Text.Encoding.UTF8.GetBytes(content);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 });
        var items = new List<SignalEvidence>();
        try
        {
            while (reader.Read())
            {
                if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("bin") || !reader.Read()) continue;
                bool many = reader.TokenType == JsonTokenType.StartObject;
                do
                {
                    if ((!many || reader.CurrentDepth == 2) &&
                        reader.TokenType == JsonTokenType.String &&
                        reader.GetString() is { } rawPath &&
                        TryNormalizeBinPath(rawPath, out var cleanPath))
                    {
                        var line = 1 + utf8.AsSpan(0, (int)reader.TokenStartIndex).Count((byte)'\n');
                        items.Add(new(SignalKind.Entry, "", line, "Bin", Detail: cleanPath));
                        if (items.Count == 32) return new(items,true);
                    }
                } while (many && reader.Read() && reader.CurrentDepth > 1);
            }
        }
        catch (JsonException) { return new([],true); }
        return new(items);
    }

    private static bool TryNormalizeBinPath(string rawPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Length > 256 ||
            Path.IsPathRooted(rawPath) || rawPath.Contains(':'))
        {
            return false;
        }

        var slashed = rawPath.Replace('\\', '/').Trim();
        if (slashed.Length == 0 || slashed.StartsWith('/'))
        {
            return false;
        }

        var segments = slashed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(segments.Length);
        foreach (var seg in segments)
        {
            if (seg == "..") return false;
            if (seg == ".") continue;
            clean.Add(seg);
        }

        if (clean.Count == 0) return false;
        normalized = string.Join('/', clean);
        return true;
    }
}
