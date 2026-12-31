using System.Xml;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;

namespace VonSense.Intelligence.Dependencies.Extractors;

/// <summary>
/// 限量 XML 解析 .csproj 中的本地 ProjectReference（不执行 MSBuild）。
/// 支持 '/' 与 '\'，并对 Condition / MSBuild 变量引用做显式标记。
/// </summary>
public sealed class CsprojDependencyExtractor : IDependencyExtractor
{
    public const int CurrentRuleVersion = 1;
    private const long MaxXmlCharacters = 512 * 1024;

    public string Id => "dotnet.csproj";
    public int RuleVersion => CurrentRuleVersion;

    public bool CanExtract(string filePath) =>
        filePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);

    public RawExtractionResult Extract(string filePath, string content, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return RawExtractionResult.Empty(Id, RuleVersion);
        }

        var declarations = new List<RawDependencyDeclaration>();
        int? firstSyntaxErrorLine = null;
        var conditionStack = new Stack<string?>();

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlCharacters,
            IgnoreComments = true,
            IgnoreWhitespace = true
        };

        try
        {
            using var sr = new StringReader(content);
            using var reader = XmlReader.Create(sr, settings);
            var lineInfo = reader as IXmlLineInfo;

            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();

                if (reader.NodeType == XmlNodeType.Element)
                {
                    var elemCondition = reader.GetAttribute("Condition");
                    var isEmpty = reader.IsEmptyElement;

                    if (!isEmpty)
                    {
                        conditionStack.Push(string.IsNullOrWhiteSpace(elemCondition) ? null : elemCondition.Trim());
                    }

                    if (string.Equals(reader.LocalName, "ProjectReference", StringComparison.OrdinalIgnoreCase))
                    {
                        var include = reader.GetAttribute("Include") ?? reader.GetAttribute("Update");
                        if (!string.IsNullOrWhiteSpace(include))
                        {
                            var lineNumber = lineInfo is not null && lineInfo.HasLineInfo() ? lineInfo.LineNumber : 1;
                            var effectiveCond = CombineConditions(conditionStack, isEmpty ? elemCondition : null);
                            var isConditional = !string.IsNullOrEmpty(effectiveCond);
                            var rawTrimmed = include.Trim();
                            var rawText = $"<ProjectReference Include=\"{rawTrimmed}\" />";

                            var hasVariable = rawTrimmed.Contains("$(", StringComparison.Ordinal) ||
                                              rawTrimmed.Contains("@(", StringComparison.Ordinal) ||
                                              rawTrimmed.Contains("%(", StringComparison.Ordinal);

                            if (hasVariable)
                            {
                                declarations.Add(new RawDependencyDeclaration(
                                    DependencyReferenceKind.ProjectReference,
                                    DependencyLayer.Verified,
                                    rawText,
                                    rawTrimmed,
                                    lineNumber,
                                    isConditional,
                                    effectiveCond,
                                    UnresolvedHint: UnresolvedReason.ConditionalOrVariable,
                                    UnresolvedDetail: "MSBuild variable in ProjectReference"));
                            }
                            else
                            {
                                var normalizedSpec = rawTrimmed.Replace('\\', '/');
                                declarations.Add(new RawDependencyDeclaration(
                                    DependencyReferenceKind.ProjectReference,
                                    DependencyLayer.Verified,
                                    rawText,
                                    normalizedSpec,
                                    lineNumber,
                                    isConditional,
                                    effectiveCond));
                            }
                        }
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && conditionStack.Count > 0)
                {
                    conditionStack.Pop();
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (XmlException ex)
        {
            firstSyntaxErrorLine = ex.LineNumber > 0 ? ex.LineNumber : 1;
        }

        return new RawExtractionResult(
            Id,
            RuleVersion,
            declarations,
            [],
            PackageName: null,
            HasSyntaxErrors: firstSyntaxErrorLine.HasValue,
            EstimatedBytes: EstimateBytes(declarations))
        {
            FirstSyntaxErrorLine = firstSyntaxErrorLine
        };
    }

    private static string? CombineConditions(Stack<string?> stack, string? selfCondition)
    {
        var parts = new List<string>();
        foreach (var item in stack.Reverse())
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                parts.Add(item);
            }
        }

        if (!string.IsNullOrWhiteSpace(selfCondition))
        {
            parts.Add(selfCondition.Trim());
        }

        return parts.Count == 0 ? null : string.Join(" && ", parts);
    }

    private static int EstimateBytes(List<RawDependencyDeclaration> decls) =>
        128 + decls.Sum(d => 128 + d.RawText.Length * 2 + d.Specifier.Length * 2);
}
