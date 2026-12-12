using System.Globalization;
using VonSense.Core.Models;

namespace VonSense.Git.Parsers;

public static class GitLogParser
{
    public const string FormatString = "%x1e%H%x1f%h%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%s%x1f%b%x1f%D";

    public static IReadOnlyList<GitCommit> Parse(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return [];
        }

        var records = rawOutput.Split('\x1e', StringSplitOptions.RemoveEmptyEntries);
        var commits = new List<GitCommit>(records.Length);
        var lanes = new List<string?>();

        foreach (var record in records)
        {
            var fields = record.Split('\x1f');
            if (fields.Length < 7)
            {
                continue;
            }

            var sha = fields[0].Trim();
            var shortSha = fields[1].Trim();
            var parents = string.IsNullOrWhiteSpace(fields[2])
                ? Array.Empty<string>()
                : fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var authorName = fields[3].Trim();
            var authorEmail = fields[4].Trim();
            var authorDate = DateTimeOffset.TryParse(
                fields[5].Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var dt)
                ? dt
                : DateTimeOffset.MinValue;
            var subject = fields[6].TrimEnd('\r', '\n');
            var body = fields.Length > 7 ? fields[7].TrimEnd('\r', '\n') : string.Empty;
            var decorations = fields.Length > 8 && !string.IsNullOrWhiteSpace(fields[8])
                ? fields[8].Trim().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : Array.Empty<string>();

            var (column, activeColumns) = AdvanceGraphLanes(lanes, sha, parents);
            commits.Add(new GitCommit(
                sha,
                shortSha,
                parents,
                authorName,
                authorEmail,
                authorDate,
                subject,
                body,
                decorations,
                column,
                activeColumns));
        }

        return commits;
    }

    private static (int Column, IReadOnlyList<int> ActiveColumns) AdvanceGraphLanes(
        List<string?> lanes,
        string commitSha,
        IReadOnlyList<string> parents)
    {
        var column = lanes.IndexOf(commitSha);
        if (column < 0)
        {
            column = lanes.IndexOf(null);
            if (column < 0)
            {
                lanes.Add(commitSha);
                column = lanes.Count - 1;
            }
            else
            {
                lanes[column] = commitSha;
            }
        }

        var active = new List<int>(lanes.Count);
        for (var i = 0; i < lanes.Count; i++)
        {
            if (lanes[i] is not null)
            {
                active.Add(i);
            }
        }

        if (parents.Count == 0)
        {
            lanes[column] = null;
        }
        else
        {
            lanes[column] = parents[0];
            for (var p = 1; p < parents.Count; p++)
            {
                var parentSha = parents[p];
                if (!lanes.Contains(parentSha))
                {
                    var freeIdx = lanes.IndexOf(null);
                    if (freeIdx >= 0)
                    {
                        lanes[freeIdx] = parentSha;
                    }
                    else
                    {
                        lanes.Add(parentSha);
                    }
                }
            }
        }

        // 清理冗余重复跟踪同一父提交的轨道与尾部空轨
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < lanes.Count; i++)
        {
            var s = lanes[i];
            if (s is null)
            {
                continue;
            }

            if (!seen.Add(s))
            {
                lanes[i] = null;
            }
        }

        while (lanes.Count > 0 && lanes[^1] is null)
        {
            lanes.RemoveAt(lanes.Count - 1);
        }

        return (column, active);
    }
}
